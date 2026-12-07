using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

namespace MacDock
{
    // Windows Recycle Bin helpers: state query, empty, open, and its (empty/full) shell icon.
    static class RecycleBin
    {
        public const string Target = "[trash]";

        [StructLayout(LayoutKind.Sequential)] // 24 bytes on x64; Pack = 4 made the query fail, so the bin always looked empty
        struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHSTOCKICONINFO
        {
            public int cbSize; public IntPtr hIcon; public int iSysImageIndex; public int iIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, ref SHQUERYRBINFO info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHEmptyRecycleBinW(IntPtr hwnd, string root, uint flags);
        [DllImport("shell32.dll")] static extern int SHGetStockIconInfo(int id, uint flags, ref SHSTOCKICONINFO info);

        // SHQueryRecycleBin counts every deleted file on every drive (0.4 s of processor time per call with 950 of them,
        // and the dock asks every 3 s). One deleted item in any drive's bin answers the question.
        static string sid;
        public static bool IsFull()
        {
            try
            {
                if (sid == null) using (var me = System.Security.Principal.WindowsIdentity.GetCurrent()) sid = me.User.Value;
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if ((d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) || !d.IsReady) continue;
                    string bin = Path.Combine(d.RootDirectory.FullName, "$Recycle.Bin", sid);
                    if (!Directory.Exists(bin)) continue;
                    foreach (string record in Directory.EnumerateFiles(bin, "$I*"))
                    {
                        string kept = Path.Combine(bin, "$R" + Path.GetFileName(record).Substring(2)); // a record without its file is left-over
                        if (File.Exists(kept) || Directory.Exists(kept)) return true;
                    }
                }
                return false;
            }
            catch { return Query(); }
        }

        static bool Query()
        {
            try
            {
                var i = new SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
                return SHQueryRecycleBinW(null, ref i) == 0 && i.i64NumItems > 0;
            }
            catch { return false; }
        }

        public static bool IsTarget(string t)
        {
            return t != null && (t.Equals(Target, StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase)
                || t.IndexOf("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static void Open()
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Sends files/folders to the Recycle Bin (undoable), showing only error dialogs.
        public static void Delete(string[] paths)
        {
            foreach (string p in paths)
            {
                try
                {
                    if (System.IO.Directory.Exists(p))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(p, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                    else if (System.IO.File.Exists(p))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(p, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        public static void Empty()
        {
            // 0 = show the standard confirmation, progress UI and sound.
            try { SHEmptyRecycleBinW(IntPtr.Zero, null, 0); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // SIID_RECYCLER = 31, SIID_RECYCLERFULL = 32; SHGSI_SYSICONINDEX = 0x4000.
        public static int IconIndex(bool full)
        {
            var s = new SHSTOCKICONINFO { cbSize = Marshal.SizeOf(typeof(SHSTOCKICONINFO)) };
            return SHGetStockIconInfo(full ? 32 : 31, 0x4000, ref s) == 0 ? s.iSysImageIndex : -1;
        }
    }
}
