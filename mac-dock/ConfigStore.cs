using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MacDock
{
    // Short memory-only transactions on UI; one ordered, coalescing disk writer.
    static class ConfigStore
    {
        static readonly object gate = new object(), io = new object();
        static readonly AutoResetEvent wake = new AutoResetEvent(false);
        static string[] lines = new string[0];
        static long revision, saved;
        static bool exists;
        static DateTime stamp;
        static ConfigStore() { new Thread(WriteLoop) { IsBackground = true, Name = "Dock config" }.Start(); }
        internal static DateTime Stamp { get { lock (gate) return stamp; } }
        internal static string[] Snapshot() { lock (gate) return (string[])lines.Clone(); }
        internal static void Defaults(string[] defaults)
        {
            lock (gate) { if (exists || revision != 0) return; lines = (string[])defaults.Clone(); revision++; stamp = DateTime.UtcNow; }
            wake.Set();
        }
        internal static void Edit(Action<List<string>> edit)
        {
            lock (gate)
            {
                var next = new List<string>(lines); edit(next);
                if (lines.SequenceEqual(next)) return;
                lines = next.ToArray(); revision++; stamp = DateTime.UtcNow;
            }
            SetCfg.RefreshMemory(); wake.Set(); DockScan.Kick();
        }
        // Startup/scanner only. Never hold the memory lock over filesystem calls.
        internal static void Refresh()
        {
            long before; lock (gate) { if (revision != saved) return; before = revision; }
            try
            {
                lock (io)
                {
                    bool found = File.Exists(AppPaths.Config);
                    var next = found ? File.ReadAllLines(AppPaths.Config) : new string[0];
                    var at = found ? File.GetLastWriteTimeUtc(AppPaths.Config) : DateTime.MinValue;
                    lock (gate)
                    {
                        if (revision != before || revision != saved) return;
                        exists = found; lines = next; stamp = at;
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }
        static void WriteLoop()
        {
            long failed = -1;
            while (true)
            {
                wake.WaitOne(1000);
                string[] next; long version;
                lock (gate) { if (saved == revision) continue; next = lines; version = revision; }
                try
                {
                    lock (io)
                    {
                        string path = AppPaths.Config, temp = path + ".writing";
                        File.WriteAllLines(temp, next, new UTF8Encoding(true));
                        if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
                        lock (gate) { saved = version; exists = true; }
                    }
                    failed = -1;
                }
                catch (Exception ex) { if (failed != version) { failed = version; Program.Log("Config save pending; retrying: " + ex); } }
            }
        }
    }
}
