// Screenshot area picker over a frozen, dimmed copy of the desktop (used by ScreenCapture.cs).
// Region: drag to select (live width x height); release captures, or keep the box to adjust it first: drag inside to
// move, drag the handles to resize, arrows nudge (Shift resizes, Ctrl x10), Return or double-click captures.
// Chips: size and ratio presets, saved sizes (capture-presets; right-click removes), last region, release/adjust
// (capture-adjust). Window (also a chip): click a window; Alt-click flips its shadow. Esc or right-click cancels.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MacDock
{
    sealed class ShotPicker : Form
    {
        public Rectangle Picked = Rectangle.Empty; // in the frozen bitmap's coordinates
        public static string NextPreset;            // "1280x720" or "16:9": applied to the next region picker
        readonly Bitmap shot, dimmed;
        bool windows;
        public IntPtr PickedWindow;
        public bool PickedShadow = true;
        public bool PickedDesktop;  // no window under the pointer: that whole display
        public float PickedRadius; // a desktop widget: cut from the screen as seen (glass included) with these corners
        readonly List<IntPtr> handles = new List<IntPtr>(); // parallel to rects
        readonly Rectangle screenArea;
        readonly List<Rectangle> rects = new List<Rectangle>(); // top-most first

        enum Drag { None, New, Move, Resize }
        sealed class ChipBox { public Rectangle R; public string Text; public bool Lit; public Action Click, Remove; }

        Drag drag = Drag.None;
        Point from, mouse;
        Rectangle sel, start;
        int handle = -1;      // 0..7: NW N NE E SE S SW W
        bool held;            // the box stays for adjusting
        bool space;
        double ratio;         // > 0: width / height is locked
        string preset = "";
        readonly List<ChipBox> chips = new List<ChipBox>();
        Rectangle chipArea, labelRect;
        Font font;

        static bool Adjust { get { return SetCfg.GetBool("capture-adjust", false); } set { SetCfg.SetBool("capture-adjust", value); } }

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

        public ShotPicker(Bitmap frozen, Rectangle screen, bool pickWindows)
        {
            shot = frozen; windows = pickWindows; screenArea = screen;
            dimmed = new Bitmap(frozen.Width, frozen.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(dimmed))
            using (var shade = new SolidBrush(Color.FromArgb(105, 0, 0, 0)))
            {
                g.DrawImage(frozen, new Rectangle(Point.Empty, frozen.Size), new Rectangle(Point.Empty, frozen.Size), GraphicsUnit.Pixel);
                g.FillRectangle(shade, 0, 0, frozen.Width, frozen.Height);
            }
            if (windows) FindWindows(screen);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = screen;
            Cursor = windows ? Cursors.Hand : Cursors.Cross;
            DoubleBuffered = true;
            Text = "MacDock screenshot picker";
            AllowTransparency = true; // stays a layered window, so making it visible repaints nothing
            Opacity = 0;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) systemScale = g.DpiX / 96f;
            mainScale = Dpi.Of(Screen.PrimaryScreen);
        }

        void FindWindows(Rectangle screen)
        {
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            EnumWindows((h, l) =>
            {
                uint pid; Native.GetWindowThreadProcessId(h, out pid);
                if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                // MacDock's own app windows (Settings, Notes...) and desktop widgets can be picked; the dock, overlays and this picker can't.
                if (pid == me && !(Control.FromHandle(h) is DeskWindow) && ((GetWindowLong(h, -20) & 0x8000080) != 0 || (IsHandleCreated && h == Handle))) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                if ((GetWindowLong(h, -20) & 0x20) != 0) return true; // click-through overlays
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                if (cls.ToString() == "Progman" || cls.ToString() == "WorkerW") return true;
                RECT r;
                if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) != 0 && !GetWindowRect(h, out r)) return true;
                if (r.R - r.L < 60 || r.B - r.T < 40) return true;
                var rc = Rectangle.FromLTRB(r.L - screen.Left, r.T - screen.Top, r.R - screen.Left, r.B - screen.Top);
                rc.Intersect(new Rectangle(Point.Empty, screen.Size));
                if (!rc.IsEmpty) { rects.Add(rc); handles.Add(h); }
                return true;
            }, IntPtr.Zero);
        }

        float systemScale = 1, mainScale = 1;
        int Px(float v) { return (int)Math.Round(v * mainScale); }
        // Point sizes follow the system DPI; this corrects them to the monitor being drawn on.
        Font FontAt(float scale) { return Typography.Text(10f * scale / systemScale); }
        float ScaleAt(Rectangle r) { r.Offset(screenArea.X, screenArea.Y); return Dpi.Of(r); }


        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int off = 1;
            Native.DwmSetWindowAttribute(Handle, 3, ref off, 4); // no open or close animation
        }

        // First paint happens while still fully transparent.
        void Reveal() { Refresh(); Opacity = 1; }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Native.SetForegroundWindow(Handle);
            Activate();
            mouse = PointToClient(Cursor.Position);
            string wanted = NextPreset;
            NextPreset = null;
            if (windows) { Hover(mouse); Reveal(); return; }
            BuildChips();
            int pw, ph;
            if (ParseSize(wanted ?? "", out pw, out ph)) Fixed(wanted, pw, ph);
            else if (wanted != null && wanted.Contains(":")) { string[] r = wanted.Split(':'); Ratio(wanted, double.Parse(r[0]) / double.Parse(r[1])); }
            else if (Adjust && !ScreenCapture.LastRegion.IsEmpty) UseLast();
            BuildChips();
            Reveal();
        }

        Rectangle Main { get { Rectangle m = Screen.PrimaryScreen.Bounds; m.Offset(-screenArea.X, -screenArea.Y); return m; } }
        Rectangle All { get { return new Rectangle(Point.Empty, shot.Size); } }

        // ---------- presets ----------

        public static List<string> Saved()
        {
            var l = new List<string>();
            foreach (string s in (SetCfg.Get("capture-presets") ?? "").Split(','))
            {
                int w, h;
                if (ParseSize(s, out w, out h)) l.Add(w + "x" + h);
            }
            return l;
        }

        static bool ParseSize(string s, out int w, out int h)
        {
            w = h = 0;
            string[] p = s.Trim().Split('x');
            return p.Length == 2 && int.TryParse(p[0], out w) && int.TryParse(p[1], out h) && w > 2 && h > 2 && w < 20000 && h < 20000;
        }

        void BuildChips()
        {
            chips.Clear();
            font = FontAt(mainScale);
            Add("Window", false, () =>
            {
                windows = true; held = false; preset = ""; ratio = 0;
                FindWindows(screenArea);
                chips.Clear(); chipArea = Rectangle.Empty;
                Cursor = Cursors.Hand;
                Select(Rectangle.Empty);
            });
            Add("Free", preset == "" && !held, () => { preset = ""; ratio = 0; held = false; Select(Rectangle.Empty); });
            AddSize("1280x720", false);
            AddSize("1920x1080", false);
            Add("16:9", preset == "16:9", () => Ratio("16:9", 16.0 / 9));
            Add("4:3", preset == "4:3", () => Ratio("4:3", 4.0 / 3));
            Add("1:1", preset == "1:1", () => Ratio("1:1", 1));
            foreach (string s in Saved()) if (s != "1280x720" && s != "1920x1080") AddSize(s, true);
            if (held && !sel.IsEmpty) Add("+ Save size", false, SaveSize);
            if (!ScreenCapture.LastRegion.IsEmpty) Add("Last region", preset == "last", UseLast);
            Add(Adjust ? "Adjust first: On" : "Adjust first: Off", Adjust, () => { Adjust = !Adjust; });

            // centred rows near the bottom of the main display
            Rectangle main = Main;
            int h = Px(26), gap = Px(7), max = Math.Min(Px(760), main.Width - 80), y = main.Bottom - Px(152);
            var rows = new List<List<ChipBox>> { new List<ChipBox>() };
            int used = 0;
            using (Graphics g = CreateGraphics())
                foreach (ChipBox c in chips)
                {
                    c.R = new Rectangle(0, 0, (int)g.MeasureString(c.Text, font).Width + Px(20), h);
                    if (used > 0 && used + c.R.Width > max) { rows.Add(new List<ChipBox>()); used = 0; }
                    rows[rows.Count - 1].Add(c);
                    used += c.R.Width + gap;
                }
            chipArea = Rectangle.Empty;
            foreach (var row in rows)
            {
                int w = -gap;
                foreach (ChipBox c in row) w += c.R.Width + gap;
                int x = main.Left + (main.Width - w) / 2;
                foreach (ChipBox c in row)
                {
                    c.R.Location = new Point(x, y);
                    x += c.R.Width + gap;
                    chipArea = chipArea.IsEmpty ? c.R : Rectangle.Union(chipArea, c.R);
                }
                y += h + gap;
            }
        }

        void Add(string text, bool lit, Action click) { chips.Add(new ChipBox { Text = text, Lit = lit, Click = click }); }

        void AddSize(string s, bool removable)
        {
            int w, h;
            if (!ParseSize(s, out w, out h)) return;
            var c = new ChipBox { Text = w + " × " + h, Lit = preset == s, Click = () => Fixed(s, w, h) };
            if (removable) c.Remove = () => { var l = Saved(); l.Remove(s); SetCfg.Set("capture-presets", string.Join(",", l.ToArray()), false); };
            chips.Add(c);
        }

        Point Centre { get { return !sel.IsEmpty ? new Point(sel.Left + sel.Width / 2, sel.Top + sel.Height / 2) : new Point(Main.Left + Main.Width / 2, Main.Top + Main.Height / 2); } }

        Rectangle Fit(Rectangle r)
        {
            r.Width = Math.Min(r.Width, All.Width); r.Height = Math.Min(r.Height, All.Height);
            r.X = Math.Max(0, Math.Min(r.X, All.Width - r.Width)); r.Y = Math.Max(0, Math.Min(r.Y, All.Height - r.Height));
            return r;
        }

        void Fixed(string name, int w, int h)
        {
            Point c = Centre;
            preset = name; ratio = 0; held = true;
            Select(Fit(new Rectangle(c.X - w / 2, c.Y - h / 2, w, h)));
        }

        void Ratio(string name, double k)
        {
            Point c = Centre;
            preset = name; ratio = k;
            int w = sel.IsEmpty ? Main.Width / 2 : sel.Width, h = (int)Math.Round(w / k);
            if (h > Main.Height) { h = Main.Height; w = (int)Math.Round(h * k); }
            held = true;
            Select(Fit(new Rectangle(c.X - w / 2, c.Y - h / 2, w, h)));
        }

        void UseLast()
        {
            Rectangle r = ScreenCapture.LastRegion;
            if (r.IsEmpty) return;
            r.Offset(-screenArea.X, -screenArea.Y);
            r.Intersect(All);
            if (r.IsEmpty) return;
            preset = "last"; ratio = 0; held = true;
            Select(r);
        }

        void SaveSize()
        {
            if (sel.Width < 3 || sel.Height < 3) return;
            var l = Saved();
            string s = sel.Width + "x" + sel.Height;
            l.Remove(s); l.Add(s);
            while (l.Count > 8) l.RemoveAt(0);
            SetCfg.Set("capture-presets", string.Join(",", l.ToArray()), false);
            preset = s;
        }

        // ---------- selection ----------

        Point[] Handles()
        {
            int l = sel.Left, t = sel.Top, r = sel.Right, b = sel.Bottom, mx = l + sel.Width / 2, my = t + sel.Height / 2;
            return new[] { new Point(l, t), new Point(mx, t), new Point(r, t), new Point(r, my), new Point(r, b), new Point(mx, b), new Point(l, b), new Point(l, my) };
        }

        int HandleAt(Point p)
        {
            if (!held || sel.IsEmpty) return -1;
            Point[] h = Handles();
            for (int i = 0; i < h.Length; i++) if (Math.Abs(p.X - h[i].X) <= Px(8) && Math.Abs(p.Y - h[i].Y) <= Px(8)) return i;
            return -1;
        }

        static Rectangle Between(Point a, Point b) { return Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)); }

        // A box from the fixed corner toward p, keeping any locked ratio and staying on screen.
        Rectangle Corner(Point anchor, Point p)
        {
            p.X = Math.Max(0, Math.Min(All.Width, p.X)); p.Y = Math.Max(0, Math.Min(All.Height, p.Y));
            if (ratio <= 0) return Between(anchor, p);
            int sx = p.X < anchor.X ? -1 : 1, sy = p.Y < anchor.Y ? -1 : 1;
            double w = Math.Max(Math.Abs(p.X - anchor.X), Math.Abs(p.Y - anchor.Y) * ratio);
            w = Math.Min(w, sx > 0 ? All.Width - anchor.X : anchor.X);
            w = Math.Min(w, (sy > 0 ? All.Height - anchor.Y : anchor.Y) * ratio);
            return Between(anchor, new Point(anchor.X + sx * (int)Math.Round(w), anchor.Y + sy * (int)Math.Round(w / ratio)));
        }

        Rectangle Resized(Point p)
        {
            int l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
            if (handle % 2 == 0) // corners: the opposite corner stays
                return Corner(new Point(handle == 0 || handle == 6 ? r : l, handle == 0 || handle == 2 ? b : t), p);
            p.X = Math.Max(0, Math.Min(All.Width, p.X)); p.Y = Math.Max(0, Math.Min(All.Height, p.Y));
            if (handle == 1) t = p.Y; else if (handle == 5) b = p.Y; else if (handle == 3) r = p.X; else l = p.X;
            Rectangle n = Between(new Point(l, t), new Point(r, b));
            if (ratio > 0)
            {
                if (handle == 1 || handle == 5) { int w = (int)Math.Round(n.Height * ratio); n = new Rectangle(start.Left + (start.Width - w) / 2, n.Top, w, n.Height); }
                else { int h = (int)Math.Round(n.Width / ratio); n = new Rectangle(n.Left, start.Top + (start.Height - h) / 2, n.Width, h); }
                n = Fit(n);
            }
            return n;
        }

        void Select(Rectangle r)
        {
            if (r == sel) { Invalidate(); return; }
            Dirty();
            sel = r;
            Dirty();
        }

        // Repaint around the current selection, its label and handles, and the hint and chips.
        void Dirty()
        {
            if (!sel.IsEmpty)
            {
                Invalidate(Rectangle.Inflate(sel, 12, 12));
                Invalidate(Rectangle.Inflate(Label(sel, Px(160), Px(30)), 8, 8));
            }
            if (!labelRect.IsEmpty) Invalidate(Rectangle.Inflate(labelRect, 4, 4));
            Rectangle main = Main;
            Invalidate(new Rectangle(main.Left, main.Bottom - Px(220), main.Width, Px(220)));
        }

        Rectangle Label(Rectangle r, int w, int h)
        {
            int x = r.Left, y = r.Bottom + 10;
            if (y + h > All.Height - 4) y = r.Top - h - 10;
            if (y < 4) y = r.Top + 10;
            x = Math.Max(4, Math.Min(x, All.Width - w - 4));
            return new Rectangle(x, y, w, h);
        }

        void Hover(Point p)
        {
            foreach (Rectangle r in rects)
                if (r.Contains(p)) { Select(r); return; }
            // the desktop (wallpaper, icons): the display under the pointer
            Rectangle display = Screen.FromPoint(new Point(p.X + screenArea.X, p.Y + screenArea.Y)).Bounds;
            display.Offset(-screenArea.X, -screenArea.Y);
            Select(display);
        }

        void Capture()
        {
            if (sel.Width > 2 && sel.Height > 2) { Picked = sel; Close(); }
        }

        // ---------- input ----------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!windows)
                foreach (ChipBox c in chips)
                    if (c.R.Contains(e.Location))
                    {
                        if (e.Button == MouseButtons.Left) c.Click();
                        else if (e.Button == MouseButtons.Right && c.Remove != null) c.Remove();
                        if (!windows) BuildChips();
                        Invalidate();
                        return;
                    }
            if (e.Button == MouseButtons.Right) { Close(); return; }
            if (e.Button != MouseButtons.Left) return;
            from = e.Location; start = sel;
            if (windows) { drag = Drag.New; return; }
            if (e.Clicks == 2 && held && sel.Contains(e.Location)) { Capture(); return; }
            handle = HandleAt(e.Location);
            if (handle >= 0) { drag = Drag.Resize; if (ratio <= 0) preset = ""; }
            else if (held && sel.Contains(e.Location)) drag = Drag.Move;
            else
            {
                drag = Drag.New; held = false;
                if (ratio <= 0) preset = "";
                Select(Rectangle.Empty);
            }
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point last = mouse;
            mouse = e.Location;
            if (windows) { Hover(e.Location); return; }
            switch (drag)
            {
                case Drag.New:
                    if (space) from.Offset(e.X - last.X, e.Y - last.Y); // Space moves the box while drawing it
                    if (e.Location != from) Select(Corner(from, e.Location));
                    break;
                case Drag.Move:
                    Rectangle m = start; m.Offset(e.X - from.X, e.Y - from.Y); Select(Fit(m));
                    break;
                case Drag.Resize:
                    Select(Resized(e.Location));
                    break;
                default:
                    int h = HandleAt(e.Location);
                    bool onChip = chips.Exists(c => c.R.Contains(e.Location));
                    Cursor = onChip ? Cursors.Hand : h == 0 || h == 4 ? Cursors.SizeNWSE : h == 2 || h == 6 ? Cursors.SizeNESW : h == 1 || h == 5 ? Cursors.SizeNS : h >= 0 ? Cursors.SizeWE
                        : held && sel.Contains(e.Location) ? Cursors.SizeAll : Cursors.Cross;
                    if (sel.IsEmpty) // pointer position readout before dragging
                    {
                        if (!labelRect.IsEmpty) Invalidate(Rectangle.Inflate(labelRect, 4, 4));
                        Invalidate(new Rectangle(e.X - Px(150), e.Y - Px(50), Px(300), Px(110)));
                    }
                    break;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || drag == Drag.None) return;
            Drag was = drag;
            drag = Drag.None;
            if (windows)
            {
                Hover(e.Location);
                int i = rects.FindIndex(r => r.Contains(e.Location));
                if (i >= 0)
                {
                    var widget = Control.FromHandle(handles[i]) as DeskWindow;
                    if (widget != null) PickedRadius = widget.CornerRadius; else PickedWindow = handles[i];
                    PickedShadow = (ModifierKeys & Keys.Alt) == 0;
                }
                else PickedDesktop = true;
                Capture();
                return;
            }
            if (was == Drag.New)
            {
                if (sel.Width <= 2 || sel.Height <= 2) Select(Rectangle.Empty);
                else if (!Adjust) { Capture(); return; }
                else held = true;
            }
            BuildChips();
            Invalidate();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Escape) { Close(); return true; }
            if (windows) return base.ProcessCmdKey(ref msg, keyData);
            if (k == Keys.Return) { Capture(); return true; }
            if (k == Keys.Space) { space = true; return true; }
            if (!sel.IsEmpty && (k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down))
            {
                int step = (keyData & Keys.Control) != 0 ? 10 : 1;
                int dx = k == Keys.Left ? -step : k == Keys.Right ? step : 0, dy = k == Keys.Up ? -step : k == Keys.Down ? step : 0;
                held = true;
                Rectangle r = sel;
                if ((keyData & Keys.Shift) != 0)
                {
                    r.Width = Math.Max(3, r.Width + dx); r.Height = Math.Max(3, r.Height + dy);
                    if (ratio > 0) { if (dx != 0) r.Height = Math.Max(3, (int)Math.Round(r.Width / ratio)); else r.Width = Math.Max(3, (int)Math.Round(r.Height * ratio)); }
                    else preset = "";
                }
                else r.Offset(dx, dy);
                Select(Fit(r));
                BuildChips(); Invalidate();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyUp(KeyEventArgs e) { base.OnKeyUp(e); if (e.KeyCode == Keys.Space) space = false; }

        // ---------- drawing ----------

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(dimmed, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
            Rectangle clear = Rectangle.Intersect(sel, e.ClipRectangle);
            if (!clear.IsEmpty) g.DrawImage(shot, clear, clear, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            if (!sel.IsEmpty)
                using (var pen = new Pen(windows ? Color.FromArgb(10, 132, 255) : Color.White, windows ? 3f : 1f))
                    g.DrawRectangle(pen, windows ? sel : new Rectangle(sel.X - 1, sel.Y - 1, sel.Width + 1, sel.Height + 1));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Typography.Prepare(g);

            if (font == null) font = FontAt(mainScale);
            labelRect = Rectangle.Empty;
            if (!windows)
            {
                if (!sel.IsEmpty)
                {
                    float s = ScaleAt(sel); // the readout follows the monitor the selection is on
                    labelRect = Label(sel, (int)(104 * s), (int)(24 * s));
                    Pill(g, labelRect, sel.Width + " \u00D7 " + sel.Height, false, FontAt(s));
                }
                else if (drag == Drag.None && !chipArea.Contains(mouse))
                {
                    float s = ScaleAt(new Rectangle(mouse, new Size(1, 1)));
                    int w = (int)(96 * s), h = (int)(24 * s);
                    labelRect = new Rectangle(Math.Min(mouse.X + (int)(14 * s), All.Width - w - 4), Math.Min(mouse.Y + (int)(16 * s), All.Height - h - 4), w, h);
                    Pill(g, labelRect, (mouse.X + screenArea.X) + ", " + (mouse.Y + screenArea.Y), false, FontAt(s));
                }
                if (held && !sel.IsEmpty && drag != Drag.New)
                {
                    int d = Px(8);
                    using (var ring = new Pen(Color.FromArgb(10, 132, 255), 1.4f * mainScale))
                        foreach (Point h in Handles())
                        {
                            g.FillEllipse(Brushes.White, h.X - d / 2, h.Y - d / 2, d, d);
                            g.DrawEllipse(ring, h.X - d / 2, h.Y - d / 2, d, d);
                        }
                }
            }

            if (drag != Drag.None && !windows) return; // hint and chips step aside while dragging
            Rectangle main = Main;
            string tip = windows ? "Click a window  \u00B7  Alt-click: no shadow  \u00B7  Esc cancels" : held ? "Return captures  \u00B7  drag to move or resize  \u00B7  arrows nudge  \u00B7  Esc cancels"
                : Adjust ? "Drag to select, then Return  \u00B7  Esc cancels" : "Drag to select, release to capture  \u00B7  Esc cancels";
            int tw = (int)g.MeasureString(tip, font).Width + Px(28);
            Pill(g, new Rectangle(main.Left + (main.Width - tw) / 2, main.Bottom - Px(188), tw, Px(26)), tip, false, font);
            if (!windows)
                foreach (ChipBox c in chips) Pill(g, c.R, c.Text, c.Lit, font);
        }

        void Pill(Graphics g, Rectangle r, string text, bool lit, Font f)
        {
            using (var path = Layered.RoundedRect(r, r.Height / 2f))
            using (var b = new SolidBrush(lit ? Color.FromArgb(10, 132, 255) : Color.FromArgb(225, 20, 20, 22)))
                g.FillPath(b, path);
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(text, f, Brushes.White, r, sf);
        }

        protected override void Dispose(bool disposing) { if (disposing) dimmed.Dispose(); base.Dispose(disposing); }
    }
}
