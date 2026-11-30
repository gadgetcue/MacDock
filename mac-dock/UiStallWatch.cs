using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    static class UiStallWatch
    {
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        internal static void Start(Form ui, Action<string> log, Func<string> state)
        {
            int uiId = (int)GetCurrentThreadId();
            long lastPong = Stopwatch.GetTimestamp(); int pendingPing = 0;
            var t = new System.Threading.Thread(() =>
            {
                bool logged = false; long lastLoop = Stopwatch.GetTimestamp();
                while (true)
                {
                    System.Threading.Thread.Sleep(500);
                    try
                    {
                        if (ui.IsDisposed) return;
                        long now = Stopwatch.GetTimestamp();
                        if ((now - lastLoop) / (double)Stopwatch.Frequency > 5) { System.Threading.Interlocked.Exchange(ref lastPong, now); logged = false; }
                        lastLoop = now;
                        double delay = (now - System.Threading.Interlocked.Read(ref lastPong)) * 1000.0 / Stopwatch.Frequency;
                        if (delay >= 1500 && !logged)
                        {
                            logged = true;
                            log("UI STALL begin delay=" + (int)delay + "ms UI native thread=" + uiId + " " + state() + "; capture a process dump for the blocked UI stack (watchdog stack is not UI stack)");
                        }
                        else if (delay < 1500 && logged) { logged = false; log("UI STALL recovered; " + state()); }
                        if (ui.IsHandleCreated && System.Threading.Interlocked.Exchange(ref pendingPing, 1) == 0)
                        {
                            try { ui.BeginInvoke((Action)(() => { System.Threading.Interlocked.Exchange(ref lastPong, Stopwatch.GetTimestamp()); System.Threading.Interlocked.Exchange(ref pendingPing, 0); })); }
                            catch { System.Threading.Interlocked.Exchange(ref pendingPing, 0); }
                        }
                    }
                    catch (Exception ex) { log(ex.ToString()); }
                }
            }) { IsBackground = true, Name = "StallWatch" };
            t.Start();
        }

    }
}
