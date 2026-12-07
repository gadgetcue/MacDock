using System;
using System.IO;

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
}
