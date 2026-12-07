// The floating thumbnail after a capture or recording, and after clicking a recent screenshot, like macOS: a small
// rounded picture with a soft shadow on a glass rim that slides in from the right edge and leaves after 5 seconds.
// Click opens it, drag right (or two-finger swipe) dismisses, drag any other way drags the file out, pointing at it
// shows the actions (CaptureActions.cs) as glass pills. Never takes focus.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class CaptureCard : Form
    {
        static CaptureCard current;
        Bitmap source, unsaved;         // source: a small copy of the picture; unsaved: the pixels of a clipboard-only shot
        Bitmap art, frosted;            // art: shadow, rim and picture, drawn once; frosted: the picture blurred, for the pills
        Shot shot;
        string path, length;            // length: a recording's duration
        bool fallback, dragging, pressed, swiping, leaving;
        readonly bool corner;
        readonly float sc;
        readonly int pad, rim, thumbW, thumbH;
        readonly Rectangle home;        // the window; the card slides inside it and is cut off at the screen edge
        Surface surface;
        VsyncDriver vsync;
        Spring slide, hover;
        double swipe, life;
        bool inside;
        int over = -1, wheel;
        Point down;
        readonly Stopwatch sw = Stopwatch.StartNew();
        double lastStep, lastTick;
        readonly System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 100 };

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80000 | 0x80 | 0x8; return cp; } } // no-activate, layered, tool, topmost
        protected override bool ShowWithoutActivation { get { return true; } }

        public static bool CloseCurrent() { if (current == null) return false; current.Close(); return true; }

        // No close fade: the next capture must not catch this popup half gone.
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int off = 1; Native.DwmSetWindowAttribute(Handle, 3, ref off, 4); }

        // Right after a screenshot: takes over shot.Image.
        public static void Show(Shot shot)
        {
            CloseCurrent();
            Size px = shot.Image.Size;
            var card = new CaptureCard(Screen.FromRectangle(shot.Area), true, px);
            card.shot = shot;
            card.path = shot.Path;
            card.source = card.Shrink(shot.Image);
            if (shot.Path == null) card.unsaved = shot.Image; else shot.Image.Dispose();
            card.Open();
        }

        // Beside the island's pop-up: takes over "pixels" and leaves shot.Image to the island.
        public static void Show(Shot shot, Bitmap pixels)
        {
            Show(new Shot { Image = pixels, Path = shot.Path, Kind = shot.Kind, Area = shot.Area });
            current.shot = shot; // its Path changes if the folder refuses the write
        }

        // For a file already on disk (a recording, or a click on a recent screenshot).
        public static void Show(string file, bool shareFallback = false, bool corner = false)
        {
            CloseCurrent();
            var card = new CaptureCard(corner ? Screen.PrimaryScreen : Screen.FromPoint(Cursor.Position), corner, Size.Empty);
            card.path = file;
            card.fallback = shareFallback;
            card.Open();
            var load = new Thread(() =>
            {
                Bitmap b = null;
                string time = null;
                try
                {
                    ScreenCapture.WaitSaved(file);
                    if (!CaptureActions.IsImage(file)) { time = Duration(file); b = ShellIcons.LoadThumb(file, 512); }
                    else using (var stream = new MemoryStream(File.ReadAllBytes(file))) using (var src = Image.FromStream(stream)) b = card.Shrink(src);
                }
                catch (Exception e) { Program.Log("Capture thumbnail: " + e.Message); }
                try
                {
                    card.BeginInvoke((Action)(() =>
                    {
                        if (card.IsDisposed) { if (b != null) b.Dispose(); return; }
                        card.length = time;
                        card.source = b;
                        card.Render(); card.Draw();
                    }));
                }
                catch { if (b != null) b.Dispose(); }
            });
            load.SetApartmentState(ApartmentState.STA); // shell thumbnails
            load.IsBackground = true;
            load.Start();
        }

        CaptureCard(Screen screen, bool atCorner, Size picture)
        {
            sc = Dpi.Of(screen);
            corner = atCorner;
            life = corner ? 5 : 6;
            pad = (int)(18 * sc); rim = Math.Max(3, (int)(4 * sc));
            // The picture's own shape, within limits that leave room for the pills.
            int maxW = (int)(272 * sc), maxH = (int)(180 * sc), minW = (int)(240 * sc), minH = (int)(132 * sc);
            thumbW = minW; thumbH = (int)(150 * sc);
            if (!picture.IsEmpty)
            {
                float k = Math.Min(maxW / (float)picture.Width, maxH / (float)picture.Height);
                thumbW = Math.Max(minW, Math.Min(maxW, (int)(picture.Width * k)));
                thumbH = Math.Max(minH, Math.Min(maxH, (int)(picture.Height * k)));
            }
            FormBorderStyle = FormBorderStyle.None; AutoScaleMode = AutoScaleMode.None; ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual; TopMost = true;
            Text = "MacDock capture";
            int w = thumbW + 2 * (rim + pad), h = thumbH + 2 * (rim + pad);
            Rectangle wa = screen.WorkingArea;
            int m = (int)(16 * sc);
            if (corner) home = new Rectangle(wa.Right - w, wa.Bottom - h - Math.Max(0, m - pad), w, h);
            else
            {
                Point c = Cursor.Position;
                home = new Rectangle(Math.Max(wa.Left, Math.Min(wa.Right - w, c.X - w / 2)), Math.Max(wa.Top, Math.Min(wa.Bottom - h, c.Y + m - pad)), w, h);
            }
            Bounds = home;
        }

        void Open()
        {
            current = this;
            surface = new Surface(home.Width, home.Height);
            slide = new Spring(Motion.Reduced ? 0 : 1);
            vsync = new VsyncDriver(this, Step);
            Render();
            var h = Handle;
            Draw();
            Show();
            Draw();
            lastStep = lastTick = sw.Elapsed.TotalSeconds;
            vsync.Wake();
            t.Tick += (o, e) => Tick();
            t.Start();
        }

        // ---------- time and motion ----------

        void Tick()
        {
            double now = sw.Elapsed.TotalSeconds, dt = now - lastTick;
            lastTick = now;
            bool pointed = inside && ClientRectangle.Contains(PointToClient(Cursor.Position));
            if (inside != pointed) { inside = pointed; over = -1; vsync.Wake(); }
            bool armed = CaptureActions.Armed(path);
            if (!pointed && !dragging && !swiping && !armed) life -= Math.Min(dt, 2);
            if (life <= 0 && !leaving) Leave();
            else if (over >= 0) Draw(); // an expired Confirm turns back into Delete
        }

        void Leave()
        {
            if (Motion.Reduced) { Close(); return; }
            leaving = true;
            vsync.Wake();
        }

        // How far right of its place the card is, in pixels.
        double Offset { get { return slide.Value * (home.Width - pad) + swipe; } }

        void Step()
        {
            if (IsDisposed) return;
            double now = sw.Elapsed.TotalSeconds, dt = Math.Min(0.05, vsync.Frame(now - lastStep));
            lastStep = now;
            double to = leaving ? 1 : 0, shown = inside || fallback ? 1 : 0;
            slide.Step(to, leaving ? 18 : 24, leaving ? 1 : 0.86, dt);
            hover.Step(shown, 30, 1, dt);
            if (!swiping && !leaving && swipe != 0) { swipe *= Math.Exp(-18 * dt); if (Math.Abs(swipe) < 0.5) swipe = 0; }
            if (leaving && Offset >= (home.Width - pad) * 0.97) { Close(); return; } // the spring only creeps up to the end
            bool rest = !leaving && slide.IsSettled(to) && hover.IsSettled(shown, 0.01) && (swipe == 0 || swiping);
            if (rest) { slide.Snap(to); hover.Snap(shown); }
            Draw();
            if (rest) vsync.Sleep();
        }

        // ---------- drawing ----------

        Rectangle Plate { get { return new Rectangle(pad, pad, thumbW + 2 * rim, thumbH + 2 * rim); } }
        Rectangle Thumb { get { return new Rectangle(pad + rim, pad + rim, thumbW, thumbH); } }

        // A copy about the size it is shown at (any thread).
        Bitmap Shrink(Image src)
        {
            float k = Math.Min(1f, Math.Max(thumbW / (float)src.Width, thumbH / (float)src.Height));
            var b = new Bitmap(Math.Max(1, (int)(src.Width * k)), Math.Max(1, (int)(src.Height * k)), PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear; // prefiltered, much faster than bicubic on a full screen
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(Point.Empty, b.Size), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
            }
            return b;
        }

        // The parts that don't move: shadow, glass rim and picture; and the blurred picture behind the pills.
        void Render()
        {
            if (art != null) art.Dispose();
            if (frosted != null) frosted.Dispose();
            art = new Bitmap(home.Width, home.Height, PixelFormat.Format32bppPArgb);
            frosted = new Bitmap(thumbW, thumbH, PixelFormat.Format32bppPArgb);
            float radius = 13 * sc;
            using (var small = new Bitmap(Math.Max(1, thumbW / 12), Math.Max(1, thumbH / 12), PixelFormat.Format32bppPArgb))
            using (var full = new Bitmap(thumbW, thumbH, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(full))
                {
                    g.Clear(Color.FromArgb(22, 22, 25));
                    if (source != null)
                    {
                        // fills the box when the shapes are close, otherwise shows all of it
                        float fit = Math.Min(thumbW / (float)source.Width, thumbH / (float)source.Height);
                        float fill = Math.Max(thumbW / (float)source.Width, thumbH / (float)source.Height);
                        float k = fill / fit < 1.12f ? fill : fit;
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(source, new RectangleF((thumbW - source.Width * k) / 2, (thumbH - source.Height * k) / 2, source.Width * k, source.Height * k));
                    }
                }
                using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(full, 0, 0, small.Width, small.Height); }
                using (Graphics g = Graphics.FromImage(frosted))
                using (var wrap = new ImageAttributes())
                {
                    wrap.SetWrapMode(WrapMode.TileFlipXY);
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(small, new Rectangle(0, 0, thumbW, thumbH), 0, 0, small.Width, small.Height, GraphicsUnit.Pixel, wrap);
                }
                using (Graphics g = Graphics.FromImage(art))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    RectangleF p = Plate;
                    // soft shadow, outside the plate only so the live blur stays clear
                    using (var cut = Layered.RoundedRect(p, radius))
                    {
                        g.SetClip(cut, CombineMode.Exclude);
                        int steps = pad - 2;
                        for (int i = steps; i > 0; i--)
                        {
                            var r = RectangleF.Inflate(p, i, i); r.Offset(0, 4 * sc);
                            using (var s = Layered.RoundedRect(r, radius + i))
                            using (var b = new SolidBrush(Color.FromArgb((int)(1 + 9 * (1 - i / (float)steps)), 0, 0, 0))) g.FillPath(b, s);
                        }
                        g.ResetClip();
                        using (var b = new SolidBrush(Color.FromArgb(LiveBlur.On ? 90 : 225, 235, 235, 240))) g.FillPath(b, cut);
                    }
                    using (var tb = new TextureBrush(full, WrapMode.Clamp))
                    using (var shape = Layered.RoundedRect(Thumb, radius - rim))
                    {
                        tb.TranslateTransform(Thumb.X, Thumb.Y);
                        g.FillPath(tb, shape);
                    }
                    if (GlassRim.On) GlassRim.Draw(g, new RectangleF(p.X + 0.5f, p.Y + 0.5f, p.Width - 1, p.Height - 1), radius, sc, false);
                }
            }
        }

        void Draw()
        {
            if (!IsHandleCreated || IsDisposed || art == null) return;
            int dx = (int)Math.Round(Offset);
            RectangleF p = Plate; p.Offset(dx, 0);
            LiveBlur.Set(this, new GlassShape(p, 13 * sc));
            using (Graphics g = surface.Begin())
            {
                g.DrawImageUnscaled(art, dx, 0);
                g.TranslateTransform(dx, 0);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                Typography.Prepare(g);
                float a = (float)Math.Max(0, Math.Min(1, hover.Value));
                if (a < 0.99f && IsVideo(path)) Badge(g, length ?? "Video", 1 - a);
                if (a > 0.01f) Overlay(g, a);
            }
            surface.Present(Handle, home.X, home.Y, corner || Motion.Reduced ? (byte)255 : (byte)(255 * Math.Max(0, Math.Min(1, 1 - slide.Value))));
        }

        static bool IsVideo(string file) { return file != null && !CaptureActions.IsImage(file); }
        static Color Fade(Color c, float a) { return Color.FromArgb((int)(c.A * a), c); }

        void Overlay(Graphics g, float a)
        {
            using (var shape = Layered.RoundedRect(Thumb, 9 * sc))
            using (var b = new SolidBrush(Color.FromArgb((int)(60 * a), 0, 0, 0))) g.FillPath(b, shape);
            Glass(g, CloseBox, Color.FromArgb(120, 20, 20, 24), a);
            Rectangle x = CloseBox;
            using (var pen = new Pen(Fade(over == -2 ? Color.FromArgb(255, 105, 97) : Color.White, a), 1.6f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                float k = x.Width * 0.33f;
                g.DrawLine(pen, x.Left + k, x.Top + k, x.Right - k, x.Bottom - k);
                g.DrawLine(pen, x.Right - k, x.Top + k, x.Left + k, x.Bottom - k);
            }
            CaptureAction[] row = Row;
            for (int i = 0; i < row.Length; i++)
            {
                Rectangle r = Button(i, row.Length);
                bool hot = over == i, armed = row[i] == CaptureAction.Delete && CaptureActions.Armed(path);
                Glass(g, r, armed ? Color.FromArgb(235, 255, 59, 48) : hot ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(120, 20, 20, 24), a);
                CaptureActions.Glyph(g, row[i], r.Left + r.Width / 2f, r.Top + r.Height / 2f, 0.82f * sc, Fade(CaptureActions.Ink(row[i], path), a));
            }
            if (over >= 0 && over < row.Length)
            {
                Rectangle r = Button(over, row.Length);
                Chip(g, CaptureActions.Label(row[over], path), r.Left + r.Width / 2f, r.Top - 24 * sc, a);
            }
        }

        // A frosted round pill: the blurred picture, a tint and a light edge.
        void Glass(Graphics g, RectangleF r, Color tint, float a)
        {
            using (var shape = Layered.RoundedRect(r, r.Height / 2))
            {
                if (a > 0.5f)
                    using (var tb = new TextureBrush(frosted, WrapMode.Clamp)) { tb.TranslateTransform(Thumb.X, Thumb.Y); g.FillPath(tb, shape); }
                using (var b = new SolidBrush(Fade(tint, a))) g.FillPath(b, shape);
                using (var pen = new Pen(Color.FromArgb((int)(70 * a), 255, 255, 255), Math.Max(1f, sc * 0.8f))) g.DrawPath(pen, shape);
            }
        }

        void Chip(Graphics g, string text, float centre, float top, float a)
        {
            text = Typography.Safe(text);
            using (var f = Typography.Pixel(11.5f * sc, FontStyle.Regular, text))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                float w = g.MeasureString(text, f, 1000, sf).Width + 16 * sc, h = 19 * sc;
                float x = Math.Max(Thumb.Left + 4 * sc, Math.Min(Thumb.Right - w - 4 * sc, centre - w / 2));
                var r = new RectangleF(x, top, w, h);
                Glass(g, r, Color.FromArgb(175, 20, 20, 24), a);
                using (var b = new SolidBrush(Fade(Color.White, a))) g.DrawStringAA(text, f, b, r, sf);
            }
        }

        void Badge(Graphics g, string text, float a)
        {
            Chip(g, text, Thumb.Right, Thumb.Bottom - 25 * sc, a);
        }

        // ---------- actions ----------

        CaptureAction[] Row
        {
            get
            {
                if (fallback) return CaptureActions.Fallbacks(path);
                if (path != null && path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return CaptureActions.SavedVideo;
                return shot != null && unsaved != null ? CaptureActions.Unsaved : CaptureActions.Saved;
            }
        }

        Rectangle Button(int i, int count)
        {
            int d = (int)(31 * sc), gap = (int)(6 * sc), left = Thumb.Left + (thumbW - count * d - (count - 1) * gap) / 2;
            return new Rectangle(left + i * (d + gap), Thumb.Bottom - d - (int)(10 * sc), d, d);
        }

        Rectangle CloseBox { get { int d = (int)(22 * sc), m = (int)(7 * sc); return new Rectangle(Thumb.Left + m, Thumb.Top + m, d, d); } }

        // The file behind the card; a clipboard-only shot is written to the scratch folder when first needed.
        string FileNow()
        {
            if (path == null && unsaved != null)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDock", "scratch", "shots");
                path = ScreenCapture.NewFile(dir);
                unsaved.Save(path, ImageFormat.Png);
            }
            if (shot != null && unsaved == null) { ScreenCapture.WaitSaved(shot.Path); path = shot.Path; } // changes if the folder refused the write
            return path;
        }

        // -2: close, 0..: a pill, -3: the picture, -1: elsewhere.
        int HitAt(Point p)
        {
            p.X -= (int)Math.Round(Offset);
            if (CloseBox.Contains(p)) return -2;
            int n = Row.Length;
            for (int i = 0; i < n; i++) if (Button(i, n).Contains(p)) return i;
            return Plate.Contains(p) ? -3 : -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { Leave(); return; }
            down = e.Location; dragging = swiping = false; pressed = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (swiping) { swipe = Math.Max(0, e.X - down.X); Draw(); return; }
            int hit = HitAt(e.Location);
            if (!inside) { inside = true; if (leaving && life > 0) leaving = false; vsync.Wake(); }
            if (hit != over) { over = hit; Cursor = hit == -1 || hit == -3 ? Cursors.Default : Cursors.Hand; Draw(); }
            if (e.Button != MouseButtons.Left || !pressed || dragging || HitAt(down) != -3) return;
            int dx = e.X - down.X, dy = e.Y - down.Y;
            Size d = SystemInformation.DragSize;
            if (Math.Abs(dx) < d.Width && Math.Abs(dy) < d.Height) return;
            if (dx > 0 && dx > Math.Abs(dy) * 1.5) { swiping = true; return; }
            try
            {
                string f = FileNow();
                if (f == null || !File.Exists(f)) return;
                dragging = true;
                DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { f }), DragDropEffects.Copy | DragDropEffects.Link);
                Close();
            }
            catch (Exception ex) { Program.Log("Capture drag: " + ex.Message); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (swiping) return;
            inside = false; over = -1;
            if (vsync != null && !IsDisposed) vsync.Wake();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !pressed || dragging) return;
            pressed = false;
            if (swiping)
            {
                swiping = false;
                if (swipe > 55 * sc) { life = 0; Leave(); } else vsync.Wake();
                return;
            }
            int hit = HitAt(e.Location);
            if (hit != HitAt(down)) return;
            if (hit == -2) { life = 0; Leave(); return; }
            CaptureAction[] row = Row;
            if (hit != -3 && hit < 0) return;
            CaptureAction a = hit == -3 ? CaptureAction.Open : row[hit];
            if (a == CaptureAction.Back) { fallback = false; Draw(); return; }
            try
            {
                string f = FileNow();
                life = Math.Max(life, 5);
                bool done = CaptureActions.Run(a, f);
                if (done && !IsDisposed && current == this) Close();
                else Draw();
            }
            catch (Exception ex) { Program.Log("Capture card: " + ex.Message); ScreenCapture.Toast("Couldn't use that capture"); }
        }

        // Two-finger swipe to the right on a touchpad.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x020E) // WM_MOUSEHWHEEL
            {
                wheel = Math.Max(0, wheel + (short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                if (wheel >= 240 && !leaving) { inside = false; life = 0; Leave(); }
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            t.Dispose();
            if (vsync != null) vsync.Dispose();
            if (surface != null) surface.Dispose();
            foreach (Bitmap b in new[] { source, unsaved, art, frosted }) if (b != null) b.Dispose();
            if (current == this) current = null;
            base.OnFormClosed(e);
        }

        // ---------- a recording's length (the shell's media property) ----------

        [StructLayout(LayoutKind.Sequential)] struct Key { public Guid Id; public int Pid; }
        [StructLayout(LayoutKind.Sequential)] struct Value { public ushort Type, a, b, c; public long Number; public IntPtr More; }
        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IStore { void Count(out uint n); void At(uint i, out Key key); void Get(ref Key key, out Value value); }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHGetPropertyStoreFromParsingName(string file, IntPtr context, int flags, ref Guid iid, out IStore store);

        // "m:ss", or null when Windows doesn't know. STA thread.
        internal static string Duration(string file)
        {
            try
            {
                Guid iid = typeof(IStore).GUID;
                IStore store;
                SHGetPropertyStoreFromParsingName(file, IntPtr.Zero, 0, ref iid, out store);
                try
                {
                    var key = new Key { Id = new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), Pid = 3 }; // System.Media.Duration, 100 ns
                    Value v;
                    store.Get(ref key, out v);
                    if (v.Type != 21) return null; // VT_UI8
                    var span = TimeSpan.FromTicks(v.Number);
                    int s = (int)Math.Round(span.TotalSeconds);
                    return s >= 3600 ? s / 3600 + ":" + (s / 60 % 60).ToString("00") + ":" + (s % 60).ToString("00") : s / 60 + ":" + (s % 60).ToString("00");
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            catch (Exception e) { Program.Log("Recording length: " + e.Message); return null; }
        }
    }
}
