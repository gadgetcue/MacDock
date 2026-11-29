using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // Keeps window/config/target scans off the UI thread. A background thread takes a snapshot about once a second (open windows,
    // Recycle Bin state, which pinned targets exist, file stamps, dock.txt stamp); the UI only reads the latest snapshot.
    static class DockScan
    {
        internal sealed class Snap
        {
            public Dictionary<string, List<IntPtr>> Running;
            public bool TrashFull;
            public Dictionary<string, Kind?> Kinds; // null: target does not exist
            public Dictionary<string, long> Stamps;
            public DateTime ConfigStamp;
            public string[] ConfigLines;
            public string Sig;
        }

        static volatile Snap latest;
        static int scanStart; static volatile bool scanning;
        public static int RunningMs { get { return scanning ? unchecked(Environment.TickCount - scanStart) : 0; } }
        static volatile string[] wanted = new string[0];
        static readonly AutoResetEvent wake = new AutoResetEvent(false);
        static readonly object gate = new object();
        static string configPath;
        static int notificationPending;
        static bool trashFull; static long trashAt;

        public static Snap Latest { get { return latest; } }
        public static void Kick() { wake.Set(); }

        // Targets the UI will ask about (pinned entries); running windows' exes are added by the scan itself.
        public static void Want(IEnumerable<string> targets)
        {
            var a = targets.Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var cur = wanted;
            if (a.Length != cur.Length || a.Except(cur, StringComparer.OrdinalIgnoreCase).Any()) { wanted = a; Kick(); }
        }

        // Configure the worker without synchronous enumeration during window creation.
        public static void Configure(string cfg) { configPath = cfg; Kick(); }

        public static void Start(Control ui, Action changed)
        {
            var t = new Thread(() =>
            {
                while (true)
                {
                    wake.WaitOne(1000);
                    try
                    {
                        if (ui.IsDisposed) return;
                        var sw = Stopwatch.StartNew();
                        scanStart = Environment.TickCount; scanning = true;
                        Snap old = latest, s; try { s = Scan(); } finally { scanning = false; }
                        latest = s;
                        if (sw.ElapsedMilliseconds >= 1000) Program.Log("SLOW DockScan (background, dock unaffected) " + sw.ElapsedMilliseconds + " ms");
                        if (old == null || old.Sig != s.Sig || old.TrashFull != s.TrashFull || old.ConfigStamp != s.ConfigStamp || !SameStamps(old, s))
                            if (ui.IsHandleCreated && Interlocked.Exchange(ref notificationPending, 1) == 0)
                            {
                                try { ui.BeginInvoke((Action)(() => { Interlocked.Exchange(ref notificationPending, 0); changed(); })); }
                                catch { Interlocked.Exchange(ref notificationPending, 0); throw; }
                            }
                    }
                    catch (Exception ex) { Program.Log(ex); }
                }
            });
            t.IsBackground = true; t.Name = "DockScan"; t.SetApartmentState(ApartmentState.STA); t.Start();
        }

        static bool SameStamps(Snap a, Snap b)
        {
            foreach (var kv in b.Stamps) { long v; if (a.Stamps.TryGetValue(kv.Key, out v) && v != kv.Value) return false; }
            return true;
        }

        static Snap Scan()
        {
            lock (gate)
            {
                SetCfg.Refresh();
                var s = new Snap();
                s.Running = DockForm.EnumerateRunningWindows();
                long now = Environment.TickCount;
                if (trashAt == 0 || now - trashAt > 3000) { trashFull = RecycleBin.IsFull(); trashAt = now == 0 ? 1 : now; } // SHQueryRecycleBin walks every drive
                s.TrashFull = trashFull;
                s.Kinds = new Dictionary<string, Kind?>(StringComparer.OrdinalIgnoreCase);
                s.Stamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (string t in wanted)
                {
                    Kind k; s.Kinds[t] = DockForm.TryClassify(t, out k) ? (Kind?)k : null;
                    s.Stamps[t] = DockForm.FileStamp(t);
                }
                foreach (string t in s.Running.Keys) if (!s.Stamps.ContainsKey(t)) s.Stamps[t] = DockForm.FileStamp(t);
                s.ConfigStamp = ConfigStore.Stamp; s.ConfigLines = ConfigStore.Snapshot();
                var sb = new System.Text.StringBuilder();
                foreach (var kv in s.Running.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                { sb.Append(kv.Key).Append('='); foreach (IntPtr h in kv.Value) sb.Append(h.ToInt64()).Append(','); sb.Append('|'); }
                foreach (var kv in s.Kinds) sb.Append(kv.Key).Append(':').Append(kv.Value).Append('|');
                s.Sig = sb.ToString();
                return s;
            }
        }

        // A copy for one rebuild: the UI may hand these lists to items, so they never share the snapshot's own lists.
        public static Dictionary<string, List<IntPtr>> RunningCopy()
        {
            var r = new Dictionary<string, List<IntPtr>>(StringComparer.OrdinalIgnoreCase);
            Snap s = latest; if (s == null) return r;
            foreach (var kv in s.Running) r[kv.Key] = new List<IntPtr>(kv.Value);
            return r;
        }

        public static bool TrashFull() { Snap s = latest; return s != null ? s.TrashFull : trashFull; }

        // Unknown target (just pinned): use a syntax-only fallback until the scanner resolves it.
        public static bool Classify(string target, out Kind kind)
        {
            Snap s = latest; Kind? k;
            if (s != null && target != null && s.Kinds.TryGetValue(target, out k)) { kind = k ?? Kind.File; return k.HasValue; }
            // Preserve a newly pinned item while the worker resolves its actual kind/existence.
            kind = Kind.File;
            if (string.IsNullOrEmpty(target)) return false;
            if (target == "[start]") kind = Kind.Start;
            else if (target == "[apps]") kind = Kind.Launchpad;
            else if (RecycleBin.IsTarget(target)) kind = Kind.Trash;
            else if (ShellIcons.IsAppsFolderItem(target) || target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) kind = Kind.App;
            else if (target.IndexOf("://", StringComparison.Ordinal) > 0 || target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) kind = Kind.Url;
            Kick(); return true;
        }

        public static long Stamp(string target)
        {
            Snap s = latest; long v;
            if (s != null && target != null && s.Stamps.TryGetValue(target, out v)) return v;
            if (string.IsNullOrEmpty(target) || target.Length < 3 || target[1] != ':') return 0; // FileStamp is 0 for these anyway
            return 0; // Worker will publish the stamp; never stat a drive on the UI thread.
        }
    }

}
