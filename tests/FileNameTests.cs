// Names of received files come from the network; they must never leave the save folder.

namespace MacDock.Tests
{
    static class FileNameTests
    {
        static string Ls(string n) { return (string)Priv.Call(typeof(LocalSendNode), "SafeName", n); }
        static string Ps(string n) { return (string)Priv.Call(typeof(PhoneShareServer), "SafeName", n); }

        static void NoPath(string got, string input)
        {
            Assert.False(got.Contains("/") || got.Contains("\\") || got.Contains(":"), "path characters left in '" + got + "' from '" + input + "'");
            Assert.False(got.StartsWith("."), "leading dot in '" + got + "' from '" + input + "'");
            Assert.True(got.Length > 0, "empty name from '" + input + "'");
        }

        [Test]
        public static void LocalSendStripsFolders()
        {
            Assert.Equal("evil.exe", Ls("../../evil.exe"), "relative path");
            Assert.Equal("c.txt", Ls("a\\b\\c.txt"), "backslash path");
            Assert.Equal("x.txt", Ls("C:\\Windows\\x.txt"), "absolute path");
        }

        [Test]
        public static void LocalSendNeverEmptyOrDotted()
        {
            foreach (string n in new[] { "...", "", "  ", "/", "..\\..", "a:b", "con" }) NoPath(Ls(n), n);
            Assert.Equal("file", Ls("..."), "dots only");
        }

        [Test]
        public static void PhoneShareStripsFoldersAndDevices()
        {
            foreach (string n in new[] { "../x", "..\\..\\y.txt", "...", "a:b", "C:\\x" }) NoPath(Ps(n), n);
            Assert.Equal("_CON.txt", Ps("CON.txt"), "reserved device name");
            Assert.Equal("_lpt1", Ps("lpt1"), "reserved device name, lower case");
        }

        [Test]
        public static void PhoneShareLimitsLength()
        {
            Assert.True(Ps(new string('a', 400) + ".txt").Length <= 150, "name longer than 150 characters");
        }
    }
}
