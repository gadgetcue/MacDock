// Sidebar scrolling on its own thread. When a scroll starts, the whole list (with its selection) is turned into one
// GDI picture; the vsync thread then only steps the physics and copies it to the window, so dock work that keeps the
// UI thread busy can no longer make the sidebar miss refreshes.

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class SetSide
    {
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("user32.dll")] static extern int FillRect(IntPtr dc, ref RECT r, IntPtr brush);
        [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(int color);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

        readonly object motion = new object(); // guards the physics and the picture
        KineticScroll kin;
        VsyncDriver vsync; readonly FrameClock clock = new FrameClock();
        IntPtr film, filmBack, window;
        int filmW, filmH, viewW, viewH, moveMax, pokePending;

        public bool Moving { get { return vsync != null && vsync.Active; } }

        // A raw wheel delta.
        public void Scroll(int delta)
        {
            StartScroll();
            lock (motion) kin.Wheel(delta);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (inCount++ > 0) inGap = Math.Max(inGap, (now - inLast) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            inLast = now;
            inSmall = Math.Min(inSmall, Math.Abs(delta)); inBig = Math.Max(inBig, Math.Abs(delta));
        }

        void GlideTo(int to) { StartScroll(); lock (motion) kin.Glide(to); }

        // Stops any motion and rests at the given offset.
        void Halt(int to)
        {
            lock (motion)
            {
                if (vsync != null) vsync.Sleep();
                off = to;
                if (kin != null) kin.Jump(to);
            }
        }

        void StartScroll()
        {
            if (kin == null) kin = new KineticScroll(() => moveMax, () => viewH);
            if (vsync == null) vsync = new VsyncDriver(this, Frame) { OffThread = true };
            if (vsync.Active) return;
            lock (motion)
            {
                window = Handle;
                viewW = Width; viewH = Height; moveMax = Total() - Height;
                TakeFilm();
                kin.Jump(off); clock.Reset(); vsync.Wake();
            }
        }

        // UI thread: the list as it looks now, full height.
        void TakeFilm()
        {
            int w = Math.Max(1, Width), h = Math.Max(1, Total()), at = off;
            EnsureCache(w, h);
            using (var page = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(page))
                {
                    g.DrawImageUnscaled(cache, 0, 0);
                    off = 0;
                    try { PaintSelection(g); } finally { off = at; }
                }
                FreeFilm();
                film = page.GetHbitmap(SetUi.Side);
                filmBack = CreateSolidBrush(ColorTranslator.ToWin32(SetUi.Side));
                filmW = w; filmH = h;
            }
        }

        void FreeFilm()
        {
            if (film != IntPtr.Zero) Native.DeleteObject(film);
            if (filmBack != IntPtr.Zero) Native.DeleteObject(filmBack);
            film = filmBack = IntPtr.Zero;
        }

        // Copies the picture at the current offset; past an end (the rubber band) the background shows.
        void Blit(IntPtr dc)
        {
            int at = off, top = Math.Max(0, -at), bottom = Math.Min(viewH, filmH - at);
            if (top > 0) { var r = new RECT { R = viewW, B = Math.Min(viewH, top) }; FillRect(dc, ref r, filmBack); }
            if (bottom < viewH) { var r = new RECT { T = Math.Max(0, bottom), R = viewW, B = viewH }; FillRect(dc, ref r, filmBack); }
            IntPtr mem = Native.CreateCompatibleDC(dc), old = Native.SelectObject(mem, film);
            if (bottom > top) BitBlt(dc, 0, top, Math.Min(viewW, filmW), bottom - top, mem, 0, at + top, 0x00CC0020);
            Native.SelectObject(mem, old); Native.DeleteDC(mem);
        }

        // Vsync thread: touches only the physics, the picture and the window's DC.
        void Frame()
        {
            try
            {
                bool moved = false, done = false;
                var v = vsync; if (v == null) return;
                lock (motion)
                {
                    if (vsync == null || !v.Active || film == IntPtr.Zero) return;
                    double raw = clock.Next(), dt = vsync.Frame(raw);
                    if (BenchOn) BGap.Add(raw * 1000.0);
                    if (frames++ > 0) { worst = Math.Max(worst, raw * 1000); if (raw > vsync.Dt * 1.5) late++; } // the first gap is the clock restarting
                    bool more = kin.Step(dt);
                    int n = (int)Math.Round(kin.Value);
                    if (n != off)
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        off = n; moved = true;
                        IntPtr dc = GetDC(window);
                        if (dc != IntPtr.Zero) { Blit(dc); ReleaseDC(window, dc); }
                        if (BenchOn) BPaint.Add(sw.Elapsed.TotalMilliseconds);
                    }
                    if (!more) { done = true; LogScroll(); vsync.Sleep(); }
                }
                // The scrollbar is a UI control: told when the UI thread is free, never waited for.
                if ((moved || done) && System.Threading.Interlocked.Exchange(ref pokePending, 1) == 0)
                    BeginInvoke((Action)(() => { pokePending = 0; if (!IsDisposed) bar.Poke(); }));
            }
            catch (Exception ex) { var d = vsync; if (d != null) d.Sleep(); Program.Log(ex); }
        }

        // One log line per wheel scroll, to tell late frames (ours) from uneven input (the mouse or touchpad).
        long inLast; int inCount, inSmall = int.MaxValue, inBig, frames, late; double inGap, worst;

        void LogScroll()
        {
            if (inCount > 0 && frames > 0)
                Program.Log("SET sidebar scroll: " + frames + " frames, " + late + " late, worst " + worst.ToString("0.0") + " ms (refresh " + (vsync.Dt * 1000).ToString("0.0") + "); " + inCount + " wheel messages, delta " + inSmall + "-" + inBig + ", longest input gap " + inGap.ToString("0") + " ms");
            inCount = frames = late = inBig = 0; inSmall = int.MaxValue; inGap = worst = 0;
        }
    }
}
