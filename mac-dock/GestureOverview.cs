// Mission Control for the touchpad gestures: every open window (or only the front app's, "App Expose") flies from where it
// is into a grid, following the fingers. The windows are live DWM thumbnails, so the compositor does the drawing.
// Click a window to switch to it; Esc, a click elsewhere or losing focus closes it.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed class GestureOverview : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Rc { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct ThumbProps { public int Flags; public Rc Dest, Source; public byte Opacity; public int Visible, ClientOnly; }

        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref ThumbProps props);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Rc r, int size);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rc r);
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        sealed class Item
        {
            public IntPtr Window, Thumb;
            public string Title;
            public RectangleF From, To; // client coordinates
            public Rectangle Source;    // the visible part of the window, without its invisible resize borders
        }

        static GestureOverview current;

        readonly List<Item> items = new List<Item>(); // back to front
        readonly FrameClock clock = new FrameClock();
        readonly VsyncDriver vsync;
        readonly System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 500 };
        readonly Font font = Typography.Text(10.5f, Weight.Medium);
        readonly bool appOnly;
        Bitmap back;
        double prog, target, goal = 1, velocity;
        bool driven = true, labels, gone, restoreFocus = true;
        int lastDrive = Environment.TickCount, hover = -1;
        IntPtr previous, picked;

        public static bool IsOpen { get { return current != null && !current.IsDisposed && !current.gone; } }
        public static bool ShowingOneApp { get { return IsOpen && current.appOnly; } }
        public static double Shown { get { return IsOpen ? current.prog : 0; } }

        // onlyApp: zero for every window, or a window whose app's windows are the only ones shown.
        // Returns false when there is nothing to show.
        public static bool Begin(IntPtr onlyApp)
        {
            if (IsOpen) return false;
            var f = new GestureOverview(onlyApp != IntPtr.Zero);
            if (!f.Collect(onlyApp)) { f.Dispose(); return false; }
            current = f;
            f.Open();
            return true;
        }

        // Fingers are moving: p is how far open (0..1).
        public static void Drive(double p)
        {
            if (!IsOpen) return;
            current.driven = true; current.lastDrive = Environment.TickCount;
            current.target = Math.Max(0, Math.Min(1, p));
            current.Kick();
        }

        public static void Settle(bool open)
        {
            if (!IsOpen) return;
            current.driven = false; current.goal = open ? 1 : 0;
            current.Kick();
        }

        public static void Dismiss() { Settle(false); }

        GestureOverview(bool oneApp)
        {
            appOnly = oneApp;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            Text = "MacDock Mission Control";
            Bounds = DockForm.DockScreen.Bounds;
            vsync = new VsyncDriver(this, Step);
            guard.Tick += (s, e) => { if (driven && Environment.TickCount - lastDrive > 1500) Settle(prog > 0.5); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80; // layered (fades as a whole); tool window so it stays out of Alt+Tab
                return cp;
            }
        }

        bool Collect(IntPtr onlyApp)
        {
            var order = new List<IntPtr>();
            NativeMethods.EnumWindows((h, l) => { order.Add(h); return true; }, IntPtr.Zero);
            var windows = new List<IntPtr>();
            foreach (KeyValuePair<string, List<IntPtr>> app in DockScan.RunningCopy()) // the dock's latest scan
            {
                if (onlyApp != IntPtr.Zero && !app.Value.Contains(onlyApp)) continue;
                windows.AddRange(app.Value.Where(h => NativeMethods.IsWindowVisible(h) && !NativeMethods.IsIconic(h) && !Cloaked(h)));
            }
            foreach (IntPtr h in windows.OrderByDescending(w => order.IndexOf(w))) items.Add(new Item { Window = h, Title = WinUtil.TitleOf(h) });
            return items.Count > 0;
        }

        // On another virtual desktop (or hidden by Windows) since the dock last looked.
        static bool Cloaked(IntPtr h) { int v; return NativeMethods.DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0; }

        void Open()
        {
            previous = Win32.GetForegroundWindow();
            WallpaperThumb.Want();
            var h = Handle;
            SetLayeredWindowAttributes(h, 0, 0, 2);
            foreach (Item it in items.ToList())
            {
                Rc outer, seen;
                if (DwmRegisterThumbnail(h, it.Window, out it.Thumb) != 0 || !GetWindowRect(it.Window, out outer)) { Release(it); items.Remove(it); continue; }
                if (DwmGetWindowAttribute(it.Window, 9, out seen, Marshal.SizeOf(typeof(Rc))) != 0) seen = outer;
                int w = Math.Max(1, seen.Right - seen.Left), ht = Math.Max(1, seen.Bottom - seen.Top);
                it.Source = new Rectangle(seen.Left - outer.Left, seen.Top - outer.Top, w, ht);
                it.From = new RectangleF(seen.Left - Left, seen.Top - Top, w, ht);
            }
            Layout();
            Compose();
            Show();
            Apply();
            WinUtil.Focus(h);
            Activate();
            RaiseChrome();
            guard.Start();
            clock.Reset();
            Kick();
        }

        static void RaiseChrome()
        {
            foreach (Form f in Application.OpenForms.Cast<Form>().ToList())
                if (f is TopBar || f is IslandForm) DockForm.KeepOnTop(f);
            if (DockForm.Instance != null) DockForm.Instance.Reassert();
        }

        new void Layout()
        {
            int n = items.Count;
            if (n == 0) return;
            var area = new Rectangle(60, 90, Width - 120, Height - 240);
            int cols = 1; double best = -1;
            for (int c = 1; c <= n; c++)
            {
                int rows = (n + c - 1) / c;
                double size = Math.Min(area.Width / (double)c - 40, (area.Height / (double)rows - 56) * 1.6);
                if (size > best) { best = size; cols = c; }
            }
            int rowCount = (n + cols - 1) / cols, cw = area.Width / cols, ch = area.Height / rowCount;
            for (int i = 0; i < n; i++)
            {
                Item it = items[n - 1 - i]; // front window first
                int row = i / cols, col = i % cols, inRow = Math.Min(cols, n - row * cols);
                float scale = Math.Min(1f, Math.Min((cw - 40) / it.From.Width, (ch - 56) / it.From.Height));
                float w = it.From.Width * scale, h = it.From.Height * scale;
                float x = area.Left + (cols - inRow) * cw / 2f + col * cw + (cw - w) / 2f, y = area.Top + row * ch + (ch - 32 - h) / 2f;
                it.To = new RectangleF(x, y, w, h);
            }
        }

        void Compose()
        {
            back = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(back))
            {
                g.Clear(Color.FromArgb(28, 30, 36));
                Bitmap wall = WallpaperThumb.Image;
                if (wall != null)
                {
                    try
                    {
                        float s = Math.Max(Width / (float)wall.Width, Height / (float)wall.Height);
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(wall, (Width - wall.Width * s) / 2, (Height - wall.Height * s) / 2, wall.Width * s, wall.Height * s);
                    }
                    catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                }
                using (var dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(dim, 0, 0, Width, Height);
            }
        }

        void Kick() { if (!vsync.Active) vsync.Wake(); }

        void Step()
        {
            if (gone) return;
            double dt = vsync.Frame(clock.Next());
            double to = driven ? target : goal;
            if (Motion.Reduced) prog = to;
            else if (driven)
            {
                double step = (to - prog) * (1 - Math.Exp(-dt * 45));
                velocity += (step / dt - velocity) * 0.4;
                prog += step;
            }
            else
            {
                // A critically damped spring that starts at the fingers' speed, so letting go has no visible change of pace.
                var s = new Spring(prog) { Velocity = velocity };
                s.Step(to, 18, 1, dt);
                velocity = s.Velocity; prog = Math.Max(0, Math.Min(1, s.Value));
            }
            if (Math.Abs(to - prog) < 0.002 && (driven || Math.Abs(velocity) < 0.05)) { prog = to; velocity = 0; }
            Apply();
            if (!driven && goal <= 0 && prog <= 0) { Finish(); return; }
            if (prog == to) vsync.Sleep(); // Drive and Settle wake it again
        }

        void Apply()
        {
            SetLayeredWindowAttributes(Handle, 0, (byte)(255 * Math.Max(0, Math.Min(1, prog * 5))), 2);
            for (int i = 0; i < items.Count; i++) Place(items[i]);
            bool want = prog >= 0.999;
            if (want != labels) { labels = want; Invalidate(); }
        }

        RectangleF At(Item it)
        {
            float p = (float)prog;
            return new RectangleF(it.From.X + (it.To.X - it.From.X) * p, it.From.Y + (it.To.Y - it.From.Y) * p,
                it.From.Width + (it.To.Width - it.From.Width) * p, it.From.Height + (it.To.Height - it.From.Height) * p);
        }

        void Place(Item it)
        {
            Rectangle d = Rectangle.Round(At(it));
            var props = new ThumbProps
            {
                Flags = 1 | 2 | 4 | 8, // destination, source, opacity, visible
                Dest = new Rc { Left = d.Left, Top = d.Top, Right = d.Right, Bottom = d.Bottom },
                Source = new Rc { Left = it.Source.Left, Top = it.Source.Top, Right = it.Source.Right, Bottom = it.Source.Bottom },
                Opacity = 255, Visible = 1
            };
            DwmUpdateThumbnailProperties(it.Thumb, ref props);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (back != null) e.Graphics.DrawImageUnscaled(back, 0, 0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!labels) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Typography.Prepare(g);
            using (var white = new SolidBrush(Color.White))
            using (var rim = new Pen(Color.FromArgb(235, 255, 255, 255), 4))
            using (var centred = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                for (int i = 0; i < items.Count; i++)
                {
                    Item it = items[i];
                    if (i == hover) g.DrawRectangle(rim, Rectangle.Inflate(Rectangle.Round(it.To), 4, 4));
                    string title = Typography.Safe(it.Title ?? "");
                    float w = Math.Max(160, it.To.Width);
                    g.DrawStringAA(title, Typography.FontFor(font, title), white, new RectangleF(it.To.X + (it.To.Width - w) / 2, it.To.Bottom + 10, w, 28), centred);
                }
        }

        int Hit(Point p)
        {
            for (int i = items.Count - 1; i >= 0; i--) if (At(items[i]).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int h = Hit(e.Location);
            if (h >= 0)
            {
                Item it = items[h];
                picked = it.Window;
                // Registering again puts the chosen window's picture above the others while it flies home.
                items.RemoveAt(h); items.Add(it);
                DwmUnregisterThumbnail(it.Thumb);
                if (DwmRegisterThumbnail(Handle, it.Window, out it.Thumb) == 0) Place(it);
                hover = -1;
            }
            Settle(false);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Settle(false); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // Switching to another app closes it at once, so it can never sit over a window the user moved to.
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (gone || !IsHandleCreated) return;
            BeginInvoke(new Action(() =>
            {
                if (gone) return;
                IntPtr fg = Win32.GetForegroundWindow();
                uint pid; GetWindowThreadProcessId(fg, out pid);
                if (fg == IntPtr.Zero || pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id && !(Control.FromHandle(fg) is MissionControl)) return;
                restoreFocus = false; Finish();
            }));
        }

        void Finish()
        {
            if (gone) return;
            gone = true;
            SetLayeredWindowAttributes(Handle, 0, 0, 2); DwmFlush(); // invisible before the thumbnails go, or the bare backdrop shows for a frame
            Close();
        }

        static void Release(Item it)
        {
            if (it.Thumb != IntPtr.Zero) DwmUnregisterThumbnail(it.Thumb);
            it.Thumb = IntPtr.Zero;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            gone = true;
            guard.Stop(); guard.Dispose();
            vsync.Dispose();
            base.OnFormClosed(e);
            foreach (Item it in items) Release(it);
            if (back != null) { back.Dispose(); back = null; }
            if (current == this) current = null;
            if (picked != IntPtr.Zero) WinUtil.Focus(picked);
            else if (restoreFocus) WinUtil.Focus(previous);
            MemTrim.Soon(2500);
        }
    }
}
