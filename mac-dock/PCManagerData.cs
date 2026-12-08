// What PC Manager reads and does, with safe built-in Windows APIs only: no shells, no network.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MacDock
{
    sealed class PcJunk { public string Name, Note; public string[] Folders; public string Pattern = "*"; public double MinAgeHours; public bool Bin, Picked, Recommended, Admin, ToBin, Ai, Cache, YourCall; public string[] Apps; public long Bytes; public int Files; }
    sealed class PcStartup { public string Name, Command, Where, Approved; public bool Machine, Enabled; }
    sealed class PcFile { public string Path; public long Size; }
    sealed class PcFact { public string Name, Value; public bool Good = true; }

    static partial class PcData
    {
        // ---------- junk ----------
        public static List<PcJunk> JunkKinds()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var caches = new List<string>();
            foreach (string b in new[] { @"Google\Chrome\User Data", @"Microsoft\Edge\User Data", @"BraveSoftware\Brave-Browser\User Data" })
            {
                try
                {
                    foreach (string p in Directory.GetDirectories(Path.Combine(local, b)))
                        if (File.Exists(Path.Combine(p, "Preferences"))) { caches.Add(Path.Combine(p, @"Cache\Cache_Data")); caches.Add(Path.Combine(p, "Code Cache")); caches.Add(Path.Combine(p, "GPUCache")); }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            string windows = Path.GetPathRoot(win);
            var kinds = new List<PcJunk>
            {
                new PcJunk { Name = "Temporary files", Note = "Your temp folder, files older than a day", Folders = new[] { Path.GetTempPath() }, MinAgeHours = 24, Picked = true },
                new PcJunk { Name = "Windows temporary files", Note = "Only those Windows lets you remove", Folders = new[] { Path.Combine(win, "Temp") }, MinAgeHours = 24, Picked = true },
                new PcJunk { Name = "Browser caches", Note = "Chrome, Edge and Brave. Sign-ins and history stay", Folders = caches.ToArray(), Picked = true },
                new PcJunk { Name = "Thumbnail cache", Note = "Windows rebuilds it when needed", Folders = new[] { Path.Combine(local, @"Microsoft\Windows\Explorer") }, Pattern = "thumbcache_*.db" },
                new PcJunk { Name = "Error reports and crash dumps", Note = "Old reports from apps that stopped", Folders = new[] { Path.Combine(local, @"Microsoft\Windows\WER"), Path.Combine(local, "CrashDumps") }, Picked = true },
                new PcJunk { Name = "Graphics shader cache", Note = "Games rebuild it on next start", Folders = new[] { Path.Combine(local, "D3DSCache") } },
                new PcJunk { Name = "Recycle Bin", Note = "Everything in it is deleted for good", Folders = new string[0], Bin = true },
                new PcJunk { Name = "Downloads", Note = "Older than 30 days. Moved to the Recycle Bin", Folders = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") }, MinAgeHours = 720, ToBin = true },
                new PcJunk { Name = "Windows Update cache", Folders = new[] { Path.Combine(win, @"SoftwareDistribution\Download") }, Admin = true },
                new PcJunk { Name = "Delivery Optimization files", Folders = new[] { Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache") }, Admin = true },
                new PcJunk { Name = "Previous Windows installation", Folders = new[] { Path.Combine(windows, "Windows.old") }, Admin = true },
                new PcJunk { Name = "System log files", Folders = new[] { Path.Combine(win, "Logs") }, Admin = true }
            };
            foreach (PcJunk j in kinds) { j.Recommended = j.Picked; if (j.Admin) j.Note = "Needs administrator. Not cleaned here"; }
            AddAiKinds(kinds); // after the loop above: never recommended
            AddCacheKinds(kinds);
            AddYourCall(kinds);
            return kinds;
        }

        // Every file under a folder. Links and junctions are never followed.
        static IEnumerable<FileInfo> Walk(string root, string pattern, Stopwatch clock, int seconds)
        {
            var todo = new Stack<DirectoryInfo>();
            todo.Push(new DirectoryInfo(root));
            while (todo.Count > 0 && clock.Elapsed.TotalSeconds < seconds)
            {
                DirectoryInfo d = todo.Pop();
                FileInfo[] files = null; DirectoryInfo[] subs = null;
                try { if (!d.Exists) continue; files = d.GetFiles(pattern); subs = d.GetDirectories(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (subs != null) foreach (DirectoryInfo s in subs) if ((s.Attributes & FileAttributes.ReparsePoint) == 0) todo.Push(s);
                if (files != null) foreach (FileInfo f in files) if ((f.Attributes & FileAttributes.ReparsePoint) == 0) yield return f;
            }
        }

        static bool Old(FileInfo f, double hours) { return hours <= 0 || (DateTime.UtcNow - f.LastWriteTimeUtc).TotalHours >= hours && (DateTime.UtcNow - f.CreationTimeUtc).TotalHours >= hours; }

        public static void Measure(PcJunk j)
        {
            long bytes = 0; int count = 0;
            if (j.Bin) { var q = new BinInfo { cbSize = Marshal.SizeOf(typeof(BinInfo)) }; if (SHQueryRecycleBinW(null, ref q) == 0) { bytes = q.bytes; count = (int)q.items; } }
            var clock = Stopwatch.StartNew();
            foreach (string dir in j.Folders)
                foreach (FileInfo f in Walk(dir, j.Pattern, clock, 20))
                    try { if (Old(f, j.MinAgeHours) && (j.ToBin || j.Cache || !Personal(f.FullName))) { bytes += f.Length; count++; } } catch (IOException) { }
            j.Bytes = bytes; j.Files = count;
        }

        public static long FolderSize(string dir)
        {
            long total = 0;
            foreach (FileInfo f in Walk(dir, "*", Stopwatch.StartNew(), 5)) try { total += f.Length; } catch (IOException) { }
            return total;
        }

        // Never MacDock's own files, nor anything in Windows or Program Files except Windows\Temp.
        static bool Protected(string path)
        {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Func<string, bool> under = dir => !string.IsNullOrEmpty(dir) && path.StartsWith(dir.TrimEnd((char)92) + (char)92, StringComparison.OrdinalIgnoreCase);
            if (under(AppPaths.DataDir) || under(AppDomain.CurrentDomain.BaseDirectory)) return true;
            if (under(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) || under(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86))) return true;
            return under(win) && !under(Path.Combine(win, "Temp"));
        }

        // Personal files are never deleted for good, wherever they are (even in a temp folder): by type, or by living in
        // one of the user's own folders. Downloads is only ever moved to the Recycle Bin (ToBin).
        static readonly HashSet<string> PersonalTypes = new HashSet<string>((
            "doc docx docm dot dotx xls xlsx xlsm xlsb csv ppt pptx pptm pps ppsx pdf txt rtf md odt ods odp pages numbers key one " +
            "jpg jpeg png gif bmp tif tiff webp heic heif avif svg raw cr2 cr3 nef arw dng psd psb ai xd fig indd afphoto afdesign " +
            "mp4 mov mkv avi wmv webm m4v 3gp mts mp3 wav m4a aac flac ogg wma opus srt prproj aep drp veg " +
            "zip rar 7z tar gz iso pst ost eml msg vcf ics epub mobi kdbx pfx p12 pem ppk wallet " +
            "asd wbk xlk autosave sqlite mdb accdb blend dwg dxf skp stl obj fbx " +
            "cs cpp c h py js ts jsx tsx java kt rs go swift html css json xml yml yaml sql ps1 sh ipynb").Split(' ').Select(x => "." + x), StringComparer.OrdinalIgnoreCase);

        static bool Personal(string path)
        {
            if (PersonalTypes.Contains(Path.GetExtension(path))) return true;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var own = new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Path.Combine(home, "Downloads"), Environment.GetEnvironmentVariable("OneDrive") };
            return own.Any(d => !string.IsNullOrEmpty(d) && path.StartsWith(d.TrimEnd((char)92) + (char)92, StringComparison.OrdinalIgnoreCase));
        }

        // the file being removed, for the animation
        public static volatile string Current;

        // Returns the bytes removed. Files in use stay.
        public static long Clean(PcJunk j, Action<long> each = null)
        {
            if (j.Admin || Running(j.Apps)) return 0;
            if (j.Bin) { Measure(j); long had = j.Bytes; return had > 0 && SHEmptyRecycleBinW(IntPtr.Zero, null, 7) == 0 ? had : 0; } // our own alert already asked
            long freed = 0;
            var clock = Stopwatch.StartNew();
            foreach (string dir in j.Folders)
                foreach (FileInfo f in Walk(dir, j.Pattern, clock, 60))
                    try
                    {
                        if (!Old(f, j.MinAgeHours) || Protected(f.FullName) || j.YourCall && Blocked(f.FullName) || !j.ToBin && !j.Cache && Personal(f.FullName)) continue;
                        long n = f.Length; Current = f.Name;
                        if (j.ToBin) { RecycleBin.Delete(new[] { f.FullName }); if (File.Exists(f.FullName)) continue; } else f.Delete();
                        freed += n;
                        if (each != null) each(n);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
            return freed;
        }

        [StructLayout(LayoutKind.Sequential)] struct BinInfo { public int cbSize; public long bytes, items; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, ref BinInfo info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHEmptyRecycleBinW(IntPtr hwnd, string root, uint flags);

        // ---------- large files ----------
        public static List<PcFile> LargeFiles()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var roots = new List<string> { Path.Combine(home, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.MyMusic) };
            var found = new List<PcFile>();
            var clock = Stopwatch.StartNew();
            foreach (string r in roots.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.IsNullOrEmpty(r))
                    foreach (FileInfo f in Walk(r, "*", clock, 30))
                        try { if (f.Length >= 100L << 20 && (f.Attributes & FileAttributes.Offline) == 0) found.Add(new PcFile { Path = f.FullName, Size = f.Length }); } catch (IOException) { }
            return found.OrderByDescending(f => f.Size).Take(60).ToList();
        }

        public static bool StorageSenseOn { get { return Dword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 0) == 1; } }

        // ---------- memory ----------
        [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr process);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [StructLayout(LayoutKind.Sequential)] struct MemStatus { public uint len, load; public ulong phys, availPhys, page, availPage, virt, availVirt, ext; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStatus m);

        public static void Memory(out int load, out long free, out long total)
        {
            var m = new MemStatus { len = (uint)Marshal.SizeOf(typeof(MemStatus)) };
            GlobalMemoryStatusEx(ref m);
            load = (int)m.load; free = (long)m.availPhys; total = (long)m.phys;
        }

        // Asks other apps to give back idle memory. Never MacDock itself (paging it back in stalls the dock) or the app in front.
        public static long FreeMemory()
        {
            int load, front, self, session; long before, after, total;
            Memory(out load, out before, out total);
            GetWindowThreadProcessId(Native.GetForegroundWindow(), out front);
            using (Process me = Process.GetCurrentProcess()) { self = me.Id; session = me.SessionId; }
            foreach (Process p in Process.GetProcesses())
                using (p)
                {
                    try
                    {
                        if (p.Id == self || p.Id == front || p.SessionId != session || p.ProcessName.Equals("MacDock", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("dwm", StringComparison.OrdinalIgnoreCase)) continue;
                        IntPtr h = OpenProcess(0x0500, false, p.Id);
                        if (h == IntPtr.Zero) continue;
                        EmptyWorkingSet(h);
                        Native.CloseHandle(h);
                    }
                    catch (InvalidOperationException) { }
                }
            Memory(out load, out after, out total);
            return Math.Max(0, after - before);
        }

        // ---------- startup apps ----------
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        public static List<PcStartup> Startup()
        {
            var list = new List<PcStartup>();
            AddRun(list, Registry.CurrentUser, RunKey, "Run", false);
            AddRun(list, Registry.LocalMachine, RunKey, "Run", true);
            AddRun(list, Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run32", true);
            AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), false);
            AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), true);
            return list.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        static void AddRun(List<PcStartup> list, RegistryKey hive, string key, string approved, bool machine)
        {
            using (RegistryKey k = hive.OpenSubKey(key))
                if (k != null)
                    foreach (string n in k.GetValueNames())
                        if (n.Length > 0) list.Add(new PcStartup { Name = n, Command = Convert.ToString(k.GetValue(n)), Where = machine ? "All users" : "Your account", Approved = approved, Machine = machine, Enabled = IsOn(machine, approved, n) });
        }

        static void AddFolder(List<PcStartup> list, string dir, bool machine)
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.GetFiles(dir))
            {
                string n = Path.GetFileName(f);
                if (!n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) list.Add(new PcStartup { Name = n, Command = f, Where = machine ? "Startup folder, all users" : "Startup folder", Approved = "StartupFolder", Machine = machine, Enabled = IsOn(machine, "StartupFolder", n) });
            }
        }

        static bool IsOn(bool machine, string approved, string name)
        {
            using (RegistryKey k = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(ApprovedKey + approved))
            {
                var v = k == null ? null : k.GetValue(name) as byte[];
                return v == null || v.Length == 0 || (v[0] & 1) == 0;
            }
        }

        // The same switch Task Manager flips. Only the signed-in user's own entries: the others need an administrator.
        public static void SetStartup(PcStartup s, bool on)
        {
            if (s.Machine) return;
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(ApprovedKey + s.Approved))
            {
                var v = new byte[12];
                v[0] = (byte)(on ? 2 : 3);
                if (!on) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(v, 4);
                k.SetValue(s.Name, v, RegistryValueKind.Binary);
            }
            s.Enabled = on;
        }

        // ---------- browser ----------
        static int Dword(RegistryKey hive, string key, string name, int missing)
        {
            try { using (RegistryKey k = hive.OpenSubKey(key)) { object v = k == null ? null : k.GetValue(name); return v is int ? (int)v : missing; } }
            catch (System.Security.SecurityException) { return missing; }
        }

        static string Text(RegistryKey hive, string key, string name)
        {
            try { using (RegistryKey k = hive.OpenSubKey(key)) return k == null ? null : k.GetValue(name) as string; }
            catch (System.Security.SecurityException) { return null; }
        }

        static string Handler(string key)
        {
            string id = Text(Registry.CurrentUser, key + @"\UserChoice", "ProgId");
            if (id == null) return "Not set";
            string[,] known = { { "ChromeHTML", "Google Chrome" }, { "MSEdge", "Microsoft Edge" }, { "Firefox", "Firefox" }, { "Brave", "Brave" }, { "Opera", "Opera" }, { "Vivaldi", "Vivaldi" }, { "Acro", "Adobe Acrobat" } };
            for (int i = 0; i < known.GetLength(0); i++) if (id.StartsWith(known[i, 0], StringComparison.OrdinalIgnoreCase)) return known[i, 1];
            string name = Text(Registry.ClassesRoot, id + @"\Application", "ApplicationName");
            return name != null && !name.StartsWith("@") ? name : id;
        }

        public static List<PcFact> Browser()
        {
            const string url = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\", ext = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\";
            string smart = Text(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled");
            bool proxy = Dword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyEnable", 0) == 1;
            return new List<PcFact>
            {
                new PcFact { Name = "Default browser (https)", Value = Handler(url + "https") },
                new PcFact { Name = "Web links (http)", Value = Handler(url + "http") },
                new PcFact { Name = "HTML files", Value = Handler(ext + ".html") },
                new PcFact { Name = "PDF files", Value = Handler(ext + ".pdf") },
                new PcFact { Name = "SmartScreen for apps and files", Value = smart == "Off" ? "Off" : "On", Good = smart != "Off" },
                new PcFact { Name = "Proxy server", Value = proxy ? "In use. Check that you set it up" : "None", Good = !proxy }
            };
        }

        // ---------- pop-ups ----------
        public static readonly string[][] Tips =
        {
            new[] { "Tips and suggestions", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled" },
            new[] { "Suggested content in Settings", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338393Enabled" },
            new[] { "Suggestions in Start", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled" },
            new[] { "Welcome screens after updates", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled" },
            new[] { "Offers in File Explorer", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSyncProviderNotifications" },
            new[] { "Ads that use your advertising ID", @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled" }
        };
        const string Toasts = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";

        public static bool TipOn(string[] t) { return Dword(Registry.CurrentUser, t[1], t[2], 1) != 0; }
        public static void SetTip(string[] t, bool on) { using (RegistryKey k = Registry.CurrentUser.CreateSubKey(t[1])) k.SetValue(t[2], on ? 1 : 0, RegistryValueKind.DWord); }

        public static List<string> Senders()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Toasts))
                return k == null ? new List<string>() : k.GetSubKeyNames().Where(n => !n.StartsWith("{") || n.IndexOf('\\') > 0).OrderBy(SenderName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static string SenderName(string id)
        {
            string n = id.Split('!')[0];
            if (n.IndexOf('\\') >= 0) return Path.GetFileNameWithoutExtension(n);
            int under = n.IndexOf('_'); if (under > 0) { n = n.Substring(0, under); n = n.Substring(n.LastIndexOf('.') + 1); }
            if (n.StartsWith("Windows.SystemToast.")) n = n.Substring(20);
            else if (n.StartsWith("Microsoft.")) n = n.Substring(n.LastIndexOf('.') + 1);
            return n;
        }

        public static bool SenderOn(string id) { return Dword(Registry.CurrentUser, Toasts + "\\" + id, "Enabled", 1) != 0; }
        public static void SetSender(string id, bool on) { using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Toasts + "\\" + id)) k.SetValue("Enabled", on ? 1 : 0, RegistryValueKind.DWord); }

        // ---------- security and updates (read only) ----------
        public static List<PcFact> Security()
        {
            var list = new List<PcFact>();
            foreach (string[] kind in new[] { new[] { "AntiVirusProduct", "Antivirus" }, new[] { "FirewallProduct", "Third-party firewall" } })
            {
                try
                {
                    using (var q = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM " + kind[0]))
                    using (ManagementObjectCollection found = q.Get())
                        foreach (ManagementBaseObject o in found)
                        {
                            int state = Convert.ToInt32(o["productState"]);
                            bool on = (state & 0x1000) != 0, current = (state & 0x10) == 0;
                            list.Add(new PcFact { Name = kind[1] + ": " + o["displayName"], Value = !on ? "Off" : current ? "On" : "On, out of date", Good = on && current });
                        }
                }
                catch (Exception ex) { Program.Log("PC Manager security: " + ex.Message); }
            }
            const string fw = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\";
            bool wall = new[] { "DomainProfile", "StandardProfile", "PublicProfile" }.All(p => Dword(Registry.LocalMachine, fw + p, "EnableFirewall", 1) == 1);
            list.Add(new PcFact { Name = "Windows Firewall", Value = wall ? "On" : "Off for some networks", Good = wall || list.Any(f => f.Name.StartsWith("Third-party") && f.Good) });
            bool uac = Dword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1) == 1;
            list.Add(new PcFact { Name = "User Account Control", Value = uac ? "On" : "Off", Good = uac });
            return list;
        }

        public static bool RestartPending
        {
            get
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) return k != null;
            }
        }

        // Windows Update's local records only: nothing is searched for online or installed.
        public static List<PcFact> Updates()
        {
            var list = new List<PcFact> { new PcFact { Name = "Restart needed", Value = RestartPending ? "Yes" : "No", Good = !RestartPending } };
            try
            {
                object au = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate"));
                object results = Get(au, "Results");
                foreach (string[] n in new[] { new[] { "LastSearchSuccessDate", "Last checked" }, new[] { "LastInstallationSuccessDate", "Last installed" } })
                {
                    object v = Get(results, n[0]);
                    if (v is DateTime && ((DateTime)v).Year > 2000) list.Add(new PcFact { Name = n[1], Value = DateTime.SpecifyKind((DateTime)v, DateTimeKind.Utc).ToLocalTime().ToString("d MMM yyyy, HH:mm") });
                }
            }
            catch (Exception ex) { Program.Log("PC Manager updates: " + ex.Message); }
            return list;
        }

        static object Get(object o, string name) { return o.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, o, null); }
    }
}
