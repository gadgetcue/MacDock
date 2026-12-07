// Authenticode check for downloaded installers: Windows' own WinVerifyTrust (signature valid, chain trusted, not revoked
// offline-cached) plus the signer certificate, so the updater can insist on MacDock's own publisher.

using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace MacDock
{
    static class Authenticode
    {
        public sealed class Result
        {
            public bool Signed;       // a signature is present
            public bool Trusted;      // WinVerifyTrust accepted it
            public string Subject;    // signer certificate subject, when signed
            public string Thumbprint; // signer certificate SHA-1 thumbprint, when signed
            public int Code;          // WinVerifyTrust result
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);

        static readonly Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        const uint WTD_UI_NONE = 2, WTD_REVOKE_WHOLECHAIN = 1, WTD_CHOICE_FILE = 1, WTD_STATEACTION_VERIFY = 1, WTD_STATEACTION_CLOSE = 2;
        const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

        public static Result Check(string file)
        {
            var r = new Result();
            var fi = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)), pcwszFilePath = file };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
            try
            {
                Marshal.StructureToPtr(fi, pFile, false);
                var d = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = pFile,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL,
                };
                r.Code = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref d);
                d.dwStateAction = WTD_STATEACTION_CLOSE;
                WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref d);
            }
            finally { Marshal.FreeHGlobal(pFile); }
            r.Trusted = r.Code == 0;
            // "Signed" means a signature is embedded, whatever WinVerifyTrust thought of it (a file it can't parse reports
            // other codes than TRUST_E_NOSIGNATURE).
            try
            {
                using (var c = new X509Certificate2(X509Certificate.CreateFromSignedFile(file)))
                {
                    r.Subject = c.Subject;
                    r.Thumbprint = c.Thumbprint;
                    r.Signed = true;
                }
            }
            catch (System.Security.Cryptography.CryptographicException) { r.Signed = r.Trusted; }
            return r;
        }

        // True when the file is validly signed by the given publisher: pin is a certificate thumbprint (40 hex characters) or
        // the exact subject's CN, e.g. "CN=GadgetCue".
        public static bool SignedBy(Result r, string pin)
        {
            if (r == null || !r.Trusted || string.IsNullOrEmpty(pin)) return false;
            if (pin.Length == 40 && r.Thumbprint != null) return string.Equals(r.Thumbprint, pin, StringComparison.OrdinalIgnoreCase);
            if (r.Subject == null) return false;
            foreach (string part in r.Subject.Split(','))
                if (string.Equals(part.Trim(), pin.Trim(), StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
