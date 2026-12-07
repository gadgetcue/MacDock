// Settings motion (page scroll and page transitions): the page snapshot is taken once and frames only
// move or blend it.

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // Shows a page snapshot (scrolled by Off) and, during a cross-fade, a second image on top. Borrows the bitmaps.
    // Drawn into WinForms' back buffer, never a graphics-card surface of its own: a new or re-created surface showed
    // an empty page until its first frame arrived.
    sealed class SetGpuView : Control
    {
        public Bitmap Under, Over;
        public int Off;
        public float Alpha, OverX, OverY; // OverX / OverY: how far "Over" still is from its place
        public float UnderAlpha = 1, UnderX; // during a transition the old page fades out and moves away

        public SetGpuView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.OptimizedDoubleBuffer, true);
        }

        // A scroll frame goes straight to the window: WM_PAINT's second buffer cost more than the copy itself and
        // made long pages miss refreshes. One opaque blit, so nothing can flicker.
        public void Scrolled()
        {
            if (Under == null || Over != null || !IsHandleCreated || !Visible) { Invalidate(); Update(); return; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using (var g = CreateGraphics()) Blit(g);
            SettingsForm.SnapPaintCost(sw.Elapsed.TotalMilliseconds);
        }

        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        static readonly object gdi = new object(); // the GDI copies are also read by the scroll thread

        // A scroll frame from the vsync thread: only the GDI copy and the window's DC are touched. False without a copy.
        public bool Present(IntPtr window, int width, int height, int off)
        {
            lock (gdi)
            {
                if (under.Handle == IntPtr.Zero) return false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Off = off;
                IntPtr dc = GetDC(window);
                if (dc == IntPtr.Zero) return false;
                int top = Math.Max(0, -off), bottom = Math.Min(height, under.H - off), w = Math.Min(width, under.W);
                IntPtr brush = CreateSolidBrush(under.Back);
                if (top > 0) { var r = new RECT { R = width, B = Math.Min(height, top) }; FillRect(dc, ref r, brush); }
                if (bottom < height) { var r = new RECT { T = Math.Max(0, bottom), R = width, B = height }; FillRect(dc, ref r, brush); }
                if (w < width) { var r = new RECT { L = w, R = width, B = height }; FillRect(dc, ref r, brush); }
                IntPtr mem = Native.CreateCompatibleDC(dc), old = Native.SelectObject(mem, under.Handle);
                if (bottom > top) BitBlt(dc, 0, top, w, bottom - top, mem, 0, off + top, 0x00CC0020);
                Native.SelectObject(mem, old); Native.DeleteDC(mem); Native.DeleteObject(brush); ReleaseDC(window, dc);
                SettingsForm.SnapPaintCost(sw.Elapsed.TotalMilliseconds);
                return true;
            }
        }

        public void Ready() { Load(under, Under); }

        // Turns the page picture into its GDI copy ahead of the first scroll frame.
        public void Warm(Bitmap page) { Under = page; Load(under, page); }

        public void Clear() { Under = Over = null; Free(under); Free(over); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var g = e.Graphics;
            if (Under == null) g.Clear(SetUi.Content);
            else Blit(g);
            SettingsForm.SnapPaintCost(sw.Elapsed.TotalMilliseconds);
        }

        // Plain GDI copies keep up with high refresh rates, which GDI+ draws of a whole page do not. Each picture is
        // turned into a GDI bitmap once, then every frame only copies (scroll) or blends (cross-fade) it.
        [DllImport("msimg32.dll")] static extern bool AlphaBlend(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int blend);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(int color);
        [DllImport("user32.dll")] static extern int FillRect(IntPtr dc, ref RECT r, IntPtr brush);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        sealed class Bits { public Bitmap Of; public IntPtr Handle; public int W, H, Back; }
        readonly Bits under = new Bits(), over = new Bits();

        static void Load(Bits b, Bitmap picture)
        {
            lock (gdi)
            {
                if (b.Of == picture) return;
                Free(b);
                if (picture != null) { b.Handle = picture.GetHbitmap(SetUi.Content); b.Of = picture; b.W = picture.Width; b.H = picture.Height; b.Back = ColorTranslator.ToWin32(SetUi.Content); }
            }
        }

        static void Free(Bits b) { lock (gdi) { if (b.Handle != IntPtr.Zero) Native.DeleteObject(b.Handle); b.Handle = IntPtr.Zero; b.Of = null; } }

        void Blit(Graphics g)
        {
            Load(under, Under); Load(over, Over);
            // Parts of the view the page doesn't reach.
            int bottom = Under.Height - Off, top = Math.Max(0, -Off); // top: rubber band above the page
            if (top > 0 || bottom < Height || Under.Width < Width)
                using (var back = new SolidBrush(SetUi.Content))
                {
                    if (top > 0) g.FillRectangle(back, 0, 0, Width, Math.Min(Height, top));
                    if (bottom < Height) g.FillRectangle(back, 0, Math.Max(0, bottom), Width, Height - Math.Max(0, bottom));
                    if (Under.Width < Width) g.FillRectangle(back, Under.Width, 0, Width - Under.Width, Math.Max(0, bottom));
                }
            IntPtr dc = g.GetHdc(), mem = Native.CreateCompatibleDC(dc), old = Native.SelectObject(mem, under.Handle);
            if (Over == null) BitBlt(dc, 0, top, Math.Min(Width, Under.Width), Math.Max(0, Math.Min(Height, bottom) - top), mem, 0, Off + top, 0x00CC0020);
            else
            {
                // The old page may be part transparent and shifted: start from the plain background.
                IntPtr brush = CreateSolidBrush(ColorTranslator.ToWin32(SetUi.Content));
                var all = new RECT { R = Width, B = Height };
                FillRect(dc, ref all, brush); Native.DeleteObject(brush);
                int a = (int)Math.Round(255 * Math.Max(0f, Math.Min(1f, UnderAlpha)));
                if (a > 0) AlphaBlend(dc, (int)Math.Round(UnderX), 0, Under.Width, Under.Height, mem, 0, 0, Under.Width, Under.Height, a << 16);
            }
            if (Over != null)
            {
                Native.SelectObject(mem, over.Handle);
                int alpha = (int)Math.Round(255 * Math.Max(0f, Math.Min(1f, Alpha)));
                if (alpha > 0) AlphaBlend(dc, (int)Math.Round(OverX), (int)Math.Round(OverY), Over.Width, Over.Height, mem, 0, 0, Over.Width, Over.Height, alpha << 16);
            }
            Native.SelectObject(mem, old); Native.DeleteDC(mem); g.ReleaseHdc(dc);
        }

        protected override void Dispose(bool disposing) { Free(under); Free(over); base.Dispose(disposing); }
    }

    // The old page, laid over the window while the new one is already live beneath it, fading away. It is a layered
    // window of its own: Windows blends it, so no frame of the new page ever has to be drawn into a picture.
    sealed class SetCover : Form
    {
        readonly Bitmap picture;
        Surface surface;
        int shownX = int.MinValue;

        public SetCover(Bitmap picture, Rectangle screen)
        {
            this.picture = picture;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = screen;
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x20; return cp; } // layered, tool window, no activate, click-through
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); surface = new Surface(Width, Height); Show(0, 255); }

        // dx: how far the old page has moved sideways; alpha: how much of it is still seen.
        public void Show(int dx, byte alpha)
        {
            if (surface == null || !IsHandleCreated) return;
            if (dx != shownX) { shownX = dx; using (Graphics g = surface.Begin()) g.DrawImageUnscaled(picture, dx, 0); }
            surface.Present(Handle, Left, Top, alpha);
        }

        protected override void Dispose(bool disposing) { if (disposing && surface != null) { surface.Dispose(); surface = null; } base.Dispose(disposing); }
    }

    sealed partial class SettingsForm
    {
        // ----- cached page snapshot (GPU path) -----
        // The picture of the whole page is taken while the window is idle and kept until something on the page repaints,
        // so the first scroll notch and the next page fade don't have to redraw every control first.

        Bitmap pageBmp; Panel pageOf; bool pageStale = true;
        System.Windows.Forms.Timer presnapTimer;
        int changedAt;
        readonly System.Collections.Generic.HashSet<Control> watched = new System.Collections.Generic.HashSet<Control>();

        // Parts of the page that repainted since the snapshot: only those are drawn into it again.
        readonly System.Collections.Generic.HashSet<Control> dirty = new System.Collections.Generic.HashSet<Control>();

        void Watch(Control c)
        {
            if (!watched.Add(c)) return;
            c.Invalidated += (s, e) => PartChanged(c);
            c.SizeChanged += (s, e) => PageChanged();
            c.ControlAdded += (s, e) => { Watch(e.Control); PageChanged(); };
            c.ControlRemoved += (s, e) => PageChanged();
            c.Disposed += (s, e) => watched.Remove(c);
            foreach (Control k in c.Controls) Watch(k);
        }

        void PartChanged(Control c)
        {
            if (c == body) { PageChanged(); return; }
            while (c.Parent != null && c.Parent != body) c = c.Parent;
            if (c.Parent == null) return; // not on the current page
            dirty.Add(c);
            Presnap();
        }

        void PageChanged() { pageStale = true; Presnap(); }

        void Presnap()
        {
            if (IsDisposed) return;
            if (presnapTimer == null)
            {
                presnapTimer = new System.Windows.Forms.Timer { Interval = 250 };
                presnapTimer.Tick += (s, e) =>
                {
                    if (unchecked(Environment.TickCount - changedAt) < 200) return; // still changing
                    if (side != null && side.Moving) return; // drawing the page takes 150-250 ms: after the sidebar rests
                    presnapTimer.Stop();
                    if (IsDisposed || !Visible || snap != null || fadeCover != null || (vsync != null && vsync.Active)) return;
                    Bitmap ready = PageSnapshot();
                    if (ready != null && snapView != null && !snapView.Visible) snapView.Warm(ready);
                };
                Disposed += (s, e) => { presnapTimer.Dispose(); DropPageBitmap(); };
            }
            changedAt = Environment.TickCount;
            if (!presnapTimer.Enabled) presnapTimer.Start();
        }

        // Draws the changed parts into the snapshot, with whatever overlaps them, back to front.
        void RedrawDirty()
        {
            if (dirty.Count == 0) return;
            try
            {
                foreach (Control d in dirty)
                {
                    if (d.IsDisposed || d.Parent != body) continue;
                    Rectangle area = d.Bounds;
                    using (var g = Graphics.FromImage(pageBmp))
                    using (var back = new SolidBrush(SetUi.Content)) g.FillRectangle(back, area);
                    for (int i = body.Controls.Count - 1; i >= 0; i--)
                    {
                        Control c = body.Controls[i];
                        if (c.Width > 0 && c.Height > 0 && c.Bounds.IntersectsWith(area)) c.DrawToBitmap(pageBmp, c.Bounds);
                    }
                }
                if (snapView != null) snapView.Clear(); // its GDI copy is out of date
            }
            catch (Exception ex) { Program.Log(ex); pageStale = true; }
            dirty.Clear();
        }

        bool PageSnapshotCurrent { get { return pageBmp != null && !pageStale && pageOf == body && pageBmp.Width == body.Width && pageBmp.Height == body.Height; } }

        void DropPageBitmap()
        {
            if (snapView != null) snapView.Clear();
            if (pageBmp != null) { pageBmp.Dispose(); pageBmp = null; }
            pageOf = null; pageStale = true;
        }

        // The whole page as a bitmap, or null when it fits the window (nothing to scroll) or is too tall for a texture.
        Bitmap PageSnapshot()
        {
            if (PageSnapshotCurrent) { RedrawDirty(); if (!pageStale) return pageBmp; }
            DropPageBitmap();
            dirty.Clear();
            int w = body.Width, h = body.Height;
            if (NoSnap || w < 1 || h <= viewport.Height || h > 14000) return null;
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var took = System.Diagnostics.Stopwatch.StartNew();
            try { body.DrawToBitmap(bmp, new Rectangle(0, 0, w, h)); if (took.ElapsedMilliseconds > 150) Program.Log("SET page snapshot " + took.ElapsedMilliseconds + " ms"); }
            catch { bmp.Dispose(); return null; }
            pageBmp = bmp; pageOf = body; pageStale = false;
            return bmp;
        }

        // A freshly built page as it will appear: only the controls inside the window are drawn. Drawing the whole
        // viewport also painted every control further down the page (160 on Dynamic Island).
        Bitmap VisibleImage()
        {
            var img = new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
            try
            {
                using (var g = Graphics.FromImage(img)) g.Clear(SetUi.Content);
                var view = new Rectangle(0, 0, img.Width, img.Height);
                for (int i = body.Controls.Count - 1; i >= 0; i--)
                {
                    Control c = body.Controls[i];
                    var r = new Rectangle(c.Left + body.Left, c.Top + body.Top, c.Width, c.Height);
                    if (r.Width > 0 && r.Height > 0 && r.IntersectsWith(view)) c.DrawToBitmap(img, r);
                }
                return img;
            }
            catch (Exception ex) { Program.Log(ex); img.Dispose(); return null; }
        }

        // The replaced page is destroyed after the cross-fade, so tearing down its controls doesn't delay the new one.
        void Retire(Panel old)
        {
            old.Visible = false;
            var t = new System.Windows.Forms.Timer { Interval = 200 };
            t.Tick += (s, e) => { t.Dispose(); if (!old.IsDisposed) { viewport.Controls.Remove(old); old.Dispose(); } };
            t.Start();
        }

        // What the viewport shows right now, cut from the cached page picture when it is current.
        Bitmap ViewportImage()
        {
            var img = new Bitmap(viewport.Width, viewport.Height, PixelFormat.Format32bppPArgb);
            try
            {
                if (PageSnapshotCurrent && dirty.Count == 0)
                    using (var g = Graphics.FromImage(img)) { g.Clear(SetUi.Content); g.DrawImageUnscaled(pageBmp, 0, -scroll); }
                else viewport.DrawToBitmap(img, new Rectangle(0, 0, img.Width, img.Height));
                return img;
            }
            catch { img.Dispose(); return null; }
        }
    }
}
