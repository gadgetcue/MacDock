// Security and data-loss fixes: certificate pinning, Mark-of-the-Web, publisher pinning, Force Close guard, atomic writes.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MacDock.Tests
{
    static class PinningTests
    {
        static X509Certificate2 SelfSigned(string cn)
        {
            using (RSA rsa = RSA.Create(2048))
                return new CertificateRequest("CN=" + cn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                    .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        static string Fp(X509Certificate2 c)
        {
            return BitConverter.ToString(SHA256.Create().ComputeHash(c.RawData)).Replace("-", "").ToLowerInvariant();
        }

        [Test]
        public static void MatchingFingerprintIsAccepted()
        {
            var c = SelfSigned("Bob");
            Assert.True(LocalSendNode.PinMatches(Fp(c), c), "own fingerprint");
            Assert.True(LocalSendNode.PinMatches(Fp(c).ToUpperInvariant(), c), "upper-case fingerprint");
        }

        [Test]
        public static void OtherCertificateIsRefused()
        {
            var bob = SelfSigned("Bob"); var eve = SelfSigned("Eve");
            Assert.False(LocalSendNode.PinMatches(Fp(bob), eve), "Eve presenting Bob's fingerprint");
            Assert.False(LocalSendNode.PinMatches(Fp(bob), null), "no certificate");
        }

        [Test]
        public static void DiscoveryAcceptsAnyCertificate()
        {
            Assert.True(LocalSendNode.PinMatches(null, SelfSigned("Anyone")), "no pin during /register");
        }
    }

    static class MarkOfTheWebTests
    {
        [Test]
        public static void ReceivedFileIsInternetZone()
        {
            using (var d = new TempDir())
            {
                string f = d.File("setup.exe");
                File.WriteAllText(f, "x");
                Assert.Equal(-1, MarkOfTheWeb.Zone(f), "zone before");
                MarkOfTheWeb.Apply(f, "LocalSend from test");
                Assert.Equal(3, MarkOfTheWeb.Zone(f), "zone after");
                Assert.Equal("x", File.ReadAllText(f), "content untouched");
            }
        }
    }

    static class UpdaterTrustTests
    {
        [Test]
        public static void UnsignedInstallerRefusedWhenPublisherPinned()
        {
            using (var d = new TempDir())
            {
                string f = d.File("MacDock-Setup.exe");
                File.WriteAllBytes(f, new byte[] { 0x4D, 0x5A, 0, 0 });
                Assert.Throws<Exception>(() => Updater.Trust(f, "CN=GadgetCue"), "pinned publisher, unsigned file");
            }
        }

        [Test]
        public static void UnsignedInstallerExplainedWhenNotPinned()
        {
            using (var d = new TempDir())
            {
                string f = d.File("MacDock-Setup.exe");
                File.WriteAllBytes(f, new byte[] { 0x4D, 0x5A, 0, 0 });
                Assert.True(Updater.Trust(f, "").Contains("not signed"), "says it is not signed");
            }
        }

        [Test]
        public static void RealSignedFileIsTrusted()
        {
            string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            if (!File.Exists(f)) return; // nothing signed to look at on this machine
            Authenticode.Result r = Authenticode.Check(f);
            Assert.True(r.Signed && r.Trusted, "dotnet.exe signature (code 0x" + r.Code.ToString("X8") + ")");
            Assert.True((r.Subject ?? "").Contains("Microsoft"), "signer " + r.Subject);
        }

        [Test]
        public static void SignedByMatchesSubjectOrThumbprint()
        {
            var r = new Authenticode.Result { Signed = true, Trusted = true, Subject = "CN=GadgetCue, O=GadgetCue, C=IN", Thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567" };
            Assert.True(Authenticode.SignedBy(r, "CN=GadgetCue"), "subject CN");
            Assert.True(Authenticode.SignedBy(r, "0123456789abcdef0123456789abcdef01234567"), "thumbprint");
            Assert.False(Authenticode.SignedBy(r, "CN=Gadget"), "partial CN");
            r.Trusted = false;
            Assert.False(Authenticode.SignedBy(r, "CN=GadgetCue"), "untrusted signature");
        }
    }

    static class ForceCloseTests
    {
        [Test]
        public static void SharedHostsAreRefused()
        {
            foreach (string n in new[] { "explorer", "ApplicationFrameHost", "MacDock", "dwm", "svchost" })
                Assert.True(DockForm.ForceCloseRefused(n), n);
            foreach (string n in new[] { "notepad", "chrome", "Code" })
                Assert.False(DockForm.ForceCloseRefused(n), n);
        }
    }

    static class AtomicWriteTests
    {
        [Test]
        public static void WriteTextReplacesAndLeavesNoTemp()
        {
            using (var d = new TempDir())
            {
                string f = d.File("fx.json");
                File.WriteAllText(f, "{\"old\":true, \"long\": \"xxxxxxxxxxxxxxxx\"}");
                SettingsStore.WriteText(f, "{}");
                Assert.Equal("{}", File.ReadAllText(f), "content");
                Assert.False(File.Exists(f + ".tmp"), "temp file left behind");
            }
        }
    }
}
