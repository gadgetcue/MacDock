// Recorder windows: the macOS-style toolbar (live-blur glass), the screen / window / area picker over the live
// desktop, the countdown, click rings and the outline around a recorded area. No keyboard or mouse hooks.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MacDock
{
    // A per-pixel-alpha window painted by Draw().
    class RecLayer : Form
    {
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);

        Surface surface;
        readonly bool noActivate, through;

        public RecLayer(Rectangle bounds, bool noActivate, bool through)
        {
            this.noActivate = noActivate; this.through = through;
            FormBorderStyle = FormBorderStyle.None; AutoScaleMode = AutoScaleMode.None; ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual; TopMost = true; Bounds = bounds; KeyPreview = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x8;
                if (noActivate) cp.ExStyle |= 0x08000000;
                if (through) cp.ExStyle |= 0x20;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return noActivate; } }

        public void HideFromCapture() { SetWindowDisplayAffinity(Handle, 0x11); }

        protected virtual void Draw(Graphics g) { }

        public void Render(byte opacity = 255)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (surface == null || surface.Width != Width || surface.Height != Height) { if (surface != null) surface.Dispose(); surface = new Surface(Width, Height); }
            using (Graphics g = surface.Begin()) { g.SmoothingMode = SmoothingMode.AntiAlias; Typography.Prepare(g); Draw(g); }
            surface.Present(Handle, Left, Top, opacity);
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); Render(); }
        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing && surface != null) { surface.Dispose(); surface = null; } }

        // Tinted glass over the live blur.
        public void Glass(Graphics g, RectangleF r, float radius)
        {
            LiveBlur.Set(this, new GlassShape(r, radius));
            using (GraphicsPath p = Layered.RoundedRect(r, radius))
            using (var fill = new SolidBrush(Color.FromArgb(LiveBlur.Supported && LiveBlur.On ? 150 : 236, 32, 32, 36)))
            using (var rim = new Pen(Color.FromArgb(60, 255, 255, 255), 1f))
            { g.FillPath(fill, p); if (!GlassRim.Around(g, r, radius)) g.DrawPath(rim, p); }
        }

        public static Font FontAt(float points, float scale, Weight w = Weight.Medium)
        {
            float system;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) system = g.DpiX / 96f;
            return Typography.Text(points * scale / system, w);
        }

        public static void Label(Graphics g, string text, Font f, Color c, RectangleF r)
        {
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(text, f, b, r, sf);
        }
    }

    // Close | Entire screen, Window, Selected area | Options | Record
    sealed class RecToolbar : RecLayer
    {
        static RecToolbar current;
        readonly float sc;
        readonly Font font;
        readonly Rectangle[] hit = new Rectangle[6]; // close, screen, window, area, options, record
        readonly Screen screen;
        MenuPopup menu;
        int hot = -1;
        RecKind kind = RecCfg.Target;
        FrameTimer fade;
        readonly Stopwatch since = Stopwatch.StartNew();
        static readonly string[] Names = { "Close", "Record entire screen", "Record a window", "Record selected area", "Options", "Start recording" };

        public static void Toggle()
        {
            if (current != null) { current.Close(); return; }
            if (RecPicker.CloseAll()) return;
            current = new RecToolbar(RecCfg.Monitor);
            current.Show();
            current.Activate();
        }

        // The hotkey: record what was picked last time, without the toolbar.
        public static void StartLast()
        {
            if (current != null) current.Close();
            Begin(RecCfg.Target, RecCfg.Monitor);
        }

        static void Begin(RecKind kind, Screen screen)
        {
            if (kind == RecKind.Screen) ScreenCapture.BeginRecording(new RecOptions { Monitor = screen.Bounds });
            else RecPicker.Pick(kind == RecKind.Window, ScreenCapture.BeginRecording);
        }

        RecToolbar(Screen screen) : base(Place(screen), false, false)
        {
            this.screen = screen;
            sc = Dpi.Of(screen);
            font = FontAt(9f, sc);
            Text = "Screen Recording";
            int x = P(10), y = P(30), h = P(38);
            int[] w = { 30, 46, 46, 46, 86, 80 };
            for (int i = 0; i < 6; i++)
            {
                hit[i] = new Rectangle(x, y, P(w[i]), h);
                x += P(w[i]) + P(i == 0 || i == 3 ? 17 : 6);
            }
            if (fade == null) fade = new FrameTimer(this);
            fade.Tick += (s, e) =>
            {
                double k = Motion.Reduced ? 1 : Math.Min(1, since.ElapsedMilliseconds / 180.0);
                Render((byte)(255 * (1 - Math.Pow(1 - k, 3))));
                if (k >= 1) fade.Stop();
            };
            fade.Start();
        }

        static Rectangle Place(Screen s)
        {
            float k = Dpi.Of(s);
            int w = (int)(408 * k), h = (int)(76 * k);
            return new Rectangle(s.Bounds.Left + (s.Bounds.Width - w) / 2, s.WorkingArea.Bottom - h - (int)(120 * k), w, h);
        }

        int P(float v) { return (int)Math.Round(v * sc); }

        protected override void Draw(Graphics g)
        {
            Glass(g, new RectangleF(0.5f, P(22), Width - 1, Height - P(22) - 1), 14 * sc);
            Color white = Color.FromArgb(240, 255, 255, 255);
            using (var sep = new Pen(Color.FromArgb(55, 255, 255, 255)))
                foreach (int i in new[] { 1, 4 }) { int x = hit[i].Left - P(9); g.DrawLine(sep, x, hit[i].Top + P(6), x, hit[i].Bottom - P(6)); }
            for (int i = 0; i < 6; i++)
            {
                Rectangle r = hit[i];
                bool lit = i >= 1 && i <= 3 && (int)kind == i - 1;
                if (lit || i == hot || i == 5)
                    using (GraphicsPath p = Layered.RoundedRect(r, 8 * sc))
                    using (var b = new SolidBrush(i == 5 ? Color.FromArgb(i == hot ? 255 : 225, 255, 59, 48) : Color.FromArgb(lit ? 62 : 32, 255, 255, 255)))
                        g.FillPath(b, p);
                float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f;
                using (var pen = new Pen(white, 1.6f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    if (i == 0) { g.DrawEllipse(pen, cx - 9 * sc, cy - 9 * sc, 18 * sc, 18 * sc); g.DrawLine(pen, cx - 3.5f * sc, cy - 3.5f * sc, cx + 3.5f * sc, cy + 3.5f * sc); g.DrawLine(pen, cx + 3.5f * sc, cy - 3.5f * sc, cx - 3.5f * sc, cy + 3.5f * sc); }
                    else if (i >= 1 && i <= 3)
                    {
                        var box = new RectangleF(cx - 12 * sc, cy - 9 * sc, 24 * sc, 17 * sc);
                        using (GraphicsPath p = Layered.RoundedRect(box, 3 * sc))
                        {
                            if (i == 3) pen.DashPattern = new float[] { 2.2f, 1.8f };
                            g.DrawPath(pen, p);
                        }
                        if (i == 1) g.DrawLine(pen, cx - 6 * sc, cy + 11.5f * sc, cx + 6 * sc, cy + 11.5f * sc);
                        if (i == 2) { g.DrawLine(pen, box.Left, box.Top + 5 * sc, box.Right, box.Top + 5 * sc); using (var d = new SolidBrush(white)) g.FillEllipse(d, box.Left + 3 * sc, box.Top + 1.6f * sc, 2.2f * sc, 2.2f * sc); }
                    }
                }
                if (i == 4) Label(g, "Options  ⌄", font, white, r);
                if (i == 5) Label(g, "Record", font, Color.White, r);
            }
            Label(g, "", font, white, Rectangle.Empty);
            if (hot >= 0)
            {
                float w = g.MeasureString(Names[hot], font).Width + 18 * sc;
                float x = Math.Max(1, Math.Min(Width - w - 1, hit[hot].Left + hit[hot].Width / 2f - w / 2));
                var tip = new RectangleF(x, 0, w, 19 * sc);
                using (GraphicsPath p = Layered.RoundedRect(tip, 6 * sc)) using (var b = new SolidBrush(Color.FromArgb(235, 40, 40, 44))) g.FillPath(b, p);
                Label(g, Names[hot], font, white, tip);
            }
        }

        int At(Point p) { for (int i = 0; i < hit.Length; i++) if (hit[i].Contains(p)) return i; return -1; }
        protected override void OnMouseMove(MouseEventArgs e) { int h = At(e.Location); if (h != hot) { hot = h; Render(); } }
        protected override void OnMouseLeave(EventArgs e) { hot = -1; Render(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            int i = At(e.Location);
            if (i == 0) Close();
            else if (i >= 1 && i <= 3) { kind = (RecKind)(i - 1); RecCfg.Target = kind; Render(); }
            else if (i == 4) Options();
            else if (i == 5) Go();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Return) Go();
        }

        void Go()
        {
            RecKind k = kind;
            Screen s = screen;
            RecCfg.Target = k;
            Close();
            Begin(k, s);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (fade != null) fade.Dispose();
            if (menu != null && !menu.IsDisposed) menu.Close();
            if (current == this) current = null;
            base.OnFormClosed(e);
        }

        static MenuEntry Check(string text, bool on, Action click) { var m = MenuEntry.Item(text, null, click); m.Checked = on; return m; }
        static MenuEntry Sub(string text, List<MenuEntry> list) { return MenuEntry.Menu(text, null, list); }

        void Options()
        {
            var save = new List<MenuEntry>();
            string standard = RecordFolder.Default, desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), cur = RecordFolder.Current;
            save.Add(Check("Screen Recordings", cur == standard, RecordFolder.Reset));
            save.Add(Check("Desktop", cur == desktop, () => RecordFolder.Choose(desktop)));
            if (cur != standard && cur != desktop) save.Add(Check(ShotFolder.Short(Typography.Safe(cur)), true, () => { }));
            save.Add(MenuEntry.Item("Other Location…", null, PickFolder));

            var timer = new List<MenuEntry>();
            foreach (int n in new[] { 0, 5, 10 }) { int v = n; timer.Add(Check(v == 0 ? "None" : v + " Seconds", RecCfg.Timer == v, () => RecCfg.Timer = v)); }

            var mic = new List<MenuEntry>();
            mic.Add(Check("None", !RecCfg.Mic, () => RecCfg.Mic = false));
            mic.Add(Check("Default Microphone", RecCfg.Mic && RecCfg.MicId == null, () => { RecCfg.Mic = true; RecCfg.MicId = null; }));
            foreach (var d in RecMixer.Microphones()) { string id = d.Key; mic.Add(Check(d.Value, RecCfg.Mic && RecCfg.MicId == id, () => { RecCfg.Mic = true; RecCfg.MicId = id; })); }

            var list = new List<MenuEntry> { Sub("Save to", save), Sub("Timer", timer), Sub("Microphone", mic) };
            if (Screen.AllScreens.Length > 1)
            {
                var mons = new List<MenuEntry>();
                Screen[] all = Screen.AllScreens;
                for (int i = 0; i < all.Length; i++)
                {
                    Screen s = all[i];
                    mons.Add(Check("Display " + (i + 1) + "  (" + s.Bounds.Width + " × " + s.Bounds.Height + ")", s.DeviceName == screen.DeviceName, () => { RecCfg.Monitor = s; Close(); Toggle(); }));
                }
                list.Add(Sub("Display", mons));
            }
            string[] q = { "Low", "Medium", "High" };
            var quality = new List<MenuEntry>();
            for (int i = 0; i < 3; i++) { int v = i; quality.Add(Check(q[i], RecCfg.Quality == v, () => RecCfg.Quality = v)); }
            quality.Add(MenuEntry.Sep());
            quality.Add(Check("60 fps", RecCfg.Fps == 60, () => RecCfg.Fps = 60));
            quality.Add(Check("30 fps", RecCfg.Fps == 30, () => RecCfg.Fps = 30));
            list.Add(Sub("Quality", quality));
            list.Add(MenuEntry.Sep());
            list.Add(Check("Record System Audio", RecCfg.System, () => RecCfg.System = !RecCfg.System));
            list.Add(Check("Show Mouse Clicks", RecCfg.Clicks, () => RecCfg.Clicks = !RecCfg.Clicks));
            list.Add(Check("Show Mouse Pointer", RecCfg.Cursor, () => RecCfg.Cursor = !RecCfg.Cursor));
            list.Add(MenuEntry.Sep());
            list.Add(Check("Show Floating Thumbnail", RecCfg.Thumb, () => RecCfg.Thumb = !RecCfg.Thumb));
            list.Add(Check("Copy to Clipboard", RecCfg.Clipboard, () => RecCfg.Clipboard = !RecCfg.Clipboard));
            list.Add(Check("Remember Last Selection", RecCfg.Remember, () => RecCfg.Remember = !RecCfg.Remember));
            if (menu != null && !menu.IsDisposed) menu.Close();
            menu = new MenuPopup(list, PointToScreen(new Point(hit[4].Left, hit[4].Top - 4)), 0, () => menu = null);
            menu.Show();
        }

        void PickFolder()
        {
            BeginInvoke((Action)(() =>
            {
                using (var d = new MacFolderDialog { Description = "Choose where MacDock saves recordings", ShowNewFolderButton = true })
                {
                    if (System.IO.Directory.Exists(RecordFolder.Current)) d.SelectedPath = RecordFolder.Current;
                    if (d.ShowDialog(this) == DialogResult.OK && RecordFolder.Choose(d.SelectedPath) != null) ScreenCapture.Toast("Can't save there: folder unchanged");
                }
            }));
        }
    }

    // Dims the live desktop: click a window, or drag an area and press Record. Esc or right-click cancels.
    sealed class RecPicker : RecLayer
    {
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetInt(IntPtr h, int attr, out int v, int size);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

        static RecPicker current;
        readonly bool windows;
        readonly Action<RecOptions> done;
        readonly List<KeyValuePair<IntPtr, Rectangle>> found = new List<KeyValuePair<IntPtr, Rectangle>>(); // top-most first
        readonly float sc;
        readonly Font font;
        Rectangle sel, button; // client coordinates
        IntPtr over;
        Point from;
        bool dragging;
        long drawn;

        public static bool CloseAll() { if (current == null) return false; current.Close(); return true; }

        public static void Pick(bool windows, Action<RecOptions> done)
        {
            CloseAll();
            current = new RecPicker(windows, done);
            current.Show();
            Native.SetForegroundWindow(current.Handle);
            current.Activate();
        }

        RecPicker(bool windows, Action<RecOptions> done) : base(SystemInformation.VirtualScreen, false, false)
        {
            this.windows = windows; this.done = done;
            sc = Dpi.Of(Screen.PrimaryScreen);
            font = FontAt(10f, sc);
            Cursor = windows ? Cursors.Hand : Cursors.Cross;
            Text = "MacDock recording picker";
            if (windows) Find();
            else
            {
                Rectangle last = RecCfg.Region;
                if (!last.IsEmpty && SystemInformation.VirtualScreen.Contains(last)) { sel = last; sel.Offset(-Left, -Top); }
            }
        }

        void Find()
        {
            uint me = (uint)Process.GetCurrentProcess().Id;
            EnumWindows((h, l) =>
            {
                uint pid; Native.GetWindowThreadProcessId(h, out pid);
                int cloaked;
                // MacDock's own app windows can be recorded; the dock, widgets, overlays and this picker can't.
                if ((pid == me && ((GetWindowLong(h, -20) & 0x8000080) != 0 || (IsHandleCreated && h == Handle))) || !Native.IsWindowVisible(h) || Native.IsIconic(h) || (DwmGetInt(h, 14, out cloaked, 4) == 0 && cloaked != 0) || (GetWindowLong(h, -20) & 0x20) != 0) return true;
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return true;
                RECT r;
                if (DwmGetWindowAttribute(h, 9, out r, 16) != 0 || r.R - r.L < 80 || r.B - r.T < 60) return true;
                var rc = Rectangle.FromLTRB(r.L - Left, r.T - Top, r.R - Left, r.B - Top);
                found.Add(new KeyValuePair<IntPtr, Rectangle>(h, rc));
                return true;
            }, IntPtr.Zero);
        }

        Rectangle MonitorOf(Point client) { Rectangle m = Screen.FromPoint(PointToScreen(client)).Bounds; m.Offset(-Left, -Top); return m; }

        protected override void Draw(Graphics g)
        {
            using (var shade = new SolidBrush(Color.FromArgb(95, 0, 0, 0))) g.FillRectangle(shade, 0, 0, Width, Height);
            if (!sel.IsEmpty)
            {
                g.SmoothingMode = SmoothingMode.None;
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var clear = new SolidBrush(windows ? Color.FromArgb(70, 10, 132, 255) : Color.FromArgb(1, 0, 0, 0))) g.FillRectangle(clear, sel); // alpha 1: still takes the mouse
                g.CompositingMode = CompositingMode.SourceOver;
                using (var pen = new Pen(windows ? Color.FromArgb(255, 10, 132, 255) : Color.White, windows ? 3 : 1)) { if (!windows) pen.DashPattern = new float[] { 6, 4 }; g.DrawRectangle(pen, sel); }
                g.SmoothingMode = SmoothingMode.AntiAlias;
            }
            Rectangle main = Screen.FromPoint(Cursor.Position == Point.Empty ? Point.Empty : Cursor.Position).Bounds;
            main.Offset(-Left, -Top);
            string hint = windows ? "Click a window to record it  ·  Esc cancels" : sel.IsEmpty ? "Drag to select an area  ·  Esc cancels" : "Press Return or Record, or drag a new area  ·  Esc cancels";
            Pill(g, hint, new Point(main.Left + main.Width / 2, main.Top + (int)(64 * sc)), Color.FromArgb(225, 32, 32, 36));
            button = Rectangle.Empty;
            if (!windows && !sel.IsEmpty && !dragging)
            {
                Rectangle m = MonitorOf(new Point(sel.Left + sel.Width / 2, sel.Top + sel.Height / 2));
                int y = sel.Bottom + (int)(26 * sc);
                if (y + 20 * sc > m.Bottom) y = sel.Bottom - (int)(30 * sc);
                button = Pill(g, "●  Record  " + sel.Width + " × " + sel.Height, new Point(sel.Left + sel.Width / 2, y), Color.FromArgb(245, 255, 59, 48));
            }
            else if (!windows && !sel.IsEmpty) Pill(g, sel.Width + " × " + sel.Height, new Point(sel.Left + sel.Width / 2, sel.Bottom + (int)(20 * sc)), Color.FromArgb(225, 32, 32, 36));
        }

        Rectangle Pill(Graphics g, string text, Point centre, Color fill)
        {
            SizeF s = g.MeasureString(text, font);
            var r = new Rectangle(centre.X - (int)(s.Width / 2 + 14 * sc), centre.Y - (int)(15 * sc), (int)(s.Width + 28 * sc), (int)(30 * sc));
            using (GraphicsPath p = Layered.RoundedRect(r, r.Height / 2f)) using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            Label(g, text, font, Color.White, r);
            return r;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Close(); return; }
            if (windows) { Hover(e.Location); if (over != IntPtr.Zero) Finish(); return; }
            if (button.Contains(e.Location)) { Finish(); return; }
            from = e.Location; dragging = true; sel = Rectangle.Empty; Render();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (windows) { Hover(e.Location); return; }
            if (!dragging) return;
            Rectangle m = MonitorOf(from); // one monitor per recording
            var p = new Point(Math.Max(m.Left, Math.Min(m.Right, e.X)), Math.Max(m.Top, Math.Min(m.Bottom, e.Y)));
            sel = Rectangle.FromLTRB(Math.Min(from.X, p.X), Math.Min(from.Y, p.Y), Math.Max(from.X, p.X), Math.Max(from.Y, p.Y));
            if (Environment.TickCount - drawn >= 15) { drawn = Environment.TickCount; Render(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!dragging) return;
            dragging = false;
            if (sel.Width < 64 || sel.Height < 64) sel = Rectangle.Empty;
            Render();
        }

        void Hover(Point p)
        {
            IntPtr h = IntPtr.Zero; Rectangle r = Rectangle.Empty;
            foreach (var w in found) if (w.Value.Contains(p)) { h = w.Key; r = w.Value; break; }
            if (h == over) return;
            over = h; sel = r; Render();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Return && !sel.IsEmpty) Finish();
        }

        void Finish()
        {
            Rectangle r = sel; r.Offset(Left, Top);
            var o = new RecOptions { Monitor = Screen.FromRectangle(r).Bounds };
            if (windows) o.Window = over;
            else { o.Region = Rectangle.Intersect(r, o.Monitor); RecCfg.Region = o.Region; }
            Close();
            done(o);
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { if (current == this) current = null; base.OnFormClosed(e); }
    }

    // The seconds before recording starts, in the middle of the area; click it to cancel.
    sealed class RecCountdown : RecLayer
    {
        static RecCountdown current;
        static System.Windows.Forms.Timer pause;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 50 };
        readonly Stopwatch sw = Stopwatch.StartNew();
        readonly float sc;
        readonly Font font;
        readonly int seconds;
        int shown = -1;

        public static void Run(int seconds, Rectangle where, Action then)
        {
            Cancel();
            Action go = () =>
            {
                pause = new System.Windows.Forms.Timer { Interval = 350 };
                pause.Tick += (s, e) => { Cancel(); then(); };
                pause.Start();
            };
            if (seconds <= 0) { go(); return; }
            current = new RecCountdown(seconds, where, go);
            current.Show();
        }

        // True if there was something to cancel.
        public static bool Cancel()
        {
            bool any = false;
            if (current != null) { var c = current; current = null; c.Close(); any = true; }
            if (pause != null) { pause.Dispose(); pause = null; any = true; }
            return any;
        }

        RecCountdown(int seconds, Rectangle where, Action go) : base(Place(where), true, false)
        {
            this.seconds = seconds;
            sc = Dpi.Of(where);
            font = FontAt(44f, sc, Weight.Semibold);
            tick.Tick += (s, e) =>
            {
                int left = seconds - (int)(sw.ElapsedMilliseconds / 1000);
                if (left <= 0) { current = null; Close(); go(); return; }
                if (left != shown) Render();
            };
            tick.Start();
        }

        static Rectangle Place(Rectangle r)
        {
            int d = (int)(130 * Dpi.Of(r));
            return new Rectangle(r.Left + (r.Width - d) / 2, r.Top + (r.Height - d) / 2, d, d);
        }

        protected override void Draw(Graphics g)
        {
            shown = Math.Max(1, seconds - (int)(sw.ElapsedMilliseconds / 1000));
            Glass(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 30 * sc);
            Label(g, shown.ToString(), font, Color.White, new RectangleF(0, 0, Width, Height));
        }

        protected override void OnMouseUp(MouseEventArgs e) { Cancel(); }
        protected override void OnFormClosed(FormClosedEventArgs e) { tick.Dispose(); base.OnFormClosed(e); }
    }

    // While recording: the outline of a selected area (not in the video) and click rings (in the video).
    sealed class RecOverlays : IDisposable
    {

        sealed class Outline : RecLayer
        {
            public Outline(Rectangle r) : base(Rectangle.Inflate(r, 3, 3), true, true) { }
            protected override void Draw(Graphics g)
            {
                using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 1) { DashPattern = new float[] { 6, 4 } }) g.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
            }
        }

        sealed class Ring : RecLayer
        {
            readonly Stopwatch sw = Stopwatch.StartNew();
            public Ring(Point at, int d) : base(new Rectangle(at.X - d / 2, at.Y - d / 2, d, d), true, true) { }
            public bool Step() { if (sw.ElapsedMilliseconds > 420) return false; Render(); return true; }
            protected override void Draw(Graphics g)
            {
                float k = Math.Min(1f, sw.ElapsedMilliseconds / 420f), e = 1 - (1 - k) * (1 - k) * (1 - k);
                float d = Width * (0.35f + 0.6f * e), o = (Width - d) / 2;
                using (var b = new SolidBrush(Color.FromArgb((int)(90 * (1 - k)), 255, 214, 10))) g.FillEllipse(b, o, o, d, d);
                using (var pen = new Pen(Color.FromArgb((int)(255 * (1 - k)), 255, 214, 10), Width / 22f)) g.DrawEllipse(pen, o, o, d, d);
            }
        }

        readonly Outline outline;
        readonly List<Ring> rings = new List<Ring>();
        readonly System.Windows.Forms.Timer timer;
        bool wasDown;

        public RecOverlays(Rectangle region, bool clicks)
        {
            if (!region.IsEmpty) { outline = new Outline(region); outline.Show(); outline.HideFromCapture(); }
            if (!clicks) return;
            timer = new System.Windows.Forms.Timer { Interval = 15 };
            timer.Tick += (s, e) =>
            {
                bool down = (Native.GetAsyncKeyState(1) & 0x8000) != 0 || (Native.GetAsyncKeyState(2) & 0x8000) != 0; // mouse buttons only
                if (down && !wasDown) { var ring = new Ring(Cursor.Position, (int)(64 * Dpi.Of(Screen.FromPoint(Cursor.Position)))); rings.Add(ring); ring.Show(); }
                wasDown = down;
                for (int i = rings.Count - 1; i >= 0; i--) if (!rings[i].Step()) { rings[i].Close(); rings.RemoveAt(i); }
            };
            timer.Start();
        }

        public void Dispose()
        {
            if (timer != null) timer.Dispose();
            foreach (Ring r in rings) r.Close();
            rings.Clear();
            if (outline != null) outline.Close();
        }
    }
}
