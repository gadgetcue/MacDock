using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

// Small isolated host: no application startup, global hooks, taskbar changes or user configuration.
namespace MacDock
{
    static class AppPaths { internal static string Config; }
    static class SetCfg { internal static void RefreshMemory() { } }
    static class DockScan { internal static void Kick() { } }
    static class Program { internal static void Log(Exception e) { Console.Error.WriteLine(e); } internal static void Log(string s) { Console.Error.WriteLine(s); } }
    class Item { public string Target; }
    static class IconDisk
    {
        internal static Bitmap TryLoad(string key, string target) { return null; }
        internal static void Save(string key, string target, Bitmap image) { }
    }
    static class ResponsivenessTests
    {
        static void Check(bool condition, string text) { if (!condition) throw new Exception(text); Console.WriteLine("PASS " + text); }
        static void Until(Func<bool> done, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (!done() && sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(10); }
            if (!done()) throw new Exception("Timed out waiting for worker");
        }
        static object Field(Type t, string name) { return t.GetField(name, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null); }
        [STAThread]
        static int Main()
        {
            try
            {
                AppPaths.Config = Path.Combine(Path.GetTempPath(), "macdock-test-" + Guid.NewGuid() + ".txt");
                File.WriteAllLines(AppPaths.Config, new[] { "# retained", "@x old", "app.exe", "---", "folder" });
                ConfigStore.Refresh();
                object io = Field(typeof(ConfigStore), "io");
                Monitor.Enter(io);
                try
                {
                    var sw = Stopwatch.StartNew();
                    for (int i = 0; i < 300; i++) { int n = i; ConfigStore.Edit(lines => lines[1] = "@x " + n); }
                    Check(sw.ElapsedMilliseconds < 1000, "300 config edits do not wait for blocked disk writer");
                    Check(ConfigStore.Snapshot()[1] == "@x 299", "config snapshot immediately exposes final edit");
                }
                finally { Monitor.Exit(io); }
                Until(() => File.ReadAllLines(AppPaths.Config)[1] == "@x 299", 5000);
                Check(File.ReadAllLines(AppPaths.Config).SequenceEqual(ConfigStore.Snapshot()), "ordered config save retains comments, pins and separators");

                var gate = new ManualResetEvent(false); int reads = 0;
                Func<int> slow = () => { Interlocked.Increment(ref reads); gate.WaitOne(); return 42; };
                var timer = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++) UiMetadata.Get("same", slow, -1);
                UiMetadata.Get("second", slow, -1);
                Until(() => Volatile.Read(ref reads) == 2, 3000);
                Check(timer.ElapsedMilliseconds < 1000, "metadata lookups return while both workers are blocked");
                Check(reads == 2, "duplicate metadata requests run once per key");
                for (int i = 0; i < 1000; i++) UiMetadata.Get("queued" + i, () => 0, -1);
                Check(((ICollection)Field(typeof(UiMetadata), "jobs")).Count <= 256, "metadata queue stays bounded");
                gate.Set(); Until(() => UiMetadata.Get("same", slow, -1) == 42, 3000);

                using (var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000) })
                {
                    var handle = form.Handle;
                    var iconGate = new ManualResetEvent(false); int builds = 0, delivered = 0;
                    IconWorker.Build = it => { Interlocked.Increment(ref builds); if (it.Target == "old") iconGate.WaitOne(); return new Bitmap(2, 2); };
                    IconWorker.WebFallback = it => false;
                    IconWorker.Ready = (key, bmp) => { delivered++; bmp.Dispose(); };
                    timer.Restart();
                    IconWorker.Request(form, "icon", new Item { Target = "old" }, false, false, 150);
                    Until(() => Volatile.Read(ref builds) == 1, 3000);
                    Check(timer.ElapsedMilliseconds < 1000, "icon request does not synchronously wait for extraction");
                    IconWorker.Invalidate();
                    IconWorker.Request(form, "icon", new Item { Target = "new" }, false, false, 0);
                    iconGate.Set(); Until(() => delivered == 1, 3000);
                    Check(builds == 2 && delivered == 1, "invalidated icon result is discarded and current generation delivered");

                    int stalled = 0, recovered = 0;
                    UiStallWatch.Start(form, line => { if (line.Contains("begin")) Interlocked.Increment(ref stalled); if (line.Contains("recovered")) Interlocked.Increment(ref recovered); }, () => "test-block");
                    Thread.Sleep(2400); // Intentionally stop the UI pump, not the watchdog.
                    Check(Volatile.Read(ref stalled) == 1, "watchdog reports UI stall once after 1.5 seconds");
                    Until(() => Volatile.Read(ref recovered) == 1, 3000);
                    Check(recovered == 1, "watchdog reports recovery when UI pump resumes");
                }
                File.Delete(AppPaths.Config);
                Console.WriteLine("All responsiveness tests passed."); return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
