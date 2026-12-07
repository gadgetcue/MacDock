// App details (file description, shortcut target, kind, file time) without ever waiting on a slow or busy drive.
// The UI gets the last known value at once (kept on C: in %APPDATA%\MacDock\appinfo.tsv) or null; the file is read on a
// background thread, one per drive so a stalled D: never holds up C:, and Changed fires when a value differs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace MacDock
{
    static class AppInfo
    {
        sealed class Job { public string Key, Path; public Func<string, string> Read; }
        static readonly string Store = Path.Combine(AppPaths.DataDir, "appinfo.tsv");
        static readonly Dictionary<string, string> cache = Load();
        static readonly Dictionary<string, int> readAt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // read or queued this session
        static readonly Dictionary<string, Queue<Job>> lanes = new Dictionary<string, Queue<Job>>(StringComparer.OrdinalIgnoreCase);
        static bool dirty;
        public static Action Changed; // called on a worker thread

        static readonly char SystemLetter = char.ToUpperInvariant(Environment.SystemDirectory[0]);

        // Anything not on the Windows drive: another disk, a removable drive or a network path.
        public static bool Slow(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 2) return false;
            if (path.StartsWith(@"\\")) return true;
            return path[1] == ':' && char.ToUpperInvariant(path[0]) != SystemLetter;
        }

        // Test hook: <exe folder>\scratch\slowread.test holds a delay in ms added to every file read on a non-system drive.
        static readonly int testDelay = TestDelay();
        static int TestDelay()
        {
#if !SELFTEST
            return 0; // test hook: only in -SelfTest builds
#endif
            try { string f = Path.Combine(AppPaths.ExeDir, "scratch", "slowread.test"); int ms; if (File.Exists(f) && int.TryParse(File.ReadAllText(f).Trim(), out ms)) { Program.Log("TEST slow drive reads: +" + ms + " ms"); return ms; } }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return 0;
        }
        public static void Probe(string path) { if (testDelay > 0 && Slow(path)) Thread.Sleep(testDelay); }

        // "" when the file has no description, null while it is not known yet.
        public static string Description(string path) { return Get("D", path, p => (FileVersionInfo.GetVersionInfo(p).FileDescription ?? "").Trim()); }

        public static string Get(string kind, string path, Func<string, string> read)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string key = kind + "|" + path, value;
            lock (cache)
            {
                cache.TryGetValue(key, out value);
                int at;
                if (!readAt.TryGetValue(key, out at) || unchecked(Environment.TickCount - at) > 600000)
                {
                    readAt[key] = Environment.TickCount;
                    string lane = path.Length > 1 && path[1] == ':' ? path.Substring(0, 2) : "other";
                    Queue<Job> q;
                    if (!lanes.TryGetValue(lane, out q))
                    {
                        lanes[lane] = q = new Queue<Job>();
                        Queue<Job> mine = q;
                        var t = new Thread(() => Loop(mine)) { IsBackground = true, Name = "AppInfo " + lane };
                        t.SetApartmentState(ApartmentState.STA); // shortcut COM calls
                        t.Start();
                    }
                    q.Enqueue(new Job { Key = key, Path = path, Read = read });
                    Monitor.PulseAll(cache);
                }
            }
            return value;
        }

        public static string Recall(string kind, string path)
        {
            string value;
            lock (cache) return cache.TryGetValue(kind + "|" + path, out value) ? value : null;
        }

        public static void Remember(string kind, string path, string value)
        {
            lock (cache) { string old; if (cache.TryGetValue(kind + "|" + path, out old) && old == value) return; cache[kind + "|" + path] = value; dirty = true; }
        }

        static void Loop(Queue<Job> q)
        {
            while (true)
            {
                Job j;
                lock (cache) { while (q.Count == 0) Monitor.Wait(cache); j = q.Dequeue(); }
                var sw = Stopwatch.StartNew();
                string value = null;
                try { Probe(j.Path); value = j.Read(j.Path); }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // missing or unreadable: keep what is cached
                if (sw.ElapsedMilliseconds >= 1000) Program.Log("SLOW app-detail read (background, dock unaffected) " + sw.ElapsedMilliseconds + " ms " + j.Key);
                bool changed = false, idle;
                lock (cache)
                {
                    string old;
                    if (value != null && (!cache.TryGetValue(j.Key, out old) || old != value)) { cache[j.Key] = value; changed = dirty = true; }
                    idle = q.Count == 0;
                }
                if (changed) { var c = Changed; if (c != null) try { c(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
                if (idle) Save();
            }
        }

        static Dictionary<string, string> Load()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(Store))
                    foreach (string line in File.ReadAllLines(Store, Encoding.UTF8))
                    {
                        int tab = line.IndexOf('\t');
                        if (tab > 0) d[line.Substring(0, tab)] = line.Substring(tab + 1);
                    }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return d;
        }

        static readonly object saveGate = new object();
        public static void Save()
        {
            lock (saveGate)
            {
                var lines = new List<string>();
                lock (cache) { if (!dirty) return; dirty = false; foreach (var kv in cache) lines.Add(kv.Key + "\t" + kv.Value.Replace('\r', ' ').Replace('\n', ' ')); }
                try { Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteLines(Store, lines.ToArray(), Encoding.UTF8); }
                catch (Exception ex) { Program.Log("AppInfo save: " + ex.Message); }
            }
        }
    }
}
