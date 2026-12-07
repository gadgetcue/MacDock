// Screen Time: which app is in front while you are active, kept on this PC only (%APPDATA%\MacDock\screentime.txt).
// One sample every 5 s of the foreground window; nothing is counted when idle, locked or asleep. No hooks, no network.
// Setting (dock.txt): screentime-on. Also here: the --screentime-shot test hook.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MacDock
{
    sealed class ScreenApp { public string Key, Name; public int Seconds; }

    sealed class ScreenPeriod
    {
        public int Total, Days;                     // seconds; days that have anything counted
        public int[] Bars;                          // seconds per hour (one day) or per day (a week)
        public int[] Stack, Cats;                   // one day only: per hour and category; per category
        public List<ScreenApp> Apps;                // most used first
    }

    static partial class ScreenUse
    {
        const int StepSeconds = 5, IdleMs = 120000, SaveSeconds = 15, KeepDays = 14;

        [StructLayout(LayoutKind.Sequential)] struct LASTINPUT { public uint Size, Time; }
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUT i);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        sealed class Day { public readonly int[] Hours = new int[24], Cats = new int[96]; public readonly Dictionary<string, int> Apps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); }

        static readonly object gate = new object(), fileGate = new object();
        static readonly Dictionary<string, Day> days = new Dictionary<string, Day>();
        static readonly Dictionary<string, string> paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase); // null while loading or when there is none
        static System.Threading.Timer timer;
        static bool loaded, dirty, test;
        static readonly Queue<KeyValuePair<string, string>> wanted = new Queue<KeyValuePair<string, string>>();
        static bool loading;
        static volatile bool locked;
        static DateTime sampled = DateTime.UtcNow, saved = DateTime.UtcNow;
        static int ticking;
        public static int Stamp;                    // bumps on every counted step, so widgets redraw as soon as the numbers change
        static uint lastPid;
        static string lastKey, lastPath;

        static string FilePath { get { return Path.Combine(AppPaths.DataDir, "screentime.txt"); } }
        public static bool Enabled { get { return SetCfg.GetBool("screentime-on", true); } }
        static string Key(DateTime d) { return d.ToString("yyyyMMdd", CultureInfo.InvariantCulture); }

        // Safe to call often; the first call loads the file and starts sampling off the UI thread.
        public static void Start()
        {
            lock (gate)
            {
                if (timer != null || test) return;
                timer = new System.Threading.Timer(_ => Tick(), null, 0, StepSeconds * 1000);
            }
            Microsoft.Win32.SystemEvents.SessionSwitch += (s, e) =>
            {
                if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock || e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect || e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteDisconnect) locked = true;
                else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock || e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleConnect || e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteConnect) locked = false;
            };
            System.Windows.Forms.Application.ApplicationExit += (s, e) => Save();
        }

        static void Tick()
        {
            if (Interlocked.Exchange(ref ticking, 1) == 1) return;
            try
            {
                if (!loaded) Load();
                DateTime now = DateTime.UtcNow;
                double gap = (now - sampled).TotalSeconds;
                sampled = now;
                // a long gap means the PC slept: never credit more than one step
                int add = (int)Math.Round(Math.Max(0, Math.Min(gap, StepSeconds + 1)));
                if (add > 0 && !locked && Enabled) Sample(add);
                if (dirty && (now - saved).TotalSeconds >= SaveSeconds) Save();
            }
            catch (Exception e) { Program.Log("Screen Time: " + e.Message); }
            finally { Interlocked.Exchange(ref ticking, 0); }
        }

        [StructLayout(LayoutKind.Sequential)] struct WINRECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out WINRECT r);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);

        // No input still counts while media plays or the front window is full screen (video, slideshow).
        static bool Watching(IntPtr w)
        {
            MediaInfo m = MacDock.Feed.Media;
            if (m != null && m.Playing) return true;
            // A maximized window with a title bar is not full screen, even when it reaches every edge.
            int style = GetWindowLong(w, -16);
            if ((style & 0x01000000) != 0 && (style & 0x00C00000) == 0x00C00000) return false;
            WINRECT r;
            return GetWindowRect(w, out r) && Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).Contains(System.Windows.Forms.Screen.FromHandle(w).Bounds);
        }

        static void Sample(int seconds)
        {
            var info = new LASTINPUT { Size = 8 };
            bool idle = GetLastInputInfo(ref info) && unchecked((uint)Environment.TickCount - info.Time) > IdleMs;
            IntPtr w = Native.GetForegroundWindow();
            uint pid;
            if (w == IntPtr.Zero || Native.IsIconic(w) || Native.GetWindowThreadProcessId(w, out pid) == 0) return;
            // Desktop, taskbar and task switcher belong to Explorer but are not use of File Explorer.
            var cls = new StringBuilder(64); GetClassName(w, cls, 64);
            string cn = cls.ToString();
            if (cn == "Progman" || cn == "WorkerW" || cn == "Shell_TrayWnd" || cn == "Shell_SecondaryTrayWnd" || cn == "TaskListThumbnailWnd" || cn == "MultitaskingViewFrame" || cn == "XamlExplorerHostIslandWindow" || cn == "ForegroundStaging" || cn == "TopLevelWindowForOverflowXamlIsland") return;
            if (idle && !Watching(w)) return;
            if (pid != lastPid)
            {
                string path = ImagePath(pid);
                if (path == null) return;
                string key = Path.GetFileNameWithoutExtension(path);
                // Store apps sit inside a host window: count the app in it, not the host.
                if (key.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    uint host = pid; string inner = null;
                    EnumChildWindows(w, (c, l) =>
                    {
                        uint p; Native.GetWindowThreadProcessId(c, out p);
                        if (p != host) inner = ImagePath(p);
                        return inner == null;
                    }, IntPtr.Zero);
                    if (inner != null) { path = inner; key = Path.GetFileNameWithoutExtension(inner); }
                    else lastPid = 0;
                }
                if (!key.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) lastPid = pid;
                lastKey = key.Replace("|", " "); lastPath = path;
            }
            if (lastKey.Equals("LockApp", StringComparison.OrdinalIgnoreCase) || lastKey.Equals("LogonUI", StringComparison.OrdinalIgnoreCase) || lastKey.Equals("MacDock", StringComparison.OrdinalIgnoreCase)) return;
            string name = Describe(lastKey, lastPath);
            lock (gate)
            {
                paths[lastKey] = lastPath; names[lastKey] = name;
                Count(DateTime.Now, lastKey, seconds);
                dirty = true; Stamp++;
            }
        }

        static void Count(DateTime when, string key, int seconds)
        {
            Day d = DayFor(Key(when));
            d.Hours[when.Hour] += seconds;
            d.Cats[when.Hour * 4 + Category(key)] += seconds;
            int n; d.Apps.TryGetValue(key, out n); d.Apps[key] = n + seconds;
        }

        static Day DayFor(string key)
        {
            Day d;
            if (!days.TryGetValue(key, out d)) days[key] = d = new Day();
            return d;
        }

        static string ImagePath(uint pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid); // query limited information
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024); int len = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref len) ? sb.ToString() : null;
            }
            finally { Native.CloseHandle(h); }
        }

        // The app's own name from its file, read once per app (never on the UI thread).
        static string Describe(string key, string path)
        {
            lock (gate) { string known; if (names.TryGetValue(key, out known)) return known; }
            if (key.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) return "Windows apps";
            if (key.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return "File Explorer";
            string name = null;
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) name = FileVersionInfo.GetVersionInfo(path).FileDescription; }
            catch (Exception e) { Program.Log("Screen Time name: " + e.Message); }
            name = (name ?? "").Trim();
            if (name.Length > 0 && name.Length <= 40) return name;
            return key.Length == 0 ? key : char.ToUpper(key[0]) + key.Substring(1);
        }

        // The app's icon, or null until the worker has loaded it (or when it has none).
        public static Bitmap Icon(string key)
        {
            string path;
            lock (gate)
            {
                Bitmap b;
                if (icons.TryGetValue(key, out b)) return b;
                if (!paths.TryGetValue(key, out path)) return null;
                icons[key] = null;
                wanted.Enqueue(new KeyValuePair<string, string>(key, path));
                if (loading) return null;
                loading = true;
            }
            var t = new Thread(LoadIcons) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA); // shell icon calls
            t.Start();
            return null;
        }

        // One worker, one icon at a time; it ends when the queue is empty.
        static void LoadIcons()
        {
            while (true)
            {
                KeyValuePair<string, string> next;
                lock (gate)
                {
                    if (wanted.Count == 0) { loading = false; return; }
                    next = wanted.Dequeue();
                }
                try
                {
                    if (!File.Exists(next.Value)) continue;
                    using (Bitmap big = ShellIcons.Load(next.Value, 128) ?? DockForm.LoadShellIcon(next.Value, 0, 0) ?? Associated(next.Value))
                    {
                        if (big == null) continue;
                        var small = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.DrawImage(big, 0, 0, 64, 64); }
                        lock (gate) icons[next.Key] = small;
                    }
                }
                catch (Exception e) { Program.Log("Screen Time icon " + next.Key + ": " + e.Message); }
            }
        }

        static Bitmap Associated(string path)
        {
            using (System.Drawing.Icon i = System.Drawing.Icon.ExtractAssociatedIcon(path)) return i == null ? null : i.ToBitmap();
        }

        // Today, or the last seven days.
        public static ScreenPeriod Read(bool week)
        {
            var r = new ScreenPeriod { Bars = new int[week ? 7 : 24] };
            var sum = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            lock (gate)
            {
                for (int i = 0; i < (week ? 7 : 1); i++)
                {
                    Day d;
                    if (!days.TryGetValue(Key(DateTime.Today.AddDays(-i)), out d)) continue;
                    int total = 0;
                    foreach (var kv in d.Apps) { int n; sum.TryGetValue(kv.Key, out n); sum[kv.Key] = n + kv.Value; total += kv.Value; }
                    if (total == 0) continue;
                    r.Total += total; r.Days++;
                    if (week) r.Bars[6 - i] = total; else Array.Copy(d.Hours, r.Bars, 24);
                }
                r.Apps = sum.Select(kv =>
                {
                    string name;
                    return new ScreenApp { Key = kv.Key, Seconds = kv.Value, Name = names.TryGetValue(kv.Key, out name) ? name : kv.Key };
                }).OrderByDescending(a => a.Seconds).ToList();
            }
            return r;
        }

        public static string Span(int s) { return s < 60 ? (s > 0 ? "<1m" : "0m") : s < 3600 ? s / 60 + "m" : s / 3600 + "h " + s / 60 % 60 + "m"; }

        // ---------- file: "p|app|path", "h|day|24 hourly seconds", "a|day|app|seconds" ----------

        static void Load()
        {
            try
            {
                bool own = File.Exists(FilePath);
                // First run: take over what the older dock widget counted ("day|app|seconds").
                string from = own ? FilePath : Path.Combine(AppPaths.DataDir, "widget-screentime.txt");
                string[] lines = File.Exists(from) ? File.ReadAllLines(from, Encoding.UTF8) : new string[0];
                var apps = new List<string>();
                lock (gate)
                    foreach (string line in lines)
                    {
                        string[] x = (own ? line : "a|" + line).Split('|');
                        int n;
                        if (x.Length == 3 && x[0] == "p") { paths[x[1]] = x[2]; apps.Add(x[1]); }
                        else if (x.Length == 3 && x[0] == "h")
                        {
                            Day d = DayFor(x[1]); string[] v = x[2].Split(',');
                            for (int i = 0; i < 24 && i < v.Length; i++) if (int.TryParse(v[i], out n)) d.Hours[i] = n;
                        }
                        else if (x.Length == 3 && x[0] == "c")
                        {
                            Day d = DayFor(x[1]); string[] v = x[2].Split(',');
                            for (int i = 0; i < 96 && i < v.Length; i++) if (int.TryParse(v[i], out n)) d.Cats[i] = n;
                        }
                        else if (x.Length == 4 && x[0] == "a" && int.TryParse(x[3], out n)) DayFor(x[1]).Apps[x[2]] = n;
                    }
                foreach (string key in apps)
                {
                    string path; lock (gate) path = paths[key];
                    string name = Describe(key, path);
                    lock (gate) names[key] = name;
                }
                loaded = true;
            }
            catch (IOException e) { Program.Log("Screen Time load: " + e.Message); } // try again next step; never overwrite an unread file
        }

        static void Save()
        {
            if (!loaded || test) return;
            var l = new List<string>();
            lock (gate)
            {
                string oldest = Key(DateTime.Today.AddDays(1 - KeepDays));
                foreach (string old in days.Keys.Where(k => string.CompareOrdinal(k, oldest) < 0).ToList()) days.Remove(old);
                var used = new HashSet<string>(days.Values.SelectMany(d => d.Apps.Keys), StringComparer.OrdinalIgnoreCase);
                foreach (var p in paths) if (used.Contains(p.Key)) l.Add("p|" + p.Key + "|" + p.Value);
                foreach (var d in days.OrderBy(d => d.Key))
                {
                    l.Add("h|" + d.Key + "|" + string.Join(",", d.Value.Hours));
                    l.Add("c|" + d.Key + "|" + string.Join(",", d.Value.Cats));
                    foreach (var a in d.Value.Apps) l.Add("a|" + d.Key + "|" + a.Key + "|" + a.Value);
                }
                dirty = false; saved = DateTime.UtcNow;
            }
            lock (fileGate)
                try
                {
                    Directory.CreateDirectory(AppPaths.DataDir);
                    string tmp = FilePath + ".tmp";
                    File.WriteAllLines(tmp, l, Encoding.UTF8);
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
                }
                catch (Exception e) { dirty = true; Program.Log("Screen Time save: " + e.Message); }
        }

        // Sample data for the picture test; never saved.
        public static void FillSample()
        {
            lock (gate)
            {
                test = true; days.Clear(); paths.Clear(); names.Clear();
                string sys = Environment.GetFolderPath(Environment.SpecialFolder.System), win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string[] apps = { "explorer", "notepad", "mspaint", "cmd", "calc" }, shown = { "File Explorer", "Notepad", "Paint", "A very long application name that must be cut", "Calculator" };
                for (int i = 0; i < apps.Length; i++) { paths[apps[i]] = Path.Combine(i == 0 ? win : sys, apps[i] + ".exe"); names[apps[i]] = shown[i]; }
                for (int d = 0; d < 7; d++)
                    for (int h = 8; h <= (d == 0 ? 17 : 21); h++)
                        Count(DateTime.Today.AddDays(-d).AddHours(h), apps[(h + d) % 3 == 0 ? (h + d) % 5 : h % 2], 600 + (h * 397 + d * 211) % 2400);
            }
            foreach (string k in paths.Keys.ToList()) Icon(k);
        }
    }

    // "--screentime-shot <folder>": pictures of the expanded views with sample data, then exits.
    static class ScreenTimeShot
    {
        public static int Run(string dir)
        {
            try
            {
                Typography.Configure(AppPaths.Config);
                Directory.CreateDirectory(dir);
                ScreenUse.FillSample();
                Thread.Sleep(8000); // icons load on a worker
                foreach (float s in new[] { 1f, 1.25f })
                {
                    string tag = s == 1f ? "100" : "125";
                    IslandSheet.SaveOne("screentime", Path.Combine(dir, "day" + tag + ".png"), s);
                    IslandForm.ScreenTimeView.ShowWeek(true);
                    IslandSheet.SaveOne("screentime", Path.Combine(dir, "week" + tag + ".png"), s);
                    IslandForm.ScreenTimeView.ShowWeek(false);
                }
                return 0;
            }
            catch (Exception e) { File.WriteAllText(Path.Combine(dir, "error.txt"), e.ToString()); return 1; }
        }
    }
}
