// macOS-style menu bar along the top of the screen, with working dropdown menus.
// The logo, File, Edit, View and Window menus act on the app that was in front when the menu opened.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class MenuEntry
    {
        public string Text;
        public string Shortcut;
        public Action Action;
        public bool Separator;
        public bool Disabled;
        public bool Checked;
        public Color? Dot; // colour swatch drawn at the right edge

        public static MenuEntry Sep() { return new MenuEntry { Separator = true }; }

        public static MenuEntry Item(string text, string shortcut, Action action)
        {
            return new MenuEntry { Text = text, Shortcut = shortcut, Action = action, Disabled = action == null };
        }
    }

    // The frosted dropdown. Never takes focus, so the app underneath keeps receiving the menu's keystrokes.
    sealed partial class MenuPopup : Form
    {
        static readonly StringFormat MenuLeft = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        static readonly StringFormat MenuRight = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap };
        const int ItemHeight = 24, SepHeight = 9, PadY = 6, PadX = 14, Radius = 10;

        readonly List<MenuEntry> entries;
        readonly Action closed;
        readonly Rectangle[] rows;
        readonly Timer timer = new Timer();
        readonly Font font = Typography.Text(9.75f);
        readonly int barHeight;
        Surface surface;
        Bitmap backdrop;
        public bool launchpadGlass; // dock menu: Launchpad-style glass (set before the window is shown)
        int hover = -1;
        bool wasDown;
        int blurDivisor;

        // Blurred snapshot of the desktop behind the menu, taken at its FINAL position (callers move it after
        // construction) and before it becomes visible.
        void CaptureBackdrop()
        {
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            try
            {
                // Capture a margin around the menu so the blur has real neighbours at the edges (like Launchpad's
                // full-screen capture), then crop back to the menu.
                Rectangle vs = SystemInformation.VirtualScreen;
                Rectangle cap = Rectangle.Intersect(Rectangle.Inflate(Bounds, 64, 64), vs);
                using (var shot = new Bitmap(cap.Width, cap.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    using (Graphics sg = Graphics.FromImage(shot)) sg.CopyFromScreen(cap.Location, Point.Empty, cap.Size);
                    using (Bitmap big = GlassPanel.BlurBitmap(shot, blurDivisor))
                    {
                        var crop = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        using (Graphics cg = Graphics.FromImage(crop)) cg.DrawImage(big, new Rectangle(0, 0, Width, Height), new Rectangle(Left - cap.Left, Top - cap.Top, Width, Height), GraphicsUnit.Pixel);
                        backdrop = crop;
                    }
                }
            }
            catch { backdrop = null; }
        }

        // Open/close: see PopAnim (switched off, a plain 120/80 ms fade of the window opacity).
        readonly FrameClock clock = new FrameClock();
        double animT, closeFrom = 1, shown; // ms of animation played; 0..1 how far open the menu is
        bool closing, started;
        Action picked; // the clicked item's action, run once the menu has faded out
        Point anchor;
        readonly int bottomLimit;
        Rectangle box;                      // where the open menu sits: the window is taller while it slides
        Surface sliding;
        PanelPerf perf = PanelPerf.Begin("menu open");

        public MenuPopup(List<MenuEntry> entries, Point anchor, int barHeight, Action closed, int blurDivisor = 20, int bottomLimit = int.MaxValue)
        {
            this.entries = entries;
            this.closed = closed;
            this.barHeight = barHeight;
            this.anchor = anchor;
            if (barHeight > 0) bottomLimit = Math.Min(bottomLimit, DockForm.ClearBottom(Screen.FromPoint(anchor))); // menus from the bar end above the dock
            this.bottomLimit = bottomLimit;
            PopAnim.Touch();

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;

            float textW = 0, shortcutW = 0;
            int extra = (entries.Any(x => x.Icon != null) ? 4 : 0) + (entries.Any(x => x.Sub != null) ? 18 : 0);
            using (var probe = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(probe))
            {
                foreach (MenuEntry e in entries.Where(x => !x.Separator))
                {
                    textW = Math.Max(textW, g.MeasureString(e.Text, font).Width);
                    if (!string.IsNullOrEmpty(e.Shortcut)) shortcutW = Math.Max(shortcutW, g.MeasureString(e.Shortcut, font).Width);
                }
            }

            int width = Math.Max(210, (int)Math.Ceiling(PadX * 2 + 20 + extra + textW + (shortcutW > 0 ? 28 + shortcutW : 0)));
            rows = new Rectangle[entries.Count];
            int y = PadY;
            for (int i = 0; i < entries.Count; i++)
            {
                int h = entries[i].Separator ? SepHeight : ItemHeight;
                rows[i] = new Rectangle(0, y, width, h);
                y += h;
            }
            int height = y + PadY;

            Rectangle area = Screen.FromPoint(anchor).Bounds;
            int left = Math.Max(area.Left + 4, Math.Min(anchor.X, area.Right - width - 4));
            // Keep the whole menu above the screen edge (and above the dock when given): flip upward, else shift.
            int top = anchor.Y;
            int limit = Math.Min(area.Bottom - 4, bottomLimit);
            if (top + height > limit)
            {
                int up = anchor.Y - height - 4;
                top = (up >= area.Top + 4 && up + height <= limit) ? up : Math.Max(area.Top + 4, limit - height);
            }
            Bounds = new Rectangle(left, top, width, height);

            this.blurDivisor = blurDivisor;

            timer.Interval = 16;
            timer.Tick += (s, e) => Poll();
            timer.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; // layered, tool window, no-activate
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            box = Bounds;
            if (!LiveBlur.On) CaptureBackdrop();
            if (vsync == null) vsync = new VsyncDriver(this, AnimateFade);
            Redraw();
            vsync.Wake(); // animate at the display's refresh rate
        }

        VsyncDriver vsync;

        // Animates the menu out, then closes it. Picking an item still closes at once.
        internal void Dismiss()
        {
            if (closing || IsDisposed || !IsHandleCreated || vsync == null) return;
            closing = true;
            if (child != null) child.Dismiss();
            perf = PanelPerf.Begin("menu close");
            closeFrom = shown; animT = 0; started = true;
            clock.Reset();
            vsync.Wake();
        }

        // Hands the drawn menu to Windows, zoomed and slid while it is on its way in or out.
        void Push()
        {
            byte opacity = (byte)Math.Round(255 * shown);
            var whole = new RectangleF(0.5f, 0.5f, box.Width - 1.5f, box.Height - 1.5f);
            // One window geometry for the whole animation (the menu plus slide room): moving the window and re-placing the
            // blur on landing showed as a jump, because the compositor applies the blur's change a frame later.
            int pad = (int)Math.Ceiling(PopAnim.Slide) + 1;
            if (sliding == null) sliding = new Surface(box.Width, box.Height + pad);
            bool up = box.Y + box.Height / 2 < anchor.Y; // flipped above its anchor (dock menus): slides up from below
            int top = up ? 0 : pad;                      // the open menu's place inside the window
            bool moving = shown < 0.999 && PopAnim.On;
            float a = (float)shown, lift = moving ? PopAnim.Slide * (1 - a) : 0, scale = moving ? PopAnim.Scale(a, closing) : 1;
            float ox = Math.Max(0, Math.Min(box.Width, anchor.X - box.X));
            if (moving) sliding.ScaleFrom(surface.Bitmap, scale, ox, up ? box.Height : 0, up ? -lift : lift - pad);
            else
            {
                sliding.Clear(new Rectangle(0, 0, sliding.Width, sliding.Height));
                sliding.Copy(rowFx == null ? surface : rowFx.Compose(surface, 1), new Point(0, top), new Rectangle(0, top, box.Width, box.Height)); // with the pointer's light and press
            }
            whole.Offset(0, top);
            LiveBlur.Set(this, new GlassShape(whole, Radius));
            LiveBlur.Transform(this, scale, ox, up ? box.Height : pad, up ? lift : -lift);
            sliding.Present(Handle, box.X, box.Y - top, opacity);
        }

        Point CursorInMenu()
        {
            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            return new Point(p.X - box.X, p.Y - box.Y);
        }

        // Rows react to the pointer like the desktop widgets.
        PressFx rowFx;
        PressFx RowFx { get { return rowFx ?? (rowFx = new PressFx(this, p => RowArea(p), () => { if (!closing && shown >= 0.999) Push(); }) { AlwaysHand = true, Radii = r => 5 }); } }

        RectangleF? RowArea(PointF p)
        {
            int i = closing ? -1 : RowAt(Point.Round(p));
            if (i < 0 || entries[i].Separator || entries[i].Disabled) return null;
            return new RectangleF(6, rows[i].Top, box.Width - 12, rows[i].Height);
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); RowFx.Move(CursorInMenu()); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) RowFx.Down(CursorInMenu()); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (rowFx != null) rowFx.Leave(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (rowFx != null) rowFx.Up();
            if (e.Button != MouseButtons.Left || closing) return;

            int index = RowAt(CursorInMenu());
            if (index < 0 || entries[index].Separator || entries[index].Disabled) return;

            if (entries[index].Sub != null) { OpenSubmenu(index); return; }
            Action action = entries[index].Action;
            Root.picked = action; // run after the fade: a slow action (Settings) would freeze the menu half way
            Root.Dismiss(); // fades out like every other close, instead of cutting the glass away
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            vsync.Dispose();
            if (child != null) { MenuPopup open = child; child = null; open.Close(); }
            base.OnFormClosed(e);
            MemTrim.Soon(400);
            if (closed != null) closed();
            Action run = picked; picked = null;
            if (run != null) System.Threading.SynchronizationContext.Current.Post(_ => { try { run(); } catch (Exception ex) { Program.Log("Menu action failed: " + ex); } }, null);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                if (rowFx != null) rowFx.Dispose();
                if (surface != null) surface.Dispose();
                if (sliding != null) sliding.Dispose();
                if (backdrop != null) backdrop.Dispose();
            }
            base.Dispose(disposing);
        }

        int RowAt(Point p)
        {
            for (int i = 0; i < rows.Length; i++)
                if (rows[i].Contains(p)) return i;
            return -1;
        }

        // Tracks hover and closes the menu on a click outside it. Clicks on the bar are left to the bar.
        void Poll()
        {
            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            Point screen = new Point(p.X, p.Y);

            bool inChild = child != null && child.Covers(screen);
            int index = !inChild && box.Contains(screen) ? RowAt(CursorInMenu()) : -1;
            if (index >= 0 && (entries[index].Separator || entries[index].Disabled)) index = -1;
            if (index != hover)
            {
                hover = index;
                Redraw();
            }
            if (inChild) pendingRow = childRow;
            else if (!closing) TrackSubmenu(index);
            if (parentMenu != null) return; // the root closes the chain

            bool down = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Win32.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (down && !wasDown && !Covers(screen) && screen.Y >= barHeight) Dismiss();
            wasDown = down;
            if ((Win32.GetAsyncKeyState(0x1B) & 0x8000) != 0) Dismiss(); // Esc
        }

        // One animation step per display refresh; the driver goes back to sleep once the menu has landed.
        void AnimateFade()
        {
            if (IsDisposed || !IsHandleCreated) return;
            double dt = clock.Next();
            if (started) animT += vsync.Frame(dt) * 1000; else { started = true; animT = vsync.Dt * 1000; } // the first frame is already visible
            PopAnim.Touch();
            double length = Motion.Reduced ? 0 : PopAnim.On ? (closing ? PopAnim.CloseMs : PopAnim.OpenMs) : (closing ? 80 : 120);
            double t = length <= 0 ? 1 : Math.Min(1, animT / length);
            shown = closing ? closeFrom * (1 - t) : 1 - Math.Pow(1 - t, 3);
            if (closing && t >= 1)
            {
                if (perf != null) { perf.End(vsync.Dt); perf = null; }
                vsync.Sleep();
                shown = 0; if (surface != null) Push(); // land fully transparent (glass hidden too) so the last visible frame isn't cut away
                Close();
                return;
            }
            long perfAt = perf == null ? 0 : Stopwatch.GetTimestamp();
            if (surface != null) Push();
            if (perf != null && shown > 0.001) perf.Frame(perfAt);
            if (perf != null && t >= 1 && !closing) { perf.End(vsync.Dt); perf = null; }
            if (t >= 1) vsync.Sleep();
        }

        // Everything the optional readouts show, so the bar repaints when a value or one of their settings changes.
        static string ExtraStatsKey()
        {
            bool d = SetCfg.GetBool("stats-disk", false), n = SetCfg.GetBool("stats-net", false), t = SetCfg.GetBool("stats-temp", false), w = SetCfg.GetBool("stats-weather", false);
            string ord = (SetCfg.Get("bar-order") ?? "") + "/" + SetCfg.Get("bar-spacing") + "/" + SetCfg.Get("bar-hidden");
            if (!d && !n && !t && !w) return ord;
            return ord + "|" + string.Join(",", d ? SystemInfo.DiskPct.ToString() : "", n ? SystemInfo.Speed(SystemInfo.NetDownBps) + SystemInfo.Speed(SystemInfo.NetUpBps) + SetCfg.Get("stats-net-mode") + SetCfg.GetBool("stats-net-arrows", true) : "", t ? SystemInfo.TempC.ToString() : "", w ? SystemInfo.Weather : "");
        }

        void Redraw()
        {
            if (!IsHandleCreated) return;
            if (surface == null) surface = new Surface(box.Width, box.Height);

            bool light = Theme.Light; // white in light mode, dark grey in dark mode
            Color fill = light ? Color.FromArgb(backdrop != null ? 150 : 255, 250, 250, 253) : Color.FromArgb(backdrop != null ? 150 : 255, 34, 36, 44); // translucent over the blurred snapshot
            Color border = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255);
            Color text = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 244);
            Color muted = light ? Color.FromArgb(120, 60, 60, 67) : Color.FromArgb(150, 235, 235, 245);
            Color separator = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(46, 255, 255, 255);
            Color highlight = light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(66, 255, 255, 255); // translucent, no blue

            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);

                GlassPanel.DrawLaunchpadGlass(g, new Rectangle(0, 0, box.Width - 1, box.Height - 1), Radius, backdrop, Point.Empty, !GlassRim.On);
                // Menus get a soft rim (owner's pick): the glass rim once at low strength, plus a faint dark hairline in light mode.
                if (GlassRim.On)
                {
                    var edge = new RectangleF(0.5f, 0.5f, box.Width - 2f, box.Height - 2f);
                    if (light)
                        using (GraphicsPath ep = Layered.RoundedRect(edge, Radius))
                        using (var pen = new Pen(Color.FromArgb(20, 0, 0, 0))) g.DrawPath(pen, ep);
                    GlassRim.Draw(g, edge, Radius, 1f, false, null, GlassRim.Soft);
                }

                StringFormat left = MenuLeft;
                StringFormat right = MenuRight;

                for (int i = 0; i < entries.Count; i++)
                {
                    MenuEntry e = entries[i];
                    Rectangle row = rows[i];

                    if (e.Separator)
                    {
                        using (var pen = new Pen(separator))
                            g.DrawLine(pen, PadX, row.Top + row.Height / 2, box.Width - PadX, row.Top + row.Height / 2);
                        continue;
                    }

                    bool hot = i == hover || (i == childRow && hover < 0);
                    if (hot)
                    {
                        var hl = new RectangleF(6, row.Top, box.Width - 12, row.Height);
                        using (GraphicsPath hp = Layered.RoundedRect(hl, 5))
                        using (var b = new SolidBrush(highlight))
                            g.FillPath(b, hp);
                    }

                    Color main = hot ? (light ? text : Color.White) : (e.Disabled ? muted : text);
                    Color sub = hot ? (light ? muted : Color.FromArgb(210, 255, 255, 255)) : muted;
                    using (var mb = new SolidBrush(main))
                    using (var sb = new SolidBrush(sub))
                    {
                        if (e.Checked) g.DrawStringAA("✓", font, mb, new RectangleF(PadX - 4, row.Top, 18, row.Height), left);
                        else if (e.Icon != null) MenuGlyphs.Draw(g, e.Icon, PadX + 5, row.Top + row.Height / 2f, 0.78f, main);
                        int tx = PadX + (e.Icon != null ? 22 : 18);
                        g.DrawStringAA(e.Text, font, mb, new RectangleF(tx, row.Top, box.Width - PadX - tx, row.Height), left);
                        if (e.Sub != null) MenuGlyphs.Draw(g, "chevron", box.Width - PadX - 2, row.Top + row.Height / 2f, 0.8f, sub);
                        if (!string.IsNullOrEmpty(e.Shortcut))
                            g.DrawStringAA(e.Shortcut, font, sb, new RectangleF(PadX, row.Top, box.Width - PadX * 2, row.Height), right);
                        if (e.Dot.HasValue)
                        {
                            float d = 12, dx = box.Width - PadX - d + 2, dy = row.Top + (row.Height - d) / 2;
                            using (var db = new SolidBrush(e.Dot.Value)) g.FillEllipse(db, dx, dy, d, d);
                            using (var dp = new Pen(Color.FromArgb(70, 128, 128, 128))) g.DrawEllipse(dp, dx, dy, d, d);
                        }
                    }
                }
            }
            Push();
        }
    }

    sealed partial class TopBar : Form
    {
        static readonly StringFormat BarFormat = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
        static readonly StringFormat BarCentered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        // Padding (Settings > Menu bar): @bar-pad-x / @bar-pad-y are pixels added to the built-in layout; 0 = the default look.
        public const int BaseHeight = 30; // the layout the items are drawn in, centred in the bar
        public const int MinPadX = -4, MaxPadX = 10, MinPadY = -2, MaxPadY = 7;
        static int ReadPad(string key, int lo, int hi) { int v; int.TryParse(SetCfg.Get(key), out v); return Math.Max(lo, Math.Min(hi, v)); }
        internal static int PadX = ReadPad("bar-pad-x", MinPadX, MaxPadX), PadY = ReadPad("bar-pad-y", MinPadY, MaxPadY);
        public static int BarHeight { get { return BaseHeight + 2 * PadY; } }
        internal static void PadNow()
        {
            PadX = ReadPad("bar-pad-x", MinPadX, MaxPadX); PadY = ReadPad("bar-pad-y", MinPadY, MaxPadY);
            var b = Application.OpenForms.OfType<TopBar>().FirstOrDefault();
            if (b != null) b.BeginInvoke(new Action(b.ApplyPadding));
        }
        void ApplyPadding()
        {
            ClosePanel(); CloseMenu();
            if (Height != BarHeight)
            {
                Height = BarHeight;
                if (surface != null) { surface.Dispose(); surface = null; }
                if (appBarRegistered) ReRegisterScreenSpace();
                IslandForm.RefreshSize(); // the island stays centred in the bar
            }
            lastKey = null;
            Redraw();
        }
        // Screen space the bar reserves for maximized windows: the bar's height minus @bar-reserve-trim px (0-10), so a window can sit
        // flush under the bar when the default leaves a wallpaper strip.
        internal static int ReserveH { get { int t; int.TryParse(SetCfg.Get("bar-reserve-trim"), out t); return BarHeight - Math.Max(0, Math.Min(10, t)); } }
        const int LogoMenu = 0, AppMenu = 1;

        sealed class Hit
        {
            public RectangleF Rect;
            public Action Click;
            public Action RightClick;
            public Action DoubleClick;
            public string Block; // status item id (@bar-order / @bar-hidden)
        }

        readonly Timer timer = new Timer();
        readonly Font regular = Typography.Text(9.25f, Weight.Medium);
        readonly Font bold = Typography.Text(9.25f, Weight.Semibold);
        readonly Font small = Typography.Text(8.5f, Weight.Medium);
        readonly Font badgeFont = Typography.Text(6.5f, Weight.Semibold);
        readonly List<Hit> hits = new List<Hit>();
        readonly Dictionary<string, string> appNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly RectangleF[] titleRects = new RectangleF[7];
        readonly Dictionary<string, RectangleF> iconRects = new Dictionary<string, RectangleF>();
        readonly uint self;

        static int volumePercent;

        Surface surface;
        MenuPopup popup;
        GlassPanel panel;
        string panelId;
        int openMenu = -1;
        int hoverTitle = -1;
        int tick;
        string lastKey;

        IntPtr target = IntPtr.Zero;
        string targetExe;
        string appName = "Desktop";
        bool appBarRegistered;

        public event Action BellClicked;
        public event Action SearchClicked;
        public event Action PopupOpening; // a menu or status panel is about to open: the island closes

        public TopBar()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            using (Process me = Process.GetCurrentProcess()) self = (uint)me.Id;

            Rectangle screen = BarScreen().Bounds;
            Bounds = new Rectangle(screen.Left, screen.Top, screen.Width, BarHeight);

            InitVisibility();
            Theme.Refresh();
            SystemInfo.UpdateFast();
            SystemInfo.UpdateNet();

            Panels.Navigate += id => { if (BarLayout.Names.ContainsKey(id) || Panels.IsSub(id)) TogglePanel(id); };

            timer.Interval = 100;
            timer.Tick += (s, e) => Tick();
            timer.Start();
        }

        // Always (re)opens the panel, e.g. when files arrive from Explorer's right-click menu.
        public void OpenPanel(string id)
        {
            if (id == "close") { ClosePanel(); CloseMenu(); return; } // test hook: "@panel:close"
            if (id == "bell") { if (BellClicked != null) BellClicked(); return; } // test hooks: the bell and Search, which toggle
            if (id == "search") { if (SearchClicked != null) SearchClicked(); return; }
            if (id == "siri") { IslandForm.OpenSiri(); return; }
            if (id == "pcmanager") { OpenPcMenu(Width - 300); return; } // test hook: "@panel:pcmanager"
            if (id == "menu") { OpenMenu(0); return; } // test hook: "@panel:menu", the first menu bar menu
            if (panel == null || panelId != id) { TogglePanel(id); return; }
            ClosePanel();
            var t = new Timer { Interval = 450 };
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); if (panel == null || panelId != id) TogglePanel(id); };
            t.Start();
        }

        // Opens the panel under its status icon, or closes it if it is already open.
        internal void TogglePanel(string id)
        {
            bool same = panel != null && panelId == id;
            if (CcEditor.Active && id == "control") { CcEditor.Dismiss(null); return; }
            if (!GlassPanel.NextInstant) CcEditor.Close();
            ClosePanel();
            CloseMenu();
            if (same) return;
            if (PopupOpening != null) PopupOpening();

            RectangleF r = iconRects.ContainsKey(id) ? iconRects[id] : Panels.IsSub(id) && iconRects.ContainsKey("control") ? iconRects["control"] : new RectangleF(Width - 100, 0, 30, BarHeight);
            panelId = id;
            GlassPanel mine = null;
            mine = Panels.Create(id, new Point(Left + (int)(r.Left + r.Width / 2), Top + BarHeight), BarHeight, () =>
            {
                if (panel != mine) return; // an older panel finishing its fade must not forget the newer one
                panel = null;
                panelId = null;
            });
            panel = mine;
            panel.Show();
        }

        internal void ClosePanel()
        {
            GlassPanel old = panel;
            panel = null;
            panelId = null;
            if (old != null) old.BeginClose();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; // layered, tool window, no-activate
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        static readonly uint TaskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");

        // Explorer restarted: the strip's registration died with the old Explorer, so maximized windows would slide under
        // the bar. Register it again now and once more after Explorer settles.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)TaskbarCreatedMsg && IsHandleCreated)
            {
                BeginInvoke(new Action(ReRegisterScreenSpace));
                var again = new Timer { Interval = 2000 };
                again.Tick += (s, e) => { again.Stop(); again.Dispose(); ReRegisterScreenSpace(); };
                again.Start();
            }
            // WM_WINDOWPOSCHANGING: a click or a re-assert would lift the bar over the island until the island climbed back
            // (a 25-70 ms flash). A move to the top goes directly under the island instead.
            if (m.Msg == 0x46)
            {
                int atAfter = IntPtr.Size, atFlags = IntPtr.Size * 2 + 16; // WINDOWPOS.hwndInsertAfter, .flags
                IntPtr after = Marshal.ReadIntPtr(m.LParam, atAfter);
                if ((Marshal.ReadInt32(m.LParam, atFlags) & 0x4) == 0 && (after == IntPtr.Zero || after == new IntPtr(-1))) // not NOZORDER; HWND_TOP or HWND_TOPMOST
                {
                    IntPtr island = IslandSheet.Ceiling != IntPtr.Zero ? IslandSheet.Ceiling : IslandForm.BarCeiling; // Siri hangs over the bar
                    if (island != IntPtr.Zero) Marshal.WriteIntPtr(m.LParam, atAfter, island);
                }
            }
            base.WndProc(ref m);
        }

        internal static void ReserveNow() { var b = DockForm.Instance == null ? null : Application.OpenForms.OfType<TopBar>().FirstOrDefault(); if (b != null) b.BeginInvoke(new Action(b.ReRegisterScreenSpace)); }

        void ReRegisterScreenSpace()
        {
            appBarRegistered = false; // ABM_NEW again; harmless if the registration still exists
            ReserveScreenSpace();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ReserveScreenSpace();
            Redraw();
        }

        // The display the menu bar and island live on: @bar-monitor in dock.txt (a display device name), else the main display.
        internal static Screen BarScreen()
        {
            try
            {
                string want = SetCfg.Get("bar-monitor");
                if (!string.IsNullOrEmpty(want))
                    foreach (Screen sc in Screen.AllScreens) if (string.Equals(sc.DeviceName, want, StringComparison.OrdinalIgnoreCase)) return sc;
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return Screen.PrimaryScreen;
        }

        // Registers the bar as a screen-edge toolbar so maximized windows start below it.
        void ReserveScreenSpace()
        {
            if (barMode != BarMode.Always) return; // off or auto-hidden: windows get the whole screen
            try
            {
                Rectangle screen = BarScreen().Bounds;
                var data = new Win32.APPBARDATA();
                data.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
                data.hWnd = Handle;
                data.uCallbackMessage = Win32.RegisterWindowMessage("MacDockAppBar");
                Win32.SHAppBarMessage(0, ref data); // ABM_NEW

                data.uEdge = 1; // top
                data.rc = new Win32.RECT { Left = screen.Left, Top = screen.Top, Right = screen.Right, Bottom = screen.Top + ReserveH };
                Win32.SHAppBarMessage(2, ref data); // ABM_QUERYPOS
                data.rc.Bottom = data.rc.Top + ReserveH;
                Win32.SHAppBarMessage(3, ref data); // ABM_SETPOS
                appBarRegistered = true;
                DockClamp.BarBottom = screen.Top + ReserveH; DockClamp.Monitor = screen; DockClamp.Start(); // windows dragged up under the bar get slid back below it
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        void ReleaseScreenSpace()
        {
            if (!appBarRegistered) return;
            appBarRegistered = false;
            DockClamp.BarBottom = 0;
            var data = new Win32.APPBARDATA();
            data.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
            data.hWnd = Handle;
            Win32.SHAppBarMessage(1, ref data); // ABM_REMOVE
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                DisposeVisibility();
                if (popup != null) popup.Close();
                if (panel != null) panel.Close();
                ReleaseScreenSpace();
                if (surface != null) surface.Dispose();
            }
            base.Dispose(disposing);
        }

        // ---------- polling ----------

        // Spans the top of whichever display is the main one now (it can change: a laptop panel, an external monitor, a new
        // resolution), and moves the screen-edge reservation with it.
        internal void Reposition()
        {
            Rectangle screen = BarScreen().Bounds;
            var want = new Rectangle(screen.Left, screen.Top, screen.Width, BarHeight);
            if (Left == want.Left && Top == want.Top && Width == want.Width) return; // the height shrinks while sliding
            ReleaseScreenSpace();
            Bounds = want;
            ReserveScreenSpace();
            Redraw();
        }

        void Tick()
        {
            tick++;
            if (BarScreen().Bounds.Width != Width || BarScreen().Bounds.Left != Left) Reposition();

            SyncVisibility();
            // Step aside while a fullscreen app is in front (the dock does the same).
            if (FullscreenStep()) return;

            // While a panel, menu or Search is moving: no polling and no repaint between its frames (they cost 5-15 ms).
            bool moving = PopAnim.Busy;
            if (moving)
            {
                NativeMethods.POINT m;
                NativeMethods.GetCursorPos(out m);
                Point at = PointToClient(new Point(m.X, m.Y));
                if (popup != null && at.Y >= 0 && at.Y < BarHeight)
                    for (int i = 0; i < titleRects.Length; i++)
                        if (i != openMenu && titleRects[i].Contains(at.X, at.Y)) { hoverTitle = i; OpenMenu(i); break; } // sliding between menus stays instant
                tick--; // the polls due on this tick run on the next quiet one
                return;
            }

            if (tick % 600 == 0)
            {
                ThemeFade.Switch(Theme.Read());
            }
            if (tick % 5 == 0)
            {
                SystemInfo.UpdateFast();
                float volume = Audio.Volume;
                volumePercent = volume < 0 ? 0 : (int)Math.Round(volume * 100);
            }
            if (tick % 50 == 0) SystemInfo.UpdateNet();
            if (tick % 50 == 1) { PollBluetooth(); PollLinks(); }
            if (tick % 15 == 0) PollPrivacy();
            if (tick % 5 == 0) PollWeatherItem();
            if (tick % 5 == 0)
            {
                bool xd = SetCfg.GetBool("stats-disk", false), xn = SetCfg.GetBool("stats-net", false), xt = SetCfg.GetBool("stats-temp", false);
                if ((xd || xn || xt) && !PopAnim.Busy) SystemInfo.UpdateExtra(xd, xn, xt); // listing the network adapters takes ~40 ms
                if (SetCfg.GetBool("stats-weather", false)) SystemInfo.UpdateWeather();
            }
            UpdateForeground();

            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            Point local = PointToClient(new Point(p.X, p.Y));
            int hover = -1;
            if (local.Y >= 0 && local.Y < BarHeight)
            {
                for (int i = 0; i < titleRects.Length; i++)
                    if (titleRects[i].Contains(local.X, local.Y)) { hover = i; break; }
            }
            hoverTitle = hover;
            if (Visible) HoverPrivacy(local);
            if (popup != null && hover >= 0 && hover != openMenu) OpenMenu(hover); // slide between menus like macOS

            string key = string.Join("|", DateTime.Now.ToString("ddd d MMM h:mm tt"), appName, hoverTitle, openMenu,
                SystemInfo.Cpu, SystemInfo.Ram, SetCfg.GetBool("stats-cpu", true), SetCfg.GetBool("stats-ram", true), SystemInfo.BatteryPercent, SystemInfo.Charging, SystemInfo.OnAc,
                SystemInfo.Net, ScreenCapture.RecKey, ExtraStatsKey(), Feed.Unread, volumePercent, TrayIcons.BarOn ? TrayIcons.Cached.Count : -1, TrayIcons.Arrow, TrayIcons.Collapsible, TrayIcons.Collapsed, BtState, StatusKey(), PrivacyText(), weatherKey);
            if (key != lastKey && (Visible || barMode == BarMode.Always))
            {
                lastKey = key;
                Redraw();
            }
        }

        // Bluetooth status icon: 0 off (or no radio), 1 on, 2 a device is connected.
        internal static volatile int BtState = 1;
        int btPolling;

        void PollBluetooth()
        {
            if (System.Threading.Interlocked.Exchange(ref btPolling, 1) == 1) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    bool on = DeviceFeed.RadioOn("Bluetooth") == true;
                    BtState = !on ? 0 : BtClassic.Paired().Any(d => d.Connected) || DeviceFeed.ConnectedBluetooth().Count > 0 ? 2 : 1;
                }
                finally { btPolling = 0; }
            });
        }

        void UpdateForeground()
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == target) return;

            uint pid;
            NativeMethods.GetWindowThreadProcessId(fg, out pid);
            if (pid == self) return; // our own menus, island and search

            var cls = new System.Text.StringBuilder(64);
            NativeMethods.GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd")
            {
                target = IntPtr.Zero;
                targetExe = null;
                appName = "Desktop";
                return;
            }

            target = fg;
            targetExe = DockForm.ProcessPath(pid);
            appName = FriendlyName(targetExe);
        }

        string FriendlyName(string exe)
        {
            if (exe == null) return "App";
            string name;
            if (appNames.TryGetValue(exe, out name)) return name;

            name = AppInfo.Description(exe); // null until read in the background
            bool pending = name == null;
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(exe);
            name = name.Trim();
            if (name.Length > 28) name = name.Substring(0, 27) + "…";
            if (!pending) appNames[exe] = name;
            return name;
        }

        // ---------- drawing ----------

        // Everything the optional readouts show, so the bar repaints when a value or one of their settings changes.
        static string ExtraStatsKey()
        {
            bool d = SetCfg.GetBool("stats-disk", false), n = SetCfg.GetBool("stats-net", false), t = SetCfg.GetBool("stats-temp", false), w = SetCfg.GetBool("stats-weather", false);
            string ord = (SetCfg.Get("bar-order") ?? "") + "/" + SetCfg.Get("bar-spacing") + "/" + SetCfg.Get("bar-hidden") + "/" + BlurStyle.Native + "/" + PadX + "," + PadY;
            if (!d && !n && !t && !w) return ord;
            return ord + "|" + string.Join(",", d ? SystemInfo.DiskPct.ToString() : "", n ? SystemInfo.Speed(SystemInfo.NetDownBps) + SystemInfo.Speed(SystemInfo.NetUpBps) + SetCfg.Get("stats-net-mode") + SetCfg.GetBool("stats-net-arrows", true) : "", t ? SystemInfo.TempC.ToString() : "", w ? SystemInfo.Weather : "");
        }

        internal void Redraw()
        {
            if (!IsHandleCreated || Width <= 0) return;
            if (surface == null || surface.Width != Width)
            {
                if (surface != null) surface.Dispose();
                surface = new Surface(Width, BarHeight);
            }

            hits.Clear();
            iconRects.Clear(); // a removed item must not keep its old position
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                DrawBar(g);
            }
            Present(); // nothing while slid away; the hit rects above stay current for panels opened by gesture
        }

        void DrawBar(Graphics g)
        {
            // Glass strip: the same cool tint as the dock and panels, slightly denser at the top so the text stays
            // readable on bright wallpapers, with a faint hairline along the bottom edge.
            using (var bg = new LinearGradientBrush(new Rectangle(0, 0, Width, BarHeight), Color.FromArgb(100, 40, 48, 62), Color.FromArgb(80, 40, 48, 62), LinearGradientMode.Vertical))
                g.FillRectangle(bg, 0, 0, Width, BarHeight);
            using (var line = new Pen(Color.FromArgb(24, 255, 255, 255)))
                g.DrawLine(line, 0, BarHeight - 1, Width, BarHeight - 1);

            var white = new SolidBrush(Color.FromArgb(240, 255, 255, 255));
            var dim = new SolidBrush(Color.FromArgb(190, 255, 255, 255));
            StringFormat format = BarFormat; // shared: one per redraw (every clock tick and hover) was never disposed

            // Items are laid out in the 30 px design and moved to the middle of the bar; hit rects span its whole height.
            int dy = PadY, px = PadX;
            g.TranslateTransform(0, dy);

            // Left: logo + menu titles.
            string[] names = { null, appName, "File", "Edit", "View", "Window", "Help" };
            float x = 10 + px;
            for (int i = 0; i < names.Length; i++)
            {
                float w = i == LogoMenu ? 18 + px : (float)Math.Round(g.MeasureString(names[i], i == AppMenu ? bold : regular, 1000, StringFormat.GenericTypographic).Width + 18 + px);
                titleRects[i] = new RectangleF(x, 3, w, BarHeight - 7);

                if (i == hoverTitle || i == openMenu)
                {
                    using (GraphicsPath hp = Layered.RoundedRect(new RectangleF(x, 3 - dy, w, BarHeight - 7), 6))
                    using (var hb = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
                        g.FillPath(hb, hp);
                }

                if (i == LogoMenu) DrawWindowsLogo(g, x + 2 + px / 2f, 8, 14, white);
                else g.DrawStringAA(names[i], i == AppMenu ? bold : regular, white,
                    new RectangleF(x + 9 + px / 2f, 0, w, BaseHeight - 1), format);
                x += w + 2;
            }

            // Right: laid out from the edge inward, like the macOS menu extras.
            float right = Width - 14 - px;

            StringFormat centered = BarCentered;
            // The right side is a set of blocks laid out from the edge inward, in the order saved as @bar-order (Settings > Menu bar).
            var blocks = new Dictionary<string, Action>();
            blocks["clock"] = () =>
            {
            string clock = DateTime.Now.ToString("ddd d MMM  h:mm tt");
            float clockW = Typography.MeasureTabular(g, clock, regular);
            right -= clockW;
            Typography.DrawTabular(g, clock, regular, white, right, 0, BaseHeight - 1);
            float dateW = Typography.MeasureTabular(g, DateTime.Now.ToString("ddd d MMM  "), regular);
            Action openDate = () =>
            {
                if (!ClockOpensWindows) { TogglePanel("clock"); return; }
                // Windows may already have closed the flyout on mouse-down; don't reopen it in that case.
                if (clockWasOpen || (DateTime.UtcNow - clockClosedAt).TotalMilliseconds < 400) { clockWasOpen = false; return; }
                WinUtil.Combo(WinUtil.VK_LWIN, (byte)'N');
            };
            AddHit("clock", right - 6, dateW + 6, openDate);
            // The time has its own click: the world clock (or the calendar, as chosen in Settings).
            AddHit("worldclock", right + dateW, clockW - dateW + 6, () => { if (ClockCities.TimeOpens == "calendar") openDate(); else TogglePanel("worldclock"); });
            right -= 12;
            };
            blocks["profile"] = () =>
            {
            // Profile avatar.
            right -= 18;
            var avatar = new RectangleF(right, 6, 18, 18);

            if (!avatarHooked) { avatarHooked = true; Avatars.Changed += () => { try { BeginInvoke((MethodInvoker)Redraw); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }; }
            Avatars.Draw(g, avatar);
            AddHit("profile", right - 5, 28, () => TogglePanel("profile"));
            right -= 12;
            };
            blocks["bell"] = () =>
            {
            // Notification bell with an unread badge.
            right -= 15;
            DrawBell(g, right, 8, white);
            if (Feed.Unread > 0)
            {
                string count = Feed.Unread > 9 ? "9+" : Feed.Unread.ToString();
                var badge = new RectangleF(right + 8, 3, 10, 10);
                using (var red = new SolidBrush(Color.FromArgb(255, 69, 58)))
                    g.FillEllipse(red, badge);
                g.DrawStringAA(count, badgeFont, Brushes.White, new RectangleF(badge.X - 2, badge.Y, badge.Width + 4, badge.Height + 1), centered);
            }
            AddHit("bell", right - 6, 27, () => { ClosePanel(); if (BellClicked != null) BellClicked(); });
            right -= 12;
            };
            blocks["screenshot"] = () =>
            {
            if (ScreenCapture.BarShot)
            {
                right -= 16;
                using (var pen = new Pen(Color.FromArgb(240, 255, 255, 255), 1.5f))
                {
                    g.DrawRectangle(pen, right, 11, 16, 11);
                    g.DrawRectangle(pen, right + 5, 8, 6, 3);
                    g.DrawEllipse(pen, right + 5, 13, 6, 6);
                }
                AddHit("screenshot", right - 6, 28, () => { ClosePanel(); ScreenCapture.Screenshot(); });
                right -= 12;
            }
            };
            blocks["record"] = () =>
            {
            if (ScreenCapture.Recording) DrawRecordingItem(g, ref right);
            else if (ScreenCapture.BarRec)
            {
                right -= 16;
                using (var pen = new Pen(Color.FromArgb(240, 255, 255, 255), 1.5f))
                using (var red = new SolidBrush(Color.FromArgb(255, 69, 58)))
                {
                    g.DrawEllipse(pen, right, 7, 14, 14);
                    g.FillEllipse(red, right + 3.5f, 10.5f, 7, 7);
                }
                AddHit("screenrecord", right - 6, 26, () => { ClosePanel(); ScreenCapture.ToggleRecord(); });
                right -= 12;
            }
            };
            blocks["control"] = () =>
            {
            // Control Center.
            right -= 16;
            DrawControlCenter(g, right, 8);
            AddHit("control", right - 6, 28, () => TogglePanel("control"));
            right -= 12;
            DrawCcPlus(g, ref right);
            };
            blocks["privacy"] = () => DrawPrivacy(g, ref right);
            foreach (string each in AppSurfaces.BarIds) { string app = each; blocks[app] = () => DrawAppItem(g, app, ref right); }
            blocks["ccbar"] = () => DrawCcBar(g, ref right);
            blocks["search"] = () =>
            {
            // Search (opens Spotlight).
            right -= 14;
            DrawMagnifier(g, right, 8);
            AddHit("search", right - 6, 26, () => { ClosePanel(); if (SearchClicked != null) SearchClicked(); });
            right -= 12;
            };
            blocks["pcmanager"] = () =>
            {
            if (!PCManagerApp.Enabled) return;
            right -= 15;
            DrawPcGauge(g, right + 7.5f, BaseHeight / 2f);
            AddHit("pcmanager", right - 5, 25, () => OpenPcMenu((int)(Cursor.Position.X - Left) - 12));
            right -= 12;
            };
            blocks["siri"] = () =>
            {
            if (!SetCfg.GetBool("island-siri", true)) return;
            right -= 15;
            SiriOrb.Draw(g, right + 7.5f, BaseHeight / 2f, 15, 1.3, 0, 255);
            AddHit("siri", right - 5, 25, () => { ClosePanel(); IslandForm.OpenSiri(); });
            right -= 12;
            };
            blocks["dictation"] = () =>
            {
            if (!Dictation.On) return;
            right -= 14;
            if (Dictation.Listening)
                using (var lit = new SolidBrush(Color.FromArgb(255, 175, 82, 222)))
                    g.FillEllipse(lit, right - 4, BaseHeight / 2f - 11, 22, 22);
            CcGlyphs.Draw(g, "dictation", right + 7, BaseHeight / 2f, 0.74f, Color.FromArgb(240, 255, 255, 255));
            AddHit("dictation", right - 6, 26, () => { ClosePanel(); Dictation.FromTile(); });
            right -= 12;
            };
            blocks["battery"] = () =>
            {
            if (SystemInfo.HasBattery)
            {
                string pct = SystemInfo.BatteryPercent + "%";
                float edge = right;
                right -= 26;
                DrawBattery(g, right);
                if (BatteryPercentShown) // percentage to the left of the glyph, as on macOS
                {
                    right -= 5 + Typography.MeasureTabular(g, pct, small);
                    Typography.DrawTabular(g, pct, small, white, right, 0, BaseHeight - 1);
                }
                AddHit("battery", right - 6, edge - right + 12, () => TogglePanel("battery"));
                right -= 12;
            }
            };
            blocks["wifi"] = () =>
            {
            float edge = right;
            right -= 18;
            DrawNetwork(g, right);
            if (vpnOn) { right -= 32; DrawVpn(g, right); }
            AddHit("wifi", right - 5, edge - right + 10, () => TogglePanel("wifi"));
            right -= 11;
            };
            blocks["sound"] = () =>
            {
            right -= 18;
            DrawVolume(g, right);
            AddHit("sound", right - 5, 28, () => TogglePanel("sound"));
            right -= 11;
            };
            blocks["bluetooth"] = () =>
            {
            right -= 12;
            DrawBluetooth(g, right);
            AddHit("bluetooth", right - 6, 24, () => TogglePanel("bluetooth"));
            right -= 18;
            };
            blocks["weather"] = () => DrawWeatherItem(g, ref right, white);
            // CPU, memory etc. are one item; network speed is its own, so it can be moved or removed separately.
            Action<string, List<string>> readouts = (id, parts) =>
            {
            if (parts.Count == 0) return;
            // Orange above 80%, red above 90% (CPU and RAM), like MyDockFinder's monitoring hints.
            float total = 0; var ws = new float[parts.Count];
            var pf = new Font[parts.Count];
            for (int pi = 0; pi < parts.Count; pi++) { pf[pi] = Typography.FontFor(regular, parts[pi]); ws[pi] = Typography.MeasureTabular(g, parts[pi], pf[pi]); total += ws[pi] + (pi > 0 ? 14 : 0); }
            right -= total;
            float sx = right;
            for (int pi = 0; pi < parts.Count; pi++)
            {
                if (pi > 0) sx += 14;
                int pc = 0; if (parts[pi].StartsWith("CPU ") || parts[pi].StartsWith("RAM ")) int.TryParse(parts[pi].Substring(4).TrimEnd('%'), out pc);
                if (pc > 80) { using (var hb = new SolidBrush(pc > 90 ? Color.FromArgb(255, 69, 58) : Color.FromArgb(255, 159, 10))) Typography.DrawTabular(g, parts[pi], pf[pi], hb, sx, 0, BaseHeight - 1); }
                else Typography.DrawTabular(g, parts[pi], pf[pi], white, sx, 0, BaseHeight - 1);
                sx += ws[pi];
            }
            AddHit(id, right - 6, total + 12, () => { if (id == "stats") TaskMgr.Open(0); else if (id == "netspeed") TaskMgr.Open(3); else Process.Start("taskmgr.exe"); });
            right -= 12;
            };
            blocks["netspeed"] = () =>
            {
                if (!SetCfg.GetBool("stats-net", false)) return;
                string nm = SetCfg.Get("stats-net-mode") ?? "both"; bool arrows = SetCfg.GetBool("stats-net-arrows", true);
                string dn = (arrows ? "↓" : "") + SystemInfo.Speed(SystemInfo.NetDownBps), up = (arrows ? "↑" : "") + SystemInfo.Speed(SystemInfo.NetUpBps);
                readouts("netspeed", new List<string> { nm == "down" ? dn : nm == "up" ? up : dn + " " + up });
            };
            blocks["stats"] = () =>
            {
            bool showCpu = SetCfg.GetBool("stats-cpu", true), showRam = SetCfg.GetBool("stats-ram", true);
            var parts = new List<string>();
            if (showCpu) parts.Add("CPU " + SystemInfo.Cpu + "%");
            if (showRam) parts.Add("RAM " + SystemInfo.Ram + "%");
            if (SetCfg.GetBool("stats-disk", false)) parts.Add("Disk " + SystemInfo.DiskPct + "%");
            if (SetCfg.GetBool("stats-temp", false) && SystemInfo.TempC > 0) parts.Add(SystemInfo.TempC + "°C");
            if (SetCfg.GetBool("stats-weather", false) && SystemInfo.Weather.Length > 0) parts.Add(SystemInfo.Weather);
            readouts("stats", parts);
            };
            blocks["tray"] = () =>
            {
            // Chevron: opens Windows' own tray overflow (the hidden icons), up while it is open.
            if (TrayIcons.Arrow) {
            right -= 12;
            using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                float cy = trayOpen ? 17 : 13, d = trayOpen ? -4 : 4;
                g.DrawLines(pen, new[] { new PointF(right, cy), new PointF(right + 6, cy + d), new PointF(right + 12, cy) });
            }
            AddHit("tray", right - 6, 24, ToggleTrayOverflow);
            right -= 12;
            }

            // Windows tray icons the user picked (Settings > Menu bar & island). Clicks go to the original icon.
            if (TrayIcons.BarOn)
            {
                var sel = TrayIcons.Selected();
                var shown = TrayIcons.Cached.Where(t => sel.Contains(t.Key) && t.Icon != null).ToList();
                bool fold = TrayIcons.Collapsible;
                float target = fold && TrayIcons.Collapsed ? 0f : 1f;
                if (!fold) trayAnim = 1f;
                if (shown.Count > 0)
                {
                    if (Math.Abs(trayAnim - target) > 0.001f) StartTrayAnim(target); else trayAnim = target;
                    if (fold)
                    {
                        // Small handle: points left while folded (click to unfold), right while open.
                        right -= 12;
                        using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        {
                            // Rotates 180 degrees in step with the slide (points right when open, left when folded).
                            var gs = g.Save();
                            g.TranslateTransform(right + 6, 15);
                            g.RotateTransform(180f * (1f - trayAnim));
                            g.DrawLines(pen, new[] { new PointF(-3, -5), new PointF(3, 0), new PointF(-3, 5) });
                            g.Restore(gs);
                        }
                        AddHit("trayfold", right - 4, 20, () => { ClosePanel(); TrayIcons.Collapsed = !TrayIcons.Collapsed; StartTrayAnim(TrayIcons.Collapsed ? 0f : 1f); });
                        right -= 6;
                    }
                    float full = shown.Count * 26, w = full * trayAnim;
                    if (w > 0.5f)
                    {
                        var st = g.Save();
                        g.IntersectClip(new RectangleF(right - w, -dy, w, BarHeight));
                        float x0 = right;
                        System.Drawing.Imaging.ImageAttributes fade = null;
                        if (trayAnim < 0.995f)
                        {
                            fade = new System.Drawing.Imaging.ImageAttributes();
                            fade.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix(new float[][] {
                                new float[] { 1, 0, 0, 0, 0 }, new float[] { 0, 1, 0, 0, 0 }, new float[] { 0, 0, 1, 0, 0 },
                                new float[] { 0, 0, 0, Math.Max(0f, Math.Min(1f, trayAnim)), 0 }, new float[] { 0, 0, 0, 0, 1 } }));
                        }
                        for (int j = 0; j < shown.Count; j++)
                        {
                            TrayItem ti = shown[j];
                            float ix = x0 - 16 - j * 26 - (full - w);
                            var pi = g.InterpolationMode; var po = g.PixelOffsetMode;
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.Half;
                            if (fade != null) g.DrawImage(ti.Icon, new Rectangle((int)Math.Round(ix), 7, 16, 16), 0, 0, ti.Icon.Width, ti.Icon.Height, GraphicsUnit.Pixel, fade);
                            else g.DrawImage(ti.Icon, new Rectangle((int)Math.Round(ix), 7, 16, 16), 0, 0, ti.Icon.Width, ti.Icon.Height, GraphicsUnit.Pixel);
                            g.InterpolationMode = pi; g.PixelOffsetMode = po;
                            if (trayAnim > 0.99f)
                                hits.Add(new Hit { Rect = new RectangleF(ix - 4, 0, 24, BarHeight), Click = () => { ClosePanel(); TrayIcons.Click(ti, false); }, RightClick = () => { ClosePanel(); TrayIcons.Click(ti, true); }, DoubleClick = () => { ClosePanel(); TrayIcons.Click(ti, 2); } });
                        }
                        if (fade != null) fade.Dispose();
                        g.Restore(st);
                        right -= w;
                    }
                }            }
            };
            int gapPx; int.TryParse(SetCfg.Get("bar-spacing"), out gapPx); gapPx = Math.Max(0, Math.Min(40, gapPx));
            hiddenItems = BarLayout.Hidden();
            DrawOrdered(g, blocks, () => right, v => right = v, gapPx + px);

            white.Dispose();
            dim.Dispose();
        }

        bool trayOpen;
        float trayAnim = 1f;
        VsyncDriver trayVsync;
        float trayFrom = 1f, trayGoal = 1f;
        bool trayRunning;
        readonly Stopwatch trayWatch = Stopwatch.StartNew();
        double trayT0, trayDur = 1;

        // Slides the tray icon group open or closed: time-based, eased, one step per display refresh (vsync).
        void StartTrayAnim(float target)
        {
            if (trayRunning && trayGoal == target) return;
            if (!trayRunning && trayAnim == target) return;
            trayFrom = trayAnim;
            trayGoal = target;
            trayT0 = trayWatch.Elapsed.TotalMilliseconds;
            trayDur = Math.Max(90, 300 * Math.Abs(target - trayAnim)); // a reversal mid-flight continues from where it is
            trayRunning = true;
            if (trayVsync == null) trayVsync = new VsyncDriver(this, TrayStep);
            trayVsync.Wake();
        }

        void TrayStep()
        {
            double p = (trayWatch.Elapsed.TotalMilliseconds - trayT0) / trayDur;
            if (p >= 1)
            {
                trayAnim = trayGoal;
                trayRunning = false;
                trayVsync.Sleep();
            }
            else
            {
                double q = 1 - Math.Pow(1 - Math.Max(0, p), 3); // ease-out cubic
                trayAnim = (float)(trayFrom + (trayGoal - trayFrom) * q);
            }
            lastKey = null;
            Redraw();
        }        // Win+B moves keyboard focus to the notification area; Enter then opens the overflow flyout, exactly like
        // clicking the ^ on the taskbar. Nothing is injected and the taskbar itself is left alone.
        void ToggleTrayOverflow()
        {
            ClosePanel();
            trayOpen = !trayOpen;
            if (trayOpen)
            {
                WinUtil.Combo(WinUtil.VK_LWIN, (byte)'B');
                System.Threading.Tasks.Task.Delay(220).ContinueWith(t => WinUtil.Combo(0x0D));
            }
            else WinUtil.Combo(0x1B); // Esc closes the flyout
            Redraw();
        }

        void AddHit(string id, float x, float w, Action click)
        {
            var rect = new RectangleF(x, 0, w, BarHeight);
            iconRects[id] = rect;
            hits.Add(new Hit { Rect = rect, Click = click });
        }

        static void DrawControlCenter(Graphics g, float x, float y)
        {
            Color c = Color.FromArgb(240, 255, 255, 255);
            using (var pen = new Pen(c, 1.4f))
            using (var b = new SolidBrush(c))
            {
                using (GraphicsPath top = Layered.RoundedRect(new RectangleF(x, y, 15, 6), 3)) g.DrawPath(pen, top);
                g.FillEllipse(b, x + 9.5f, y + 1.5f, 3, 3);
                using (GraphicsPath bottom = Layered.RoundedRect(new RectangleF(x, y + 8, 15, 6), 3)) g.DrawPath(pen, bottom);
                g.FillEllipse(b, x + 2.5f, y + 9.5f, 3, 3);
            }
        }

        static void DrawWindowsLogo(Graphics g, float x, float y, float size, Brush brush)
        {
            float pane = (size - 2) / 2f;
            for (int r = 0; r < 2; r++)
                for (int c = 0; c < 2; c++)
                    g.FillRectangle(brush, x + c * (pane + 2), y + r * (pane + 2), pane, pane);
        }

        static void DrawBell(Graphics g, float x, float y, Brush brush)
        {
            using (var path = new GraphicsPath())
            {
                path.AddArc(x + 2, y, 10, 10, 180, 180);
                path.AddLine(x + 12, y + 5, x + 14, y + 11);
                path.AddLine(x + 14, y + 11, x, y + 11);
                path.AddLine(x, y + 11, x + 2, y + 5);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
            g.FillEllipse(brush, x + 5, y + 12, 4, 3);
        }

        static void DrawMagnifier(Graphics g, float x, float y)
        {
            using (var pen = new Pen(Color.FromArgb(240, 255, 255, 255), 1.6f) { EndCap = LineCap.Round })
            {
                g.DrawEllipse(pen, x, y, 9, 9);
                g.DrawLine(pen, x + 8, y + 8, x + 13, y + 13);
            }
        }

        // ---------- clicks ----------

        bool avatarHooked;
        bool clockWasOpen;
        internal static bool ClockOpensWindows { get { return SetCfg.GetBool("bar-clock-windows", false); } }
        DateTime clockClosedAt = DateTime.MinValue;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            clockWasOpen = false;
            PressItem(e);
            if (e.Button != MouseButtons.Left) return;
            RectangleF cr;
            if (ClockOpensWindows && ((iconRects.TryGetValue("clock", out cr) && cr.Contains(e.X, e.Y)) || (ClockCities.TimeOpens == "calendar" && iconRects.TryGetValue("worldclock", out cr) && cr.Contains(e.X, e.Y))))
                {
                    try
                    {
                        IntPtr fg = Win32.GetForegroundWindow();
                        uint pid; NativeMethods.GetWindowThreadProcessId(fg, out pid);
                        string exe = pid == self ? null : DockForm.ProcessPath(pid);
                        clockWasOpen = exe != null && exe.EndsWith("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase);
                        if (clockWasOpen) { WinUtil.Combo(0x1B); clockClosedAt = DateTime.UtcNow; }
                    }
                    catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "IsZoomed")] static extern bool IsZoomedWin(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
        DateTime dblAt = DateTime.MinValue;
        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            foreach (Hit h in hits)
                if (h.DoubleClick != null && h.Rect.Contains(e.X, e.Y)) { dblAt = DateTime.UtcNow; try { h.DoubleClick(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } return; }
            // Double-click on empty bar space maximizes or restores the front window.
            bool onHit = false; foreach (Hit h in hits) if (h.Rect.Contains(e.X, e.Y)) { onHit = true; break; } foreach (RectangleF tr in titleRects) if (tr.Contains(e.X, e.Y)) { onHit = true; break; }
            if (!onHit) { IntPtr fg = Win32.GetForegroundWindow(); uint fpid = 0; if (fg != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(fg, out fpid);
                // Never our own windows (dock, island, Settings): maximizing the dock window wrecks its layout. Async, so a hung app can't freeze the bar.
                if (fg != IntPtr.Zero && fpid != (uint)Process.GetCurrentProcess().Id && fg != GetShellWindow() && fg != GetDesktopWindow()) { dblAt = DateTime.UtcNow; try { NativeMethods.ShowWindowAsync(fg, IsZoomedWin(fg) ? 9 : 3); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } } }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (ReleaseItem()) return;
            if (e.Button == MouseButtons.Left && (DateTime.UtcNow - dblAt).TotalMilliseconds < 400) return;
            if (e.Button == MouseButtons.Right)
            {
                foreach (Hit h in hits)
                    if (h.RightClick != null && h.Rect.Contains(e.X, e.Y) && !(h.Block == "ccbar" && BarLayout.Locked)) { CloseMenu(); try { h.RightClick(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } return; }
                Hit on = hits.FirstOrDefault(h => h.Rect.Contains(e.X, e.Y));
                OpenIconMenu(on == null ? null : on.Block, e.X);
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            for (int i = 0; i < titleRects.Length; i++)
            {
                if (!titleRects[i].Contains(e.X, e.Y)) continue;
                if (popup != null && openMenu == i) CloseMenu(); else OpenMenu(i);
                return;
            }

            foreach (Hit h in hits)
            {
                if (h.Rect.Contains(e.X, e.Y))
                {
                    CloseMenu();
                    try { h.Click(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    return;
                }
            }

            // Empty bar space counts as "elsewhere".
            CloseMenu();
            ClosePanel();
        }

        void CloseMenu()
        {
            MenuPopup old = popup;
            if (old == null) return;
            popup = null; openMenu = -1; lastKey = null; // detached now; it fades away on its own
            old.Dismiss();
        }

        void OpenMenu(int index)
        {
            CloseMenu();
            ClosePanel();
            if (PopupOpening != null) PopupOpening();
            openMenu = index;
            Redraw();

            RectangleF r = titleRects[index];
            MenuPopup self = null;
            self = new MenuPopup(BuildMenu(index), new Point(Left + (int)r.Left, Top + BarHeight + 2), BarHeight, () =>
            {
                if (popup != self) return; // a faded-out older menu must not clear its replacement
                popup = null;
                openMenu = -1;
                lastKey = null;
            });
            popup = self;
            popup.Show();
        }

        // ---------- menu content ----------

        static Action Keys(params byte[] keys) { return () => WinUtil.Combo(keys); }

        static Action Open(string target)
        {
            return () => { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
        }

        static Action Confirm(string question, Action action)
        {
            return () =>
            {
                if (MacBox.Show(question, "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) action();
            };
        }

        List<MenuEntry> BuildMenu(int index)
        {
            const byte CTRL = WinUtil.VK_CONTROL;
            var m = new List<MenuEntry>();

            switch (index)
            {
                case LogoMenu:
                    m.Add(MenuEntry.Item("About This PC", null, Open("ms-settings:about")));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("All Apps", null, () => MissionControl.Toggle(true)));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("MacDock Settings...", null, () => SettingsForm.ShowSettings()));
                    m.Add(MenuEntry.Item("Edit Widgets...", null, () => DeskWidgets.OpenGallery()));
                    m.Add(DeskWidgets.HideEntry());
                    Wallpapers.AddNext(m, false);
                    m.Add(MenuEntry.Item("Check for Updates...", null, () => Updater.Run()));
                    m.Add(MenuEntry.Item((DockForm.AutoHideOn ? "✓ " : "    ") + "Auto-hide Dock", null, () =>
                    {
                        SetCfg.SetBool("auto-hide-dock", !DockForm.AutoHideOn);
                        if (DockForm.Instance != null) DockForm.Instance.ApplyDockMode();
                    }));
                    if (BarLayout.Hidden().Count > 0) m.Add(MenuEntry.Item("Restore All Status Bar Icons", null, () => { BarLayout.RestoreAll(); Redraw(); }));
                    m.Add(MenuEntry.Item("System Settings...", null, Open("ms-settings:")));
                    m.Add(MenuEntry.Item("Task Manager...", "Ctrl+Shift+Esc", () => Process.Start("taskmgr.exe")));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Add Folder to Dock...", null, () => DockForm.Instance.PromptAddFolder()));
                    m.Add(MenuEntry.Item("Add App or File to Dock...", null, () => DockForm.Instance.PromptAddApp()));
                    m.Add(MenuEntry.Item("Add Website to Dock...", null, () => DockForm.Instance.PromptAddWebsite()));
                    m.Add(MenuEntry.Item("Find macOS Icons for Dock Apps...", null, () => IconFetcher.FindIcons(DockForm.Instance.AppsWithoutMacIcon())));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Sleep", null, () => Application.SetSuspendState(PowerState.Suspend, false, false)));
                    m.Add(MenuEntry.Item("Restart...", null, Confirm("Restart this PC now?", () => Process.Start("shutdown", "/r /t 0"))));
                    m.Add(MenuEntry.Item("Shut Down...", null, Confirm("Shut down this PC now?", () => Process.Start("shutdown", "/s /t 0"))));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Lock Screen", "Win+L", Saver.Lock));
                    m.Add(MenuEntry.Item("Log Out...", null, Confirm("Sign out of Windows now?", () => Process.Start("shutdown", "/l"))));
                    break;

                case AppMenu:
                    bool hasApp = target != IntPtr.Zero;
                    IntPtr win = target;
                    string exe = targetExe;
                    m.Add(MenuEntry.Item("Show " + appName + " in Folder", null, !hasApp || exe == null ? null : (Action)(() => Process.Start("explorer.exe", "/select,\"" + exe + "\""))));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Hide " + appName, "Win+Down", !hasApp ? null : (Action)(() => MinimizeOne(win))));
                    m.Add(MenuEntry.Item("Hide Others", null, !hasApp ? null : (Action)(() => HideOthers(exe))));
                    m.Add(MenuEntry.Item("Show All", null, ShowAll));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Quit " + appName, "Alt+F4", !hasApp ? null : (Action)(() => Quit(exe))));
                    break;

                case 2:
                    m.Add(MenuEntry.Item("New Window", "Ctrl+N", Keys(CTRL, (byte)'N')));
                    m.Add(MenuEntry.Item("New Tab", "Ctrl+T", Keys(CTRL, (byte)'T')));
                    m.Add(MenuEntry.Item("Open...", "Ctrl+O", Keys(CTRL, (byte)'O')));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Close Window", "Ctrl+W", Keys(CTRL, (byte)'W')));
                    m.Add(MenuEntry.Item("Save", "Ctrl+S", Keys(CTRL, (byte)'S')));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Print...", "Ctrl+P", Keys(CTRL, (byte)'P')));
                    break;

                case 3:
                    m.Add(MenuEntry.Item("Undo", "Ctrl+Z", Keys(CTRL, (byte)'Z')));
                    m.Add(MenuEntry.Item("Redo", "Ctrl+Y", Keys(CTRL, (byte)'Y')));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Cut", "Ctrl+X", Keys(CTRL, (byte)'X')));
                    m.Add(MenuEntry.Item("Copy", "Ctrl+C", Keys(CTRL, (byte)'C')));
                    m.Add(MenuEntry.Item("Paste", "Ctrl+V", Keys(CTRL, (byte)'V')));
                    m.Add(MenuEntry.Item("Select All", "Ctrl+A", Keys(CTRL, (byte)'A')));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Find...", "Ctrl+F", Keys(CTRL, (byte)'F')));
                    break;

                case 4:
                    m.Add(MenuEntry.Item("Enter Full Screen", "F11", Keys(0x7A)));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Zoom In", "Ctrl++", Keys(CTRL, 0xBB)));
                    m.Add(MenuEntry.Item("Zoom Out", "Ctrl+-", Keys(CTRL, 0xBD)));
                    m.Add(MenuEntry.Item("Actual Size", "Ctrl+0", Keys(CTRL, (byte)'0')));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("Reload", "F5", Keys(0x74)));
                    break;

                case 5:
                    IntPtr w = target;
                    bool any = w != IntPtr.Zero;
                    m.Add(MenuEntry.Item("Minimize", "Win+Down", !any ? null : (Action)(() => MinimizeOne(w))));
                    m.Add(MenuEntry.Item(any && Win32.IsZoomed(w) ? "Restore" : "Zoom", "Win+Up",
                        !any ? null : (Action)(() => NativeMethods.ShowWindowAsync(w, Win32.IsZoomed(w) ? 9 : 3))));
                    m.Add(MenuEntry.Item("Close Window", "Alt+F4", !any ? null : (Action)(() => Win32.PostMessage(w, WinUtil.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))));
                    m.Add(MenuEntry.Sep());
                    int listed = 0;
                    foreach (KeyValuePair<string, List<IntPtr>> app in DockForm.EnumerateRunningWindows())
                    {
                        foreach (IntPtr h in app.Value)
                        {
                            if (listed >= 12) break;
                            string title = WinUtil.TitleOf(h);
                            if (title.Length > 46) title = title.Substring(0, 45) + "…";
                            IntPtr handle = h;
                            var entry = MenuEntry.Item(title, null, () => WinUtil.Focus(handle));
                            entry.Checked = handle == w;
                            m.Add(entry);
                            listed++;
                        }
                    }
                    if (listed == 0) m.Add(MenuEntry.Item("No open windows", null, null));
                    break;

                default:
                    m.Add(MenuEntry.Item("Search", "Win+Space", () => { if (SearchClicked != null) SearchClicked(); }));
                    m.Add(MenuEntry.Item("Windows Help", null, Open("https://support.microsoft.com/windows")));
                    m.Add(MenuEntry.Sep());
                    m.Add(MenuEntry.Item("MacDock Settings...", null, () => SettingsForm.ShowSettings()));
                    m.Add(MenuEntry.Item("Edit Dock Items...", null, () => Process.Start("notepad.exe", AppPaths.Config)));
                    break;
            }
            return m;
        }

        // Through the dock's own minimize, so the Genie effect plays here too.
        static void MinimizeOne(IntPtr h)
        {
            Action go = () => NativeMethods.ShowWindowAsync(h, 6);
            if (!Genie.TryMinimize(h, go)) go();
        }

        static void HideOthers(string exe)
        {
            foreach (KeyValuePair<string, List<IntPtr>> app in DockForm.EnumerateRunningWindows())
            {
                if (string.Equals(app.Key, exe, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (IntPtr h in app.Value) NativeMethods.ShowWindowAsync(h, 6);
            }
        }

        static void ShowAll()
        {
            foreach (KeyValuePair<string, List<IntPtr>> app in DockForm.EnumerateRunningWindows())
                foreach (IntPtr h in app.Value)
                    if (NativeMethods.IsIconic(h)) NativeMethods.ShowWindowAsync(h, 9);
        }

        // Asks every window of the app to close, like Cmd+Q.
        static void Quit(string exe)
        {
            List<IntPtr> handles;
            if (exe != null && DockForm.EnumerateRunningWindows().TryGetValue(exe, out handles))
                foreach (IntPtr h in handles) Win32.PostMessage(h, WinUtil.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    // Order of the right-hand menu bar items (Settings > Menu bar): @bar-order in dock.txt.
    static partial class BarLayout
    {
        internal static readonly string[] BarDefaultOrder = { "privacy", "clock", "profile", "bell", "screenshot", "record", "control", "ccbar", "search", "siri", "dictation", "pcmanager", "battery", "wifi", "sound", "bluetooth", "weather", "netspeed", "stats", "tray", "app-quicklook", "app-notes", "app-calculator", "app-reminders", "app-calendar", "app-activity" };

        // Saved order (@bar-order), with anything missing appended in the default order and unknown ids dropped.
        internal static List<string> Order()
        {
            var res = new List<string>();
            string v = SetCfg.Get("bar-order");
            if (!string.IsNullOrWhiteSpace(v))
                foreach (string id in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                { string t = id.Trim(); if (Array.IndexOf(BarDefaultOrder, t) >= 0 && !res.Contains(t)) res.Add(t); }
            // An order saved before the privacy dots existed gets them at the far right, not the far left.
            if (!res.Contains("privacy")) res.Insert(0, "privacy");
            if (!res.Contains("ccbar") && res.Contains("control")) res.Insert(res.IndexOf("control") + 1, "ccbar");
            if (!res.Contains("weather") && res.Contains("stats")) res.Insert(res.IndexOf("stats"), "weather");
            if (!res.Contains("netspeed") && res.Contains("stats")) res.Insert(res.IndexOf("stats"), "netspeed"); // it used to be part of the readouts
            if (!res.Contains("siri") && res.Contains("search")) res.Insert(res.IndexOf("search"), "siri"); // right of Search, as on macOS
            if (!res.Contains("dictation") && res.Contains("siri")) res.Insert(res.IndexOf("siri") + 1, "dictation");
            if (!res.Contains("pcmanager") && res.Contains("tray")) res.Insert(res.IndexOf("tray"), "pcmanager");
            foreach (string id in BarDefaultOrder) if (!res.Contains(id)) res.Add(id);
            return res;
        }

        internal static void Move(string id, int newIndex)
        {
            var o = Order(); o.Remove(id); o.Insert(Math.Max(0, Math.Min(o.Count, newIndex)), id);
            SetCfg.Set("bar-order", string.Join(",", o.ToArray()), false);
        }
    }
}
