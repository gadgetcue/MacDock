// Where MacDock keeps the files it reads and writes (pins, icon map, icon pack).
//
// These live in %APPDATA%\MacDock rather than next to the exe: Windows' Controlled Folder Access can block an
// unsigned exe from writing into protected folders, which would make "add to Dock" and icon downloads fail
// silently. Files found next to the exe from earlier versions are copied over once.

using System;
using System.IO;

namespace MacDock
{
    static class AppPaths
    {
        public static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory;
        // "--test-profile <folder>": a widget test run (WidgetTest.cs) that reads, writes and logs only inside that folder.
        public static readonly string TestProfile = FindProfile(); // before DataDir: statics are set in this order
        public static readonly string DataDir = TestProfile != null ? Path.Combine(TestProfile, "data") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MacDock");
        public static string LogDir { get { return TestProfile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDock"); } }

        static string FindProfile()
        {
            string[] a = Environment.GetCommandLineArgs();
            for (int i = 1; i + 1 < a.Length; i++) if (a[i] == "--test-profile") return Path.GetFullPath(a[i + 1]);
            return null;
        }
        public static readonly string Config = Path.Combine(DataDir, "dock.txt");
        public static readonly string IconMap = Path.Combine(DataDir, "iconmap.txt");
        public static readonly string IconsDir = Path.Combine(DataDir, "icons");

        // A settings file in the data folder (never the install folder, which updates and uninstall replace).
        public static string Setting(string name) { return Path.Combine(DataDir, name); }

        // Earlier versions kept these next to the exe; each is copied over once and the data folder wins from then on.
        static readonly string[] MovedSettings = { "docksize.txt", "fanstyle.txt", "foldercolors.txt", "itemnames.txt", "launchpad-categories.txt", "launchpad-folders.txt", "launchpad-order.txt", "launchpad-pins.txt", "launchpad-sort.txt" };

        static AppPaths()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                if (TestProfile != null) return; // nothing is brought over into a test profile
                if (!Directory.Exists(Path.Combine(DataDir, "backups"))) // first start only: later a missing file stays missing
                {
                    CopyIfMissing(Path.Combine(ExeDir, "dock.txt"), Config);
                    CopyIfMissing(Path.Combine(ExeDir, "iconmap.txt"), IconMap);
                }
                foreach (string name in MovedSettings)
                    if (!File.Exists(Path.Combine(DataDir, "backups", "good", name))) CopyIfMissing(Path.Combine(ExeDir, name), Setting(name)); // never put an old copy back over a setting that has been in use

                // Downloaded wallpapers (the chosen one is named in dock.txt).
                string oldOnline = Path.Combine(ExeDir, "online-wallpapers"), online = Setting("online-wallpapers");
                if (Directory.Exists(oldOnline))
                {
                    Directory.CreateDirectory(online);
                    foreach (string file in Directory.GetFiles(oldOnline)) CopyIfMissing(file, Path.Combine(online, Path.GetFileName(file)));
                }

                // Icons that were placed next to the exe.
                string oldIcons = Path.Combine(ExeDir, "icons");
                if (Directory.Exists(oldIcons) && !Directory.Exists(IconsDir))
                {
                    Directory.CreateDirectory(IconsDir);
                    foreach (string file in Directory.GetFiles(oldIcons))
                        CopyIfMissing(file, Path.Combine(IconsDir, Path.GetFileName(file)));
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        static void CopyIfMissing(string from, string to)
        {
            try { if (File.Exists(from) && !File.Exists(to)) File.Copy(from, to); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }
}
