using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class IconWorker
    {
        sealed class Job { public int Generation; public string Key; public Item It; public bool Disk, Force; public Bitmap Result; }
        static readonly Queue<Job> queue = new Queue<Job>();
        static readonly Dictionary<string, Job> pending = new Dictionary<string, Job>(StringComparer.OrdinalIgnoreCase);
        static Thread thread;
        static int generation;
        internal static void Invalidate() { lock (queue) { generation++; queue.Clear(); pending.Clear(); } }
        internal static Func<Item, Bitmap> Build;      // DockForm.BuildIcon
        internal static Func<Item, bool> WebFallback;  // true: do not keep this icon on disk
        internal static Action<string, Bitmap> Ready;  // runs on the UI thread

        // Always returns immediately; results arrive later through Ready on the UI thread.
        public static Bitmap Request(Control ui, string key, Item it, bool disk, bool force, int waitMs)
        {
            Job j;
            lock (queue)
            {
                if (!pending.TryGetValue(key, out j) && pending.Count < 256 && queue.Count < 256)
                {
                    j = new Job { Generation = generation, Key = key, It = it, Disk = disk, Force = force };
                    pending[key] = j; queue.Enqueue(j); Monitor.Pulse(queue);
                    if (thread == null) { thread = new Thread(() => Loop(ui)); thread.IsBackground = true; thread.Name = "IconWorker"; thread.SetApartmentState(ApartmentState.STA); thread.Start(); }
                }
            }
            return null;
        }

        public static bool IsPending(string key) { lock (queue) return pending.ContainsKey(key); }

        static void Loop(Control ui)
        {
            while (true)
            {
                Job j;
                lock (queue) { while (queue.Count == 0) Monitor.Wait(queue); j = queue.Dequeue(); }
                var sw = Stopwatch.StartNew();
                Bitmap b = null;
                try
                {
                    if (j.Disk && !j.Force) b = IconDisk.TryLoad(j.Key, j.It.Target);
                    if (b == null) { b = Build(j.It); if (b != null && j.Disk && !WebFallback(j.It)) IconDisk.Save(j.Key, j.It.Target, b); }
                }
                catch (Exception ex) { Program.Log(ex); }
                if (sw.ElapsedMilliseconds >= 1000) Program.Log("SLOW icon build (background, dock unaffected) " + sw.ElapsedMilliseconds + " ms " + j.Key);
                j.Result = b;
                Job jj = j;
                try
                {
                    if (ui.IsDisposed || !ui.IsHandleCreated) { lock (queue) { if (j.Generation == generation) pending.Remove(j.Key); } if (b != null) b.Dispose(); continue; }
                    ui.BeginInvoke((Action)(() => {
                        lock (queue) {
                            if (jj.Generation != generation) { if (jj.Result != null) jj.Result.Dispose(); return; }
                            pending.Remove(jj.Key);
                        }
                        if (jj.Result == null) return;
                        if (ui.IsDisposed || Ready == null) jj.Result.Dispose(); else Ready(jj.Key, jj.Result);
                    }));
                }
                catch { lock (queue) { if (j.Generation == generation) pending.Remove(j.Key); } if (b != null) b.Dispose(); }
            }
        }
    }
}
