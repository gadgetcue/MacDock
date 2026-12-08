// Moves the pointer for three-finger drag once per screen refresh. The touchpad reports at its own rate, which does not
// match the display's, so moving straight from each report looks uneven. Travel is queued here and paid out smoothly.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacDock
{
    sealed class PointerGlide
    {

        const double Ease = 0.014; // seconds: about two refreshes, enough to even out the steps without feeling late

        readonly Action<int, int> move;
        readonly object gate = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        double pendingX, pendingY, restX, restY;

        public PointerGlide(Action<int, int> move)
        {
            this.move = move;
            new Thread(Run) { IsBackground = true, Name = "Drag pointer", Priority = ThreadPriority.Highest }.Start();
        }

        public void Add(int dx, int dy)
        {
            lock (gate) { pendingX += dx; pendingY += dy; }
            wake.Set();
        }

        // Pays out everything at once, so a drop lands where the fingers left it.
        public void Flush() { lock (gate) Pay(1); restX = restY = 0; }

        public void Clear() { lock (gate) pendingX = pendingY = restX = restY = 0; }

        void Pay(double part)
        {
            double x = pendingX * part, y = pendingY * part;
            pendingX -= x; pendingY -= y;
            restX += x; restY += y;
            int mx = (int)Math.Round(restX), my = (int)Math.Round(restY);
            if (mx != 0 || my != 0) { restX -= mx; restY -= my; move(mx, my); }
        }

        void Run()
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    wake.WaitOne();
                    double last = clock.Elapsed.TotalSeconds - 0.008;
                    while (true)
                    {
                        if (Native.DwmFlush() != 0) Thread.Sleep(8);
                        double now = clock.Elapsed.TotalSeconds, dt = Math.Min(0.05, now - last);
                        last = now;
                        lock (gate)
                        {
                            bool nearly = Math.Abs(pendingX) < 0.5 && Math.Abs(pendingY) < 0.5;
                            Pay(nearly ? 1 : 1 - Math.Exp(-dt / Ease));
                            if (nearly) break;
                        }
                    }
                }
                catch (Exception ex) { Program.Log(ex); Thread.Sleep(200); }
            }
        }
    }
}
