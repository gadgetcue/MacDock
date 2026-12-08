// Marks a file that arrived over the network as "from the Internet" (the Zone.Identifier stream browsers write), so
// SmartScreen, Office Protected View and the "this file came from another computer" warning still apply when it is opened.

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MacDock
{
    static class MarkOfTheWeb
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        const uint GENERIC_WRITE = 0x40000000, CREATE_ALWAYS = 2, FILE_ATTRIBUTE_NORMAL = 0x80;

        // referrer: where it came from, e.g. "LocalSend from Bob's iPhone (192.168.1.20)". Never throws.
        public static void Apply(string path, string referrer)
        {
            try
            {
                string text = "[ZoneTransfer]\r\nZoneId=3\r\n" + (string.IsNullOrEmpty(referrer) ? "" : "ReferrerUrl=" + referrer.Replace("\r", " ").Replace("\n", " ") + "\r\n");
                // .NET Framework refuses ':' in a path, so the alternate data stream is opened through CreateFileW directly.
                using (SafeFileHandle h = CreateFileW(path + ":Zone.Identifier", GENERIC_WRITE, 0, IntPtr.Zero, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero))
                {
                    if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                    using (var fs = new FileStream(h, FileAccess.Write))
                    {
                        byte[] b = Encoding.ASCII.GetBytes(text);
                        fs.Write(b, 0, b.Length);
                    }
                }
            }
            catch (Exception ex) { Program.Log("Mark of the Web " + Path.GetFileName(path) + ": " + ex.Message); } // FAT/exFAT drives have no streams
        }

        // ZoneId from a file's Zone.Identifier, or -1 when it has none.
        public static int Zone(string path)
        {
            try
            {
                using (SafeFileHandle h = CreateFileW(path + ":Zone.Identifier", 0x80000000 /* GENERIC_READ */, 1, IntPtr.Zero, 3 /* OPEN_EXISTING */, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero))
                {
                    if (h.IsInvalid) return -1;
                    using (var r = new StreamReader(new FileStream(h, FileAccess.Read)))
                    {
                        string line;
                        while ((line = r.ReadLine()) != null)
                            if (line.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase)) { int z; return int.TryParse(line.Substring(7), out z) ? z : -1; }
                    }
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return -1;
        }
    }
}
