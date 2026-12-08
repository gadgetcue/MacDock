// macOS-style content dissolve for MacDock's app windows: the picture from just before a click or view change fades over
// the new one at the monitor's refresh rate. Unchanged pixels look identical, so only what changed is seen to move.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed class CrossFade
    {
        [StructLayout(LayoutKind.Sequential)] struct Blend { public byte Op, Flags, Alpha, Format; }
        [DllImport("msimg32.dll")] static extern bool AlphaBlend(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, Blend blend);

        const double Ms = 160;
        readonly Control owner;
        readonly Action<PaintEventArgs> paint; // the window's own painting, used to take the "before" picture
        IntPtr bitmap;
        Size size;
        readonly Stopwatch clock = new Stopwatch(); // starts at the first frame that shows the new content
        VsyncDriver driver;
        bool capturing;

        public CrossFade(Control owner, Action<PaintEventArgs> paint)
        {
            this.owner = owner; this.paint = paint;
            owner.Disposed += (s, e) => { if (driver != null) driver.Dispose(); Free(); };
        }

        // Call before changing what the window shows.
        public void Take()
        {
            if (capturing || Motion.Reduced || !owner.Visible) return;
            if (bitmap != IntPtr.Zero && !clock.IsRunning) return; // already holding the picture from before this change
            Size now = owner.ClientSize;
            if (now.Width < 1 || now.Height < 1) return;
            Drop();
            try
            {
                capturing = true;
                using (var bmp = new Bitmap(now.Width, now.Height, PixelFormat.Format32bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    using (var e = new PaintEventArgs(g, new Rectangle(Point.Empty, now))) paint(e);
                    bitmap = bmp.GetHbitmap();
                    size = now;
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            finally { capturing = false; }
        }

        // The last thing the window draws.
        public void Paint(Graphics g)
        {
            if (capturing || bitmap == IntPtr.Zero) return;
            if (!clock.IsRunning) clock.Start();
            double t = clock.Elapsed.TotalMilliseconds / Ms;
            if (t >= 1) { Drop(); return; } // a window easing to a new size keeps the old picture at its own size
            IntPtr dc = g.GetHdc(), mem = Native.CreateCompatibleDC(dc), old = Native.SelectObject(mem, bitmap);
            AlphaBlend(dc, 0, 0, size.Width, size.Height, mem, 0, 0, size.Width, size.Height, new Blend { Alpha = (byte)(255 * (1 - Tokens.EaseOut(t))) });
            Native.SelectObject(mem, old); Native.DeleteDC(mem); g.ReleaseHdc(dc);
            if (driver == null) driver = new VsyncDriver(owner, () =>
            {
                if (owner.IsDisposed) return;
                if (bitmap == IntPtr.Zero) driver.Sleep(); else owner.Invalidate();
            });
            driver.Wake();
        }

        // Scrolling moves the content at once: no ghost of where it was.
        public void Drop()
        {
            clock.Reset();
            if (bitmap == IntPtr.Zero) return;
            Free();
            owner.Invalidate();
        }

        void Free() { if (bitmap != IntPtr.Zero) { Native.DeleteObject(bitmap); bitmap = IntPtr.Zero; } }
    }

    partial class MacWindow
    {
        CrossFade cross;
        protected void Cross()
        {
            if (fade < 1 || WindowState == FormWindowState.Minimized) return;
            (cross ?? (cross = new CrossFade(this, e => { OnPaintBackground(e); OnPaint(e); }))).Take();
        }
        protected void PaintCross(Graphics g) { if (cross != null) cross.Paint(g); }
        protected override void OnMouseWheel(MouseEventArgs e) { if (cross != null) cross.Drop(); base.OnMouseWheel(e); }
    }
}
