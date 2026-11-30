using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace MacDock
{
    // One owner for Explorer/AppBar calls. Never hold the queue lock across native calls:
    // Explorer can synchronously send messages back to our UI while processing them.
    static class ShellWorker
    {
        internal static bool Enabled;
        internal static volatile string Current = "idle";
        static readonly HashSet<IntPtr> registered = new HashSet<IntPtr>();
        static readonly Dictionary<IntPtr, Win32.RECT> positions = new Dictionary<IntPtr, Win32.RECT>();
        static readonly object gate = new object();
        static readonly Dictionary<string, Action> jobs = new Dictionary<string, Action>();
        static readonly LinkedList<string> order = new LinkedList<string>();
        static readonly Thread worker;
        internal static bool IsWorker { get { return Thread.CurrentThread == worker; } }
        static ShellWorker()
        {
            worker = new Thread(Run) { IsBackground = true, Name = "ExplorerWorker" };
            worker.Start();
        }
        internal static void Post(string key, Action job)
        {
            lock (gate)
            {
                if (jobs.ContainsKey(key)) order.Remove(key);
                order.AddLast(key); // latest state belongs after earlier cleanup requests
                jobs[key] = job; // coalesce repeated layout/state requests
                Monitor.Pulse(gate);
            }
        }
        static void Run()
        {
            while (true)
            {
                Action job; string key;
                lock (gate)
                {
                    while (order.Count == 0) Monitor.Wait(gate);
                    key = order.First.Value; order.RemoveFirst(); job = jobs[key]; jobs.Remove(key);
                }
                var sw = Stopwatch.StartNew();
                Current = key;
                try { job(); } catch (Exception ex) { Program.Log(ex); }
                finally { Current = "idle"; if (sw.ElapsedMilliseconds >= 500) Program.Log("ExplorerWorker " + key + " took " + sw.ElapsedMilliseconds + "ms"); }
            }
        }
        internal static void Reserve(IntPtr hwnd, uint edge, int height, Win32.RECT rect, uint callback)
        {
            Post("appbar:" + hwnd, () =>
            {
                var data = new Win32.APPBARDATA { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Win32.APPBARDATA)), hWnd = hwnd, uEdge = edge, uCallbackMessage = callback, rc = rect };
                // REMOVE is safe even when a queued NEW was coalesced away.
                if (height <= 0) { if (registered.Remove(hwnd)) Win32.SHAppBarMessage(1, ref data); positions.Remove(hwnd); return; }
                if (!NativeMethods.IsWindow(hwnd)) return;
                if (registered.Add(hwnd)) Win32.SHAppBarMessage(0, ref data);
                Win32.SHAppBarMessage(2, ref data);
                if (edge == 1) data.rc.Bottom = data.rc.Top + height;
                else data.rc.Top = data.rc.Bottom - height;
                Win32.RECT old;
                if (positions.TryGetValue(hwnd, out old) && old.Left == data.rc.Left && old.Top == data.rc.Top && old.Right == data.rc.Right && old.Bottom == data.rc.Bottom) return;
                Win32.SHAppBarMessage(3, ref data);
                positions[hwnd] = data.rc;
            });
        }
    }
}
