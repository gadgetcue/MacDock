using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace MacDock.Tests
{
    static class DockLogTests
    {
        static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "macdock-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        [Test]
        public static void WritesLevelsAndFlushes()
        {
            string d = TempDir();
            DockLog.DirOverride = d;
            try
            {
                DockLog.Info("hello info");
                DockLog.Debug("hidden debug");
                DockLog.Flush();
                string text = File.ReadAllText(Path.Combine(d, "dock.log"));
                Assert.True(text.Contains("INFO  hello info"), "info line written");
                Assert.False(text.Contains("hidden debug"), "debug below the default level");
            }
            finally { DockLog.DirOverride = null; Directory.Delete(d, true); }
        }

        [Test]
        public static void RotatesWhenTooBig()
        {
            string d = TempDir();
            DockLog.DirOverride = d;
            try
            {
                File.WriteAllText(Path.Combine(d, "dock.log"), new string('x', (int)DockLog.MaxBytes + 10));
                DockLog.Error("after rotate");
                Assert.True(File.Exists(Path.Combine(d, "dock.1.log")), "old log kept as dock.1.log");
                Assert.True(new FileInfo(Path.Combine(d, "dock.log")).Length < 1000, "new log started");
            }
            finally { DockLog.DirOverride = null; Directory.Delete(d, true); }
        }

        [Test]
        public static void SwallowedCountsPerPlace()
        {
            string d = TempDir();
            DockLog.DirOverride = d;
            try
            {
                for (int i = 0; i < 3; i++) DockLog.Swallowed(new IOException("busy"), "X.cs", 7);
                DockLog.Flush();
                Assert.Equal(3, DockLog.SwallowedCount("X.cs:7"), "count");
                string text = File.ReadAllText(Path.Combine(d, "dock.log"));
                Assert.Equal(1, text.Split(new[] { "ignored IOException" }, StringSplitOptions.None).Length - 1, "logged once");
            }
            finally { DockLog.DirOverride = null; Directory.Delete(d, true); }
        }
    }

    static class SettingsDefaultTests
    {
        // A setting read in two places with different defaults behaves differently depending on which screen reads it first.
        [Test]
        public static void EachSettingHasOneDefault()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "mac-dock"))) dir = Path.GetDirectoryName(dir);
            Assert.True(dir != null, "found the mac-dock source folder");
            var rx = new Regex(@"SetCfg\.Get\w*\(""([^""]+)"",\s*([^,)]+)");
            var seen = new Dictionary<string, HashSet<string>>();
            foreach (string f in Directory.GetFiles(Path.Combine(dir, "mac-dock"), "*.cs", SearchOption.AllDirectories))
                foreach (Match m in rx.Matches(File.ReadAllText(f)))
                {
                    HashSet<string> d;
                    if (!seen.TryGetValue(m.Groups[1].Value, out d)) seen[m.Groups[1].Value] = d = new HashSet<string>();
                    d.Add(m.Groups[2].Value.Trim());
                }
            var bad = seen.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key + " = " + string.Join(" / ", kv.Value)).ToList();
            Assert.True(seen.Count > 50, "found settings reads (" + seen.Count + ")");
            Assert.True(bad.Count == 0, "settings with conflicting defaults: " + string.Join("; ", bad));
        }
    }
}
