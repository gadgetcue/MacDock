// Floating glass panels for the status icons (Wi-Fi, Bluetooth, Sound, Battery, Control Center, Profile).
// One GlassPanel class draws every panel from a list of rows, so they all share material, radius and motion.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    enum RowKind { Title, Big, Info, Header, Item, Button, Slider, Separator, Tile, Chip, Media, Round, Month, Event, Custom }

    sealed class PanelRow
    {
        public static float Scale = 1f; // DPI factor: fonts are in points, so text rows grow with it
        static int Sc(int v) { return (int)Math.Round(v * Scale); }
        public RowKind Kind;
        public string Text;
        public string Sub;
        public bool Avatar;              // big row: profile picture before the text
        public bool Checked;
        public bool Editable;            // big row: the name can be clicked and renamed
        public Rectangle AvatarRect, NameRect;
        public bool KeepOpen;            // item/button keeps the panel open after a click
        public bool? Toggle;             // non-null = draws a switch at the right edge
        public bool Spin;                // item row: animated spinner at the right edge
        public double Value;             // slider position, 0..1
        public Action Click;
        public Action<bool> Toggled;
        public Action<double> ValueChanged;
        public string Glyph;             // Tile icon: wifi, bluetooth, airplane, airdrop, dark, moon, warm
        public bool Active, Half, WhiteWhenOn, Sun, Card;
        public int Tall;                 // month, event and custom rows: height before DPI scaling
        public Action<Graphics, PanelRow, Color, Color> Paint; // custom row: graphics, row, text colour, muted colour
        public Color Tint;               // event row: its calendar's colour
        public bool Off;                 // slider the hardware can't change: dimmed, with Sub as the reason
        public double Anim;              // 0..1 eased toward Active, drives the tile colours

        public string Key;               // glass layout: identity across rebuilds, so a row glides from its old place
        public Func<bool> Sync;          // polled while the panel is open: pulls outside changes into the row, true if it changed
        public string DragId;            // glass layout, edit mode: dragging this row onto another with a DragId reorders them
        public Action<int, int, bool> Resize; // edit mode resize grip: (dx, dy since press, released); (0,0,false) marks the start
        public Action<string> Drop;      // called with the DragId of the row it was dropped on
        public RectangleF Shown;         // animated position (eases toward Fixed)
        public bool HasShown;

        public Rectangle Rect;
        public Rectangle ToggleRect;
        public Rectangle Fixed;          // glass layout: position inside the panel (Rect = Fixed + gutter)
        public Rectangle ExtraRect;      // slider card: round button at the end
        public Action Extra;
        public readonly List<KeyValuePair<Rectangle, Action>> Hits = new List<KeyValuePair<Rectangle, Action>>();

        public int Height
        {
            get
            {
                switch (Kind)
                {
                    case RowKind.Title: return Sc(38);
                    case RowKind.Big: return Sc(66);
                    case RowKind.Info: return Sc(24);
                    case RowKind.Header: return Sc(26);
                    case RowKind.Item: return Sc(Glyph != null ? 46 : Half ? 32 : 38);
                    case RowKind.Button: return Sc(32);
                    case RowKind.Slider: return Card ? 64 : 40;
                    case RowKind.Tile: return Menu ? Sc(42) : 64;
                    case RowKind.Chip: return 30;
                    case RowKind.Media: return 138;
                    case RowKind.Round: return 64;
                    case RowKind.Month: case RowKind.Event: case RowKind.Custom: return Sc(Tall);
                    default: return 12;
                }
            }
        }

        public bool Interactive
        {
            get { return Click != null || Editable || ValueChanged != null || Toggle.HasValue || Kind == RowKind.Media; }
        }

        public static PanelRow Title(string text, bool? toggle = null, Action<bool> toggled = null)
        {
            return new PanelRow { Kind = RowKind.Title, Text = text, Toggle = toggle, Toggled = toggled };
        }
        public static PanelRow Big(string text, string sub) { return new PanelRow { Kind = RowKind.Big, Text = text, Sub = sub }; }
        public static PanelRow Info(string label, string value) { return new PanelRow { Kind = RowKind.Info, Text = label, Sub = value }; }
        public static PanelRow Header(string text) { return new PanelRow { Kind = RowKind.Header, Text = text }; }
        public static PanelRow Item(string text, string sub, bool isChecked, Action click)
        {
            return new PanelRow { Kind = RowKind.Item, Text = text, Sub = sub, Checked = isChecked, Click = click };
        }
        public static PanelRow Button(string text, Action click) { return new PanelRow { Kind = RowKind.Button, Text = text, Click = click }; }
        public static PanelRow Slider(double value, Action<double> changed)
        {
            return new PanelRow { Kind = RowKind.Slider, Value = value, ValueChanged = changed };
        }
        public static PanelRow At(PanelRow r, int x, int y, int w, int h) { r.Fixed = new Rectangle(x, y, w, h); return r; }
        public static PanelRow Separator() { return new PanelRow { Kind = RowKind.Separator }; }
        public bool Menu; // native menu look (battery): a list row instead of a pill, a thin line instead of a new card
        public static PanelRow MenuLine() { return new PanelRow { Kind = RowKind.Separator, Menu = true }; }
        public static PanelRow Tile(string title, string sub, string glyph, bool active, bool half, Action click)
        {
            return new PanelRow { Kind = RowKind.Tile, Text = title, Sub = sub, Glyph = glyph, Active = active, Anim = active ? 1 : 0, Half = half, Click = click };
        }
    }

    sealed partial class GlassPanel : Form
    {
        const int Gutter = 20, Radius = 18, PadX = 16, PadY = 12;

        readonly int panelWidth;
        readonly int barHeight;
        readonly Point anchor;
        readonly Action closed;
        readonly Timer timer = new Timer();
        VsyncDriver vd;
        // Opening is a slightly under-damped spring (a hint of overshoot); closing is critically damped so the
        // panel never swings back past zero.
        const double OpenOmega = 24, OpenZeta = 0.72, CloseOmega = 30, CloseZeta = 1.0;

        readonly Font body = Typography.Secondary();
        readonly Font semibold = Typography.Text(12.5f, Weight.Semibold);
        readonly Font header = Typography.Text(8.25f, Weight.Semibold);
        readonly Font big = Typography.Display(26f, Weight.Semibold);
        readonly Font small = Typography.Caption();
        readonly Font tileTitle = Typography.Heading();
        readonly ImageAttributes fade = new ImageAttributes();
        readonly FrameClock clock = new FrameClock();
        readonly Stopwatch fadeWatch = Stopwatch.StartNew(); // times the menu-style fade; no blur window, the panel is opaque
        double fadeStart;

        List<PanelRow> rows;
        bool glass;                       // Control Center: transparent window, every tile is its own glass
        Bitmap backdrop;                  // blurred desktop snapshot behind the glass tiles
        Rectangle backdropRect;
        Bitmap content;
        Surface surface;
        int panelHeight;
        int hover = -1;
        PanelRow dragging;
        int syncedAt;
        PanelRow dragRow;                 // edit mode: tile being dragged to a new place
        Point dragFrom, dragNow;
        bool dragActive;
        PanelRow resizeRow;               // edit mode: grip being dragged to resize its tile
        Point resizeFrom;

        // Spring state for open/close: runs 0 -> 1.
        Spring open = new Spring(0);
        double goal = 1;
        bool closing;
        int ticks;
        bool wasDown, wasEscape;

        // Open/close animation: see PopAnim.
        bool animStarted;
        double closeFrom = 1;               // how far open the panel was when closing began
        List<PanelRow> heldRows;            // fresh rows that arrived mid-animation
        int animFrames; double animLast, animMaxGap, animMaxDraw;

        internal PanelPerf Perf; internal string PerfName = "panel";
        internal Action Landed;              // runs once the opening is over: live reads that must not compete with it
        double animT;                       // ms of animation shown, advanced by whole refreshes so each frame moves evenly
        bool Opening { get { return PopAnim.On && !instant && !closing && (!animStarted || animT < PopAnim.OpenMs); } }

        public GlassPanel(int width, List<PanelRow> rows, Point anchor, int barHeight, Action closed)
        {
            PanelRow.Scale = Math.Max(1f, Dpi.Of(new Rectangle(anchor, new Size(1, 1))));
            this.panelWidth = width;
            this.rows = rows;
            this.anchor = anchor;
            this.barHeight = barHeight;
            this.closed = closed;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;

            openWatch = System.Diagnostics.Stopwatch.StartNew(); if (!LiveBlur.On) CaptureBackdrop(); blurredAt = openWatch.Elapsed.TotalMilliseconds;
            Relayout(true);

            vd = new VsyncDriver(this, Step);
            timer.Interval = 16;
            timer.Tick += (s, e) => Step();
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
            fadeStart = fadeWatch.Elapsed.TotalMilliseconds;
            Compose();
            // First frame on the next refresh, not on the next 16 ms timer tick.
            timer.Stop();
            vd.Wake();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            if (vd != null) vd.Dispose();
            base.OnFormClosed(e);
            MemTrim.Soon(400);
            if (closed != null) closed();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                if (tileFx != null) tileFx.Dispose();
                if (vd != null) vd.Dispose();
                fade.Dispose();
                MediaDispose();
                if (content != null) content.Dispose();
                if (surface != null) surface.Dispose();
                if (backdrop != null) { CcShadow.Forget(backdrop); backdrop.Dispose(); }
            }
            base.Dispose(disposing);
        }

        // Light/dark switched: the tiles are redrawn in the new colours.
        public void ThemeChanged()
        {
            if (IsDisposed || closing || content == null) return;
            RenderContent();
            Compose();
        }

        // Replaces the rows (used when async data such as networks arrives).
        public void SetRows(List<PanelRow> newRows)
        {
            if (IsDisposed || closing) return;
            if (glass && newRows.Count > 0 && newRows[0].Kind == RowKind.Title) { SheetSet(newRows); return; } // a tile's list
            if (media != null) { heldRows = newRows; return; } // applied once the player has collapsed
            // Re-rendering the panel mid-animation would drop frames: apply the new rows once it has landed.
            if (IsHandleCreated && rows.Count > 0 && Opening) { heldRows = newRows; return; }
            heldRows = null;
            if (glass)
            {
                var old = new Dictionary<string, RectangleF>();
                foreach (PanelRow o in rows) if (o.Key != null && o.HasShown) old[o.Key] = o.Shown;
                foreach (PanelRow n in newRows)
                {
                    RectangleF s;
                    n.Shown = n.Key != null && old.TryGetValue(n.Key, out s) ? s : (RectangleF)n.Fixed;
                    n.HasShown = true;
                }
            }
            if (dragging != null && rows.Contains(dragging))
            {
                // A background refresh must not drop the slider being dragged: carry the drag to its replacement.
                PanelRow was = dragging;
                dragging = newRows.FirstOrDefault(n => n.Kind == RowKind.Slider && n.Text == was.Text && n.Card == was.Card);
                if (dragging != null) dragging.Value = was.Value;
            }
            rows = newRows;
            hover = -1;
            Relayout(false);
            Compose();
        }

        // Control Center look: no panel body. Grabs the desktop behind where the panel will sit and blurs it once;
        // each tile then shows its own slice of that blur (the window is per-pixel alpha, so DWM can't blur it).
        public void EnableGlass()
        {
            glass = true;
            Relayout(false);
        }

        // Where the backdrop sits for a panel of this width opening at "anchor".
        static Rectangle BackdropArea(Point anchor, int panelWidth)
        {
            Rectangle area = Screen.FromPoint(anchor).Bounds;
            int w = panelWidth + Gutter * 2, h = (int)(760 * Math.Max(1f, PanelRow.Scale)) + Gutter * 2; // tall enough for the LocalSend device list
            int x = Math.Max(area.Left, Math.Min(anchor.X - w / 2, area.Right - w));
            int y = anchor.Y - Gutter + 6;
            return new Rectangle(x, y, w, Math.Min(h, area.Bottom - y));
        }

        static System.Diagnostics.Stopwatch openWatch; static double capturedAt, blurredAt; bool openLogged;

        // Captures and blurs the screen under "rect".
        static Bitmap CaptureBlur(Rectangle rect)
        {
            // Same as MenuPopup: capture a 64 px margin so the blur has real neighbours at the edges, then crop.
            Rectangle cap = Rectangle.Intersect(Rectangle.Inflate(rect, 64, 64), SystemInformation.VirtualScreen);
            using (var shot = new Bitmap(cap.Width, cap.Height, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(shot))
                    g.CopyFromScreen(cap.Location, Point.Empty, cap.Size);
                Rectangle keep = new Rectangle(rect.Left - cap.Left, rect.Top - cap.Top, rect.Width, rect.Height);
                capturedAt = openWatch == null ? 0 : openWatch.Elapsed.TotalMilliseconds;
                using (Bitmap big = BlurBitmap(shot, 20, GpuSurface.Wanted ? (Rectangle?)keep : null))
                {
                    var crop = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppPArgb);
                    using (Graphics cg = Graphics.FromImage(crop))
                        cg.DrawImage(big, new Rectangle(0, 0, crop.Width, crop.Height), new Rectangle(rect.Left - cap.Left, rect.Top - cap.Top, crop.Width, crop.Height), GraphicsUnit.Pixel);
                    return crop;
                }
            }
        }

        void CaptureBackdrop()
        {
            try
            {
                backdropRect = BackdropArea(anchor, panelWidth);
                backdrop = CaptureBlur(backdropRect);
            }
            catch { backdrop = null; }
        }

        internal static Bitmap BlurBitmap(Bitmap src, int divisor = 20, Rectangle? region = null)
        {
            // One pass: downscale in two steps (smooth), then a single bicubic upscale to full size.
            int sw = Math.Max(1, src.Width / divisor), sh = Math.Max(1, src.Height / divisor);
            int mw = Math.Max(sw, src.Width / 8), mh = Math.Max(sh, src.Height / 8);
            Bitmap cur = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppPArgb);
            using (var mid = new Bitmap(mw, mh, PixelFormat.Format32bppPArgb))
            using (var small = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(mid)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(src, new Rectangle(0, 0, mw, mh)); }
                using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(mid, new Rectangle(0, 0, sw, sh)); }
                using (Graphics g = Graphics.FromImage(cur))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    if (region == null) g.DrawImage(small, new Rectangle(0, 0, src.Width, src.Height));
                    else
                    {   // only the part that will be seen: the glass panel
                        Rectangle rg = Rectangle.Intersect(region.Value, new Rectangle(0, 0, src.Width, src.Height));
                        float fx = (float)sw / src.Width, fy = (float)sh / src.Height;
                        g.SetClip(rg);
                        g.DrawImage(small, new Rectangle(0, 0, src.Width, src.Height), 0, 0, sw, sh, GraphicsUnit.Pixel);
                    }
                }
            }
            AcrylicFinish(cur, region);
            return cur;
        }

        // Windows acrylic's last steps after the blur: a saturation boost (~1.25) and a faint noise layer.
        static unsafe void AcrylicFinish(Bitmap bmp, Rectangle? region = null)
        {
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try
            {
                IntPtr scan0 = d.Scan0; int stride = d.Stride, w = d.Width, h = d.Height;
                Rectangle rr = region.HasValue ? Rectangle.Intersect(region.Value, new Rectangle(0, 0, w, h)) : new Rectangle(0, 0, w, h);
                int fx0 = rr.Left, fx1 = rr.Right;
                System.Threading.Tasks.Parallel.For(rr.Top, rr.Bottom, y =>
                {
                    byte* p = (byte*)scan0 + (long)y * stride + fx0 * 4L;
                    uint seed = 2463534242u ^ ((uint)(y + 1) * 2654435761u); if (seed == 0) seed = 1;
                    for (int x = fx0; x < fx1; x++, p += 4)
                    {
                        if (p[3] != 255) continue;
                        seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
                        int n = (int)(seed & 7) - 3; // +-3 of 255: about 1% grain
                        int b = p[0], g = p[1], r = p[2];
                        int luma = (r * 54 + g * 183 + b * 19) >> 8;
                        int nr = luma + ((r - luma) * 5 >> 2) + n, ng = luma + ((g - luma) * 5 >> 2) + n, nb = luma + ((b - luma) * 5 >> 2) + n;
                        p[2] = (byte)(nr < 0 ? 0 : nr > 255 ? 255 : nr);
                        p[1] = (byte)(ng < 0 ? 0 : ng > 255 ? 255 : ng);
                        p[0] = (byte)(nb < 0 ? 0 : nb > 255 ? 255 : nb);
                    }
                });
            }
            finally { bmp.UnlockBits(d); }
        }

        public void BeginClose()
        {
            if (closing) return;
            if (nameEditor != null) nameEditor.Finish(true);
            MediaBeforeClose();
            closing = true;
            Perf = PanelPerf.Begin(PerfName + " close");
            PopAnim.Touch();
            goal = 0;
            closeFrom = Math.Max(0, Math.Min(1, open.Value));
            fadeStart = fadeWatch.Elapsed.TotalMilliseconds;
            clock.Reset();
            animT = 0;
            if (!vd.Active) { timer.Stop(); vd.Wake(); }
        }

        // ---------- layout ----------

        void Relayout(bool initial)
        {
            // Half-width tiles sit in pairs (two in a row); everything else is full width.
            // Reference spacing: tiles and cards are 64 tall with a 12 gap between them, in both directions.
            const int TileGap = 12;
            if (glass)
            {
                int bottom = 0;
                foreach (PanelRow r in rows)
                {
                    if (r.Fixed.IsEmpty) continue;
                    if (r.HasShown) r.Rect = new Rectangle(Gutter + (int)Math.Round(r.Shown.X), Gutter + (int)Math.Round(r.Shown.Y), (int)Math.Round(r.Shown.Width), (int)Math.Round(r.Shown.Height));
                    else r.Rect = new Rectangle(Gutter + r.Fixed.X, Gutter + r.Fixed.Y, r.Fixed.Width, r.Fixed.Height);
                    bottom = Math.Max(bottom, r.Fixed.Bottom);
                }
                panelHeight = bottom;
                LayoutFinish();
                return;
            }
            cards.Clear();
            int y = PadY, top = 0;
            int half = (panelWidth - PadX - TileGap) / 2;
            for (int i = 0; i < rows.Count; i++)
            {
                PanelRow r = rows[i];
                int colX = Gutter + PadX / 2;
                // every status-bar menu is one macOS menu: thin lines between groups, list rows instead of pills
                if (r.Kind == RowKind.Separator || r.Kind == RowKind.Tile) { r.Menu = true; r.Half = false; }
                if (r.Kind == RowKind.Tile && r.Half)
                {
                    r.Rect = new Rectangle(colX, Gutter + y, half, r.Height);
                    if (i + 1 < rows.Count && rows[i + 1].Kind == RowKind.Tile && rows[i + 1].Half)
                    {
                        i++;
                        rows[i].Rect = new Rectangle(colX + half + TileGap, Gutter + y, half, rows[i].Height);
                    }
                    y += r.Height + TileGap;
                    continue;
                }
                if (r.Kind == RowKind.Separator && r.Menu)
                {
                    r.Rect = new Rectangle(colX, Gutter + y, panelWidth - PadX, Sx(11));
                    y += Sx(11);
                    continue;
                }
                if (r.Kind == RowKind.Separator)
                {   // a separator ends one card and starts the next
                    cards.Add(new Rectangle(Gutter, Gutter + top, panelWidth, y + PadY - top));
                    top = y + PadY + CardGap;
                    r.Rect = new Rectangle(colX, Gutter + y, panelWidth - PadX, 0);
                    y = top + PadY;
                    continue;
                }
                r.Rect = new Rectangle(colX, Gutter + y, panelWidth - PadX, r.Height);
                y += r.Height + ((r.Kind == RowKind.Tile && !r.Menu) || (r.Kind == RowKind.Slider && r.Card) ? TileGap : 0);
            }
            panelHeight = y + PadY;
            cards.Add(new Rectangle(Gutter, Gutter + top, panelWidth, panelHeight - top));
            LayoutFinish();
        }

        void LayoutFinish()
        {
            int width = panelWidth + Gutter * 2, height = panelHeight + Gutter * 2;
            Rectangle area = Screen.FromPoint(anchor).Bounds;
            int x = Math.Max(area.Left, Math.Min(anchor.X - width / 2, area.Right - width));
            int top = anchor.Y - Gutter + 6;

            if (content != null) content.Dispose();
            content = null;
            if (surface != null && (surface.Width != width || surface.Height != height)) { surface.Dispose(); surface = null; }

            Bounds = new Rectangle(x, top, width, height);
            RenderContent();
        }

        // ---------- drawing ----------

        // ---------- liquid-glass Control Center ----------

        static readonly Color Blue = Color.FromArgb(10, 132, 255);

        Rectangle Track(PanelRow r)
        {
            if (!glass) return SliderTrack(r.Rect);
            int left = Sx(36), right = Sx(r.Extra != null ? 78 : 38);
            return new Rectangle(r.Rect.Left + left, r.Rect.Top + 43 - Sx(3), r.Rect.Width - left - right, Sx(6));
        }

        void GlassBase(Graphics g, Rectangle rc, float radius, bool hot, int boost = 0)
        {
            glassShapes.Add(new GlassShape(RectangleF.Inflate(rc, -0.5f, -0.5f), radius));
            DrawGlass(g, rc, radius, hot, boost, backdrop, new Point(backdropRect.X - Left, backdropRect.Y - Top));
        }

        // Launchpad / All Apps glass: blurred backdrop, fixed dark tint (alpha 96), thin white rim. No sheen.
        internal static readonly Color LaunchpadTint = Color.FromArgb(96, 36, 38, 48);
        internal static void DrawLaunchpadGlass(Graphics g, Rectangle rc, float radius, Bitmap backdrop, Point backdropOrigin, bool edge = true)
        { var swG = System.Diagnostics.Stopwatch.StartNew(); DrawLaunchpadGlass0(g, rc, radius, backdrop, backdropOrigin, edge); Program.Slow("glass fill", swG); }
        static void DrawLaunchpadGlass0(Graphics g, Rectangle rc, float radius, Bitmap backdrop, Point backdropOrigin, bool edge)
        {
            using (GraphicsPath pp = Layered.RoundedRect(rc, radius))
            {
                if (backdrop != null)
                    using (var tex = new TextureBrush(backdrop, WrapMode.Clamp))
                    {
                        tex.TranslateTransform(backdropOrigin.X, backdropOrigin.Y);
                        g.FillPath(tex, pp);
                    }
                using (var tint = new SolidBrush(backdrop != null || LiveBlur.On ? LaunchpadTint : Color.FromArgb(235, 30, 32, 40))) g.FillPath(tint, pp);
                if (edge && !GlassRim.Around(g, rc, radius, 1f, PanelRow.Scale))
                    using (var rim = new Pen(Color.FromArgb(46, 255, 255, 255))) g.DrawPath(rim, pp);
            }
        }

        // Control Center tile fill, as in macOS: smoked glass in Dark Mode, bright frosted glass in light.
        internal static Color TileTint(bool blurred, int boost = 0)
        {
            if (Styles.ClearWidgets && blurred) return Theme.Light ? Color.FromArgb(Math.Min(255, 62 + boost), 246, 246, 249) : Color.FromArgb(Math.Min(255, 24 + boost), 0, 0, 0); // Clear widget style
            if (Theme.Light) return blurred ? Color.FromArgb(Math.Min(255, 150 + boost), 246, 246, 249) : Color.FromArgb(238, 242, 242, 246);
            return blurred ? Color.FromArgb(Math.Min(255, 96 + boost), 30, 30, 34) : Color.FromArgb(235, 36, 36, 40);
        }

        // Shared glass material (blurred backdrop, tint, sheen, rim). "dark": the Edit Controls surfaces, dark in both themes.
        internal static void DrawGlass(Graphics g, Rectangle rc, float radius, bool hot, int boost, Bitmap backdrop, Point backdropOrigin, bool dark = false)
        {
            // Inset half a pixel so the rim stays fully inside the tile and edges anti-alias cleanly.
            var rf = new RectangleF(rc.Left + 0.5f, rc.Top + 0.5f, rc.Width - 1, rc.Height - 1);
            using (GraphicsPath path = Layered.RoundedRect(rf, radius))
            {
                if (GpuSurface.Wanted) CcShadow.Draw(g, rc, radius); else CcShadow.Paint(g, rc, radius);

                // Blurred wallpaper through an anti-aliased texture fill (a clip region would leave jagged edges).
                if (backdrop != null)
                {
                    if (GpuSurface.Wanted) g.FillPath(CcShadow.Backdrop(backdrop, backdropOrigin), path);
                    else using (var tex = new TextureBrush(backdrop, WrapMode.Clamp))
                    {
                        tex.TranslateTransform(backdropOrigin.X, backdropOrigin.Y);
                        g.FillPath(tex, path);
                    }
                }
                bool blurred = backdrop != null || LiveBlur.On;
                Color fill = !dark ? TileTint(blurred, boost) : blurred ? Color.FromArgb(Math.Min(255, LaunchpadTint.A + boost), LaunchpadTint) : Color.FromArgb(235, 30, 32, 40);
                using (var tint = new SolidBrush(fill))
                    g.FillPath(tint, path);
                if (hot)
                    using (var hl = new SolidBrush(Color.FromArgb(22, 255, 255, 255)))
                        g.FillPath(hl, path);
                if (GlassRim.On) GlassRim.Draw(g, rf, radius, PanelRow.Scale, true);
                else using (var rim = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
                    g.DrawPath(rim, path);
            }
        }

        void DrawGlassChip(Graphics g, PanelRow r)
        {
            if (r.Glyph == "privacy") // camera / microphone / location in use: a pill sized to its content
            {
                if (CcPrivacy.Last.Count > 0)
                    CcPrivacy.Draw(g, CcPrivacy.Last, r.Rect, small, PanelRow.Scale, p => GlassBase(g, Rectangle.Round(p), p.Height / 2f, false));
                return;
            }
            GlassBase(g, r.Rect, r.Rect.Height / 2f, false);
            using (var b = new SolidBrush(Theme.Light ? Color.FromArgb(28, 28, 30) : Color.White))
            using (var f = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawStringAA(r.Text ?? "", small, b, r.Rect, f);
        }

        static int Sx(int v) { return (int)Math.Round(v * PanelRow.Scale); }

        // DrawString that first shrinks the font (min 60%) so the whole text fits the rectangle's width.
        static void DrawFit(Graphics g, string s, Font f, Brush b, Rectangle rc, StringFormat fmt)
        {
            if (string.IsNullOrEmpty(s)) return;
            float w = g.MeasureString(s, f, new PointF(0, 0), StringFormat.GenericTypographic).Width;
            if (w <= rc.Width || rc.Width <= 0) { g.DrawStringAA(s, f, b, rc, fmt); return; }
            float size = Math.Max(f.Size * 0.6f, f.Size * rc.Width / w * 0.97f);
            using (var sf = new Font(f.FontFamily, size, f.Style, f.Unit))
                g.DrawStringAA(s, sf, b, rc, fmt);
        }

        void DrawGlassTile(Graphics g, PanelRow r, bool hot)
        {
            Rectangle rc = r.Rect;
            bool light = Theme.Light;
            double t = Math.Max(0, Math.Min(1, r.Anim));
            bool card = rc.Height > Sx(CcLayout.Unit + 8); // 2x2: icon at the top, text at the bottom
            bool narrow = rc.Width < Sx(150);                // 2x1: as in macOS, the icon toggles and the text opens the menu
            if (!mediaBare) GlassBase(g, rc, card ? Sx(CcLayout.CardRadius) : rc.Height / 2f, hot);

            Color fg = light ? Color.FromArgb(28, 28, 30) : Color.White;
            int icS = Sx(40), pad = card ? Sx(16) : Sx(12), tx0 = card ? Sx(16) : Sx(58);
            Rectangle ic = new Rectangle(rc.Left + pad, card ? rc.Top + pad : rc.Top + (rc.Height - icS) / 2, icS, icS);
            Color iconOff = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255);
            // As in macOS: an active toggle is a white circle with the glyph in its accent colour, an inactive one a faint circle.
            // Dark Mode "on" turns the whole pill white instead, with black glyph and text.
            bool pill = r.WhiteWhenOn;
            Color ink = Color.FromArgb(28, 28, 30), accent = pill ? ink : CcGlyphs.Accent(r.Glyph);
            if (pill && t > 0.002 && !mediaBare)
                using (var white = new SolidBrush(Color.FromArgb((int)(248 * t), Color.White)))
                using (var shape = Layered.RoundedRect(new RectangleF(rc.Left + 0.5f, rc.Top + 0.5f, rc.Width - 1, rc.Height - 1), card ? Sx(CcLayout.CardRadius) : rc.Height / 2f))
                    g.FillPath(white, shape);
            Color iconFill = Lerp(iconOff, pill ? Color.FromArgb(0, 255, 255, 255) : Color.White, t);
            float press = CcGlyphs.PressScale(r.Key ?? r.Glyph);
            using (var b = new SolidBrush(iconFill)) g.FillEllipse(b, RectangleF.Inflate(ic, ic.Width * (press - 1) / 2, ic.Height * (press - 1) / 2));
            DrawGlyph(g, r.Glyph, ic, Lerp(fg, accent, t), press);
            if (pill) fg = Lerp(fg, ink, t);

            var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            // A two-word name with no status sits on two rows, like "System" / "Settings".
            string title = r.Text ?? "", sub = r.Sub ?? "";
            int space = title.IndexOf(' ');
            if (sub.Length == 0 && space > 0) { sub = title.Substring(space + 1); title = title.Substring(0, space); }
            bool noSub = sub.Length == 0;
            int textW = rc.Width - tx0 - Sx(8) - (r.Extra != null && !narrow && !card ? Sx(22) : 0);
            // Titles/subtitles shrink (down to 75%) before they would be cut with an ellipsis; layout scales with DPI.
            int th = Sx(20), sh = Sx(18);
            int ty = card ? rc.Bottom - Sx(noSub ? 36 : 52) : noSub ? rc.Top + (rc.Height - th) / 2 : rc.Top + Sx(12);
            using (var tb = new SolidBrush(fg))
                DrawFit(g, title, tileTitle, tb, new Rectangle(rc.Left + tx0, ty, textW, th), left);
            using (var sb = new SolidBrush(Color.FromArgb(light ? 150 : 175, fg)))
                DrawFit(g, sub, small, sb, new Rectangle(rc.Left + tx0, card ? rc.Bottom - Sx(32) : rc.Top + Sx(32), textW, sh), left);
            r.ExtraRect = Rectangle.Empty;
            if (r.Extra != null && (narrow || card))
                r.ExtraRect = card ? new Rectangle(rc.Left, ic.Bottom + Sx(8), rc.Width, rc.Bottom - ic.Bottom - Sx(8)) : Rectangle.FromLTRB(ic.Right + Sx(4), rc.Top, rc.Right, rc.Bottom);
            else if (r.Extra != null)
            {
                // chevron at the right edge: opens this tile's own panel (networks / devices)
                r.ExtraRect = new Rectangle(rc.Right - Sx(40), rc.Top, Sx(40), rc.Height);
                float cx = rc.Right - Sx(20), cy = rc.Top + rc.Height / 2f;
                using (var pen = new Pen(Color.FromArgb(light ? 150 : 190, fg), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                { g.DrawLine(pen, cx - 2.5f, cy - 5, cx + 2.5f, cy); g.DrawLine(pen, cx + 2.5f, cy, cx - 2.5f, cy + 5); }
            }
        }

        void DrawGlassRound(Graphics g, PanelRow r, bool hot)
        {
            Rectangle rc = r.Rect;
            if (!mediaBare) GlassBase(g, rc, rc.Height / 2f, hot);
            Color fg = Theme.Light ? Color.FromArgb(28, 28, 30) : Color.White;
            float cx = rc.Left + rc.Width / 2f, cy = rc.Top + rc.Height / 2f;
            double t = Math.Max(0, Math.Min(1, r.Anim)); // on: a white button with the glyph in its accent colour
            if (t > 0.002) using (var on = new SolidBrush(Color.FromArgb((int)(245 * t), Color.White))) g.FillEllipse(on, rc);
            Color accent = r.Glyph == "dark" ? Color.FromArgb(28, 28, 30) : CcGlyphs.Accent(r.Glyph);
            CcGlyphs.DrawTileIcon(g, r.Glyph, cx, cy, PanelRow.Scale * 1.15f * CcGlyphs.PressScale(r.Key ?? r.Glyph), Lerp(fg, accent, t));
        }

        void DrawGlassMedia(Graphics g, PanelRow r, bool hot)
        {
            Rectangle rc = r.Rect;
            bool light = Theme.Light;
            if (!mediaBare) GlassBase(g, rc, Sx(CcLayout.CardRadius), hot);
            Color fg = light ? Color.FromArgb(28, 28, 30) : Color.White;
            MediaInfo m = Feed.Media;
            var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            // Artwork placeholder top-left, title in the middle-left, controls along the bottom.
            if (!mediaBare) FillRound(g, new Rectangle(rc.Left + 18, rc.Top + 16, 44, 44), 10, Color.FromArgb(light ? 40 : 52, light ? 0 : 255, light ? 0 : 255, light ? 0 : 255));
            if (!mediaBare && m != null && m.Art != null)
            {
                var ar = new Rectangle(rc.Left + 18, rc.Top + 16, 44, 44);
                using (var gp = new System.Drawing.Drawing2D.GraphicsPath())
                {
                    gp.AddArc(ar.X, ar.Y, 20, 20, 180, 90); gp.AddArc(ar.Right - 20, ar.Y, 20, 20, 270, 90);
                    gp.AddArc(ar.Right - 20, ar.Bottom - 20, 20, 20, 0, 90); gp.AddArc(ar.X, ar.Bottom - 20, 20, 20, 90, 90);
                    gp.CloseFigure();
                    var oldClip = g.Clip; var oi = g.InterpolationMode;
                    g.SetClip(gp, System.Drawing.Drawing2D.CombineMode.Intersect);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    int sz = Math.Min(m.Art.Width, m.Art.Height);
                    g.DrawImage(m.Art, ar, (m.Art.Width - sz) / 2, (m.Art.Height - sz) / 2, sz, sz, GraphicsUnit.Pixel);
                    g.InterpolationMode = oi; g.Clip = oldClip;
                }
            }
            bool hasArtist = m != null && !string.IsNullOrEmpty(m.Artist);
            int tx = rc.Left + 72, tw = Math.Max(10, rc.Right - 18 - tx);
            using (var tb = new SolidBrush(fg))
            using (var ab = new SolidBrush(Color.FromArgb(150, fg)))
            {
                g.DrawStringAA(m != null && !string.IsNullOrEmpty(m.Title) ? m.Title : "Not Playing", tileTitle, tb, new Rectangle(tx, rc.Top + (hasArtist ? 16 : 26), tw, 22), left);
                if (hasArtist) g.DrawStringAA(m.Artist, tileTitle, ab, new Rectangle(tx, rc.Top + 38, tw, 22), left);
            }

            r.Hits.Clear();
            float by = rc.Bottom - 34, cx = rc.Left + rc.Width / 2f;
            bool playing = m != null && m.Playing;
            CcGlyphs.Draw(g, "backward", cx - 42, by, 1f, fg);
            CcGlyphs.Draw(g, playing ? "pause" : "play", cx, by, 1.05f, fg);
            CcGlyphs.Draw(g, "forward", cx + 42, by, 1f, fg);
            r.Hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle((int)cx - 62, (int)by - 18, 40, 36), () => MediaFeed.Previous()));
            r.Hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle((int)cx - 20, (int)by - 18, 40, 36), () => MediaFeed.TogglePlayPause()));
            r.Hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle((int)cx + 22, (int)by - 18, 40, 36), () => MediaFeed.Next()));
        }

        void DrawGlassSlider(Graphics g, PanelRow r, bool hot)
        {
            Rectangle rc = r.Rect;
            bool light = Theme.Light;
            if (!mediaBare) GlassBase(g, rc, Sx(CcLayout.CardRadius), false);
            Color fg = light ? Color.FromArgb(28, 28, 30) : Color.White;
            var lf = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
            using (var lb = new SolidBrush(fg))
                g.DrawStringAA(r.Text ?? "", tileTitle, lb, new Rectangle(rc.Left + 20, rc.Top + 8, rc.Width - (r.Off ? 130 : 40), 20), lf);
            if (r.Off)
            {
                using (var nb = new SolidBrush(Color.FromArgb(150, fg)))
                using (var nf = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Far })
                    g.DrawStringAA(r.Sub ?? "", tileTitle, nb, new Rectangle(rc.Right - 110, rc.Top + 8, 90, 20), nf);
                fg = Color.FromArgb(110, fg);
            }

            Rectangle tr = Track(r);
            FillRound(g, tr, tr.Height / 2f, light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(56, 255, 255, 255));
            int filled = r.Off ? 0 : (int)Math.Round(tr.Width * Math.Max(0, Math.Min(1, r.Value)));
            if (filled > 0)
                FillRound(g, new Rectangle(tr.Left, tr.Top, Math.Max(tr.Height, filled), tr.Height), tr.Height / 2f, light ? Color.FromArgb(215, 28, 28, 30) : Color.White);
            // Thin track as in the reference: small icon before it, large icon after it.
            float cy = tr.Top + tr.Height / 2f;
            float gs = PanelRow.Scale * 0.72f;
            CcGlyphs.Draw(g, r.Sun ? "sunmin" : "speaker", (rc.Left + tr.Left) / 2f + 1, cy, gs, fg);
            CcGlyphs.DrawLevelIcon(g, r.Sun, tr.Right + Sx(18), cy, gs * 1.1f, fg, r.Value);
            if (!r.Off) SliderKnob.Draw(g, tr, r.Value, dragging == r, PanelRow.Scale, light ? Color.FromArgb(215, 28, 28, 30) : Color.White, light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(56, 255, 255, 255), "row:" + r.Text, KnobFrame);
            if (r.Extra != null)
            {
                r.ExtraRect = new Rectangle(rc.Right - 14 - 30, (int)cy - 15, 30, 30);
                using (var eb = new SolidBrush(light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255)))
                    g.FillEllipse(eb, r.ExtraRect);
                CcGlyphs.Draw(g, "airplayaudio", r.ExtraRect.Left + 15, r.ExtraRect.Top + 15, 0.75f, fg);
            }
        }

        readonly List<GlassShape> glassShapes = new List<GlassShape>(); // what the live blur sits behind
        readonly List<Rectangle> cards = new List<Rectangle>();         // list panels: one glass tile per section
        const int CardGap = 10, CardRadius = 22;

        void RenderGlass()
        {
            glassShapes.Clear();
            using (Graphics g = Graphics.FromImage(content))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                Typography.Prepare(g);
                for (int i = 0; i < rows.Count; i++)
                {
                    PanelRow r = rows[i];
                    bool hot = i == hover && r.Interactive;
                    switch (r.Kind)
                    {
                        case RowKind.Chip: DrawGlassChip(g, r); break;
                        case RowKind.Tile: DrawGlassTile(g, r, hot); break;
                        case RowKind.Round: DrawGlassRound(g, r, hot); break;
                        case RowKind.Media: DrawGlassMedia(g, r, hot); break;
                        case RowKind.Slider: DrawGlassSlider(g, r, hot); break;
                    }
                }
            }
        }

        // SF Symbols "pencil": a slanted body with a pointed tip.
        static void DrawPencil(Graphics g, float cx, float cy, float s, Color c)
        {
            var state = g.Save();
            g.TranslateTransform(cx, cy); g.ScaleTransform(s, s); g.RotateTransform(45);
            using (var pen = new Pen(c, 1.4f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round })
            {
                g.DrawPolygon(pen, new[] { new PointF(-2.5f, -7), new PointF(2.5f, -7), new PointF(2.5f, 3.5f), new PointF(0, 7.5f), new PointF(-2.5f, 3.5f) });
                g.DrawLine(pen, -2.5f, -4, 2.5f, -4);
            }
            g.Restore(state);
        }

        static void DrawSafe(Graphics g, string s, Font f, Brush b, Rectangle rc, StringFormat fmt)
        {
            s = Typography.Safe(s);
            g.DrawStringAA(s, Typography.FontFor(f, s), b, rc, fmt);
        }

        static int TextWidth(Graphics g, string s, Font f, int max)
        {
            s = Typography.Safe(s);
            if (string.IsNullOrEmpty(s)) return 0;
            return Math.Min(max, (int)Math.Ceiling(g.MeasureString(s, Typography.FontFor(f, s), new PointF(0, 0), StringFormat.GenericTypographic).Width) + 2);
        }

        void RenderContent()
        {
            if (mediaFlat) return;
            if (content != null) content.Dispose();
            content = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb); // premultiplied = fastest to blit
            if (glass) { RenderGlass(); return; }

            bool light = Theme.Light; // white in light mode, dark grey in dark mode
            Color text = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 244);
            Color muted = light ? Color.FromArgb(125, 60, 60, 67) : Color.FromArgb(150, 235, 235, 245);
            Color accent = Color.FromArgb(10, 132, 255);
            Color hoverFill = light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(66, 255, 255, 255); // same grey as the menus, no blue

            using (Graphics g = Graphics.FromImage(content))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);

                // No panel body: each section is its own glass tile, drawn with Control Center's material and shadow.
                glassShapes.Clear();
                foreach (Rectangle card in cards) GlassBase(g, card, Math.Min(CardRadius, card.Height / 2f), false);

                var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                var right = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter };

                using (var textBrush = new SolidBrush(text))
                using (var mutedBrush = new SolidBrush(muted))
                using (var accentBrush = new SolidBrush(accent))
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        PanelRow r = rows[i];
                        Rectangle rc = r.Rect;
                        bool hot = i == hover && r.Interactive;
                        if (hot && (r.Kind == RowKind.Title || r.Kind == RowKind.Info || (r.Click != null && (r.Kind == RowKind.Big || r.Kind == RowKind.Custom)))) FillRound(g, rc, Sx(7), hoverFill); // switch rows too

                        switch (r.Kind)
                        {
                            case RowKind.Title:
                                g.DrawStringAA(r.Text, semibold, textBrush, new Rectangle(rc.Left + 6, rc.Top, rc.Width - 70, rc.Height), left);
                                if (r.Toggle.HasValue)
                                {
                                    r.ToggleRect = new Rectangle(rc.Right - 50, rc.Top + (rc.Height - 24) / 2, 42, 24);
                                    DrawSwitch(g, r.ToggleRect, r.Toggle.Value, light);
                                }
                                if (r.Menu) g.DrawStringAA(r.Sub ?? "", body, mutedBrush, new Rectangle(rc.Left + 6, rc.Top, rc.Width - 12, rc.Height), right);
                                break;

                            case RowKind.Big:
                                int pad = 0;
                                if (r.Avatar)
                                {
                                    int dia = rc.Height * 48 / 66;
                                    r.AvatarRect = new Rectangle(rc.Left + 6, rc.Top + (rc.Height - dia) / 2, dia, dia);
                                    Avatars.Draw(g, r.AvatarRect);
                                    pad = dia + 12;
                                }
                                if (r.Editable)
                                {
                                    int nameW = TextWidth(g, r.Text, big, rc.Width - pad - Sx(34));
                                    r.NameRect = new Rectangle(rc.Left + pad, rc.Top + 2, nameW + Sx(34), rc.Height * 46 / 66 - 2);
                                    if (hot)
                                    {
                                        FillRound(g, r.NameRect, 8, hoverFill);
                                        DrawPencil(g, r.NameRect.Right - Sx(15), r.NameRect.Top + r.NameRect.Height / 2f, PanelRow.Scale, muted);
                                    }
                                }
                                DrawSafe(g, r.Text, big, textBrush, new Rectangle(rc.Left + 6 + pad, rc.Top, rc.Width - 12 - pad, rc.Height * 46 / 66), left);
                                g.DrawStringAA(r.Sub, small, mutedBrush, new Rectangle(rc.Left + 8 + pad, rc.Top + rc.Height * 46 / 66, rc.Width - 16 - pad, rc.Height * 20 / 66), left);
                                break;

                            case RowKind.Info:
                                int labelW = TextWidth(g, r.Text, body, rc.Width / 2);
                                DrawSafe(g, r.Text, body, mutedBrush, new Rectangle(rc.Left + 6, rc.Top, labelW, rc.Height), left);
                                DrawSafe(g, r.Sub, body, textBrush, new Rectangle(rc.Left + 14 + labelW, rc.Top, rc.Width - 20 - labelW, rc.Height), right);
                                break;

                            case RowKind.Header:
                                g.DrawStringAA((r.Text ?? "").ToUpperInvariant(), header, mutedBrush, new Rectangle(rc.Left + 6, rc.Top + 4, rc.Width - 12, rc.Height - 4), left);
                                break;

                            case RowKind.Item:
                                if (hot) FillRound(g, rc, Sx(7), hoverFill);
                                if (r.Checked) DrawCheck(g, rc.Left + 16, rc.Top + rc.Height / 2f, text);
                                // The right-hand text takes the width it needs (up to 55%); the name gets the rest.
                                int subW = TextWidth(g, r.Sub, small, (rc.Width - 30) * 55 / 100);
                                DrawSafe(g, r.Text, body, textBrush, new Rectangle(rc.Left + 30, rc.Top, rc.Width - 38 - (subW == 0 ? 0 : subW + 8), rc.Height), left);
                                if (subW > 0) DrawSafe(g, r.Sub, small, mutedBrush, new Rectangle(rc.Right - 8 - subW, rc.Top, subW, rc.Height), right);
                                if (r.Spin) DrawSpinner(g, rc.Right - 18, rc.Top + rc.Height / 2f, muted);
                                break;

                            case RowKind.Button:
                                if (hot) FillRound(g, rc, Sx(7), hoverFill);
                                g.DrawStringAA(r.Text, body, textBrush, new Rectangle(rc.Left + 10, rc.Top, rc.Width - 20, rc.Height), left);
                                break;

                            case RowKind.Month:
                                DrawMonth(g, r, text, muted);
                                break;

                            case RowKind.Custom:
                                r.Paint(g, r, text, muted);
                                break;

                            case RowKind.Event:
                                if (hot) FillRound(g, rc, Sx(7), hoverFill);
                                DrawEvent(g, r, text, muted);
                                break;

                            case RowKind.Slider:
                                if (hot && !r.Off) FillRound(g, rc, Sx(7), hoverFill); // the same fill as every menu row
                                DrawSlider(g, r, accent, light);
                                break;

                            case RowKind.Tile:
                                if (r.Menu) DrawMenuRow(g, r, light, hot);
                                else DrawTile(g, r, light, hot);
                                break;

                            default: // a separator is the gap between two cards, or a thin line in a menu
                                if (r.Menu)
                                    using (var line = new Pen(light ? Color.FromArgb(38, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255)))
                                        g.DrawLine(line, rc.Left + 6, rc.Top + rc.Height / 2, rc.Right - 6, rc.Top + rc.Height / 2);
                                break;
                        }
                    }
                }
            }
        }

        // SF Symbols "checkmark": one rounded stroke.
        static void DrawCheck(Graphics g, float cx, float cy, Color c)
        {
            float k = PanelRow.Scale;
            using (var pen = new Pen(c, 1.8f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(cx - 5 * k, cy + 0.5f * k), new PointF(cx - 1.5f * k, cy + 4 * k), new PointF(cx + 5.5f * k, cy - 4 * k) });
        }

        static void FillRound(Graphics g, Rectangle r, float radius, Color c)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, p);
        }

        // macOS activity indicator: eight spokes, the bright one stepping round every 90 ms.
        static int SpinFrame { get { return (int)(Stopwatch.GetTimestamp() / (Stopwatch.Frequency * 9 / 100) % 8); } }
        int spinShown = -1;

        static void DrawSpinner(Graphics g, float cx, float cy, Color c)
        {
            int frame = SpinFrame;
            float k = PanelRow.Scale;
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                float dx = (float)Math.Cos(a) * k, dy = (float)Math.Sin(a) * k;
                using (var pen = new Pen(Color.FromArgb(255 - ((frame - i + 8) % 8) * 28, c), 2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLine(pen, cx + dx * 3.5f, cy + dy * 3.5f, cx + dx * 7f, cy + dy * 7f);
            }
        }

        static void DrawSwitch(Graphics g, Rectangle r, bool on, bool light)
        {
            Color track = on ? Color.FromArgb(52, 199, 89) : (light ? Color.FromArgb(70, 120, 120, 128) : Color.FromArgb(90, 120, 120, 128));
            FillRound(g, r, r.Height / 2f, track);
            int knob = r.Height - 4;
            int kx = on ? r.Right - knob - 2 : r.Left + 2;
            using (var shadow = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                g.FillEllipse(shadow, kx, r.Top + 3, knob, knob);
            g.FillEllipse(Brushes.White, kx, r.Top + 2, knob, knob);
        }

        // Track runs between the two speaker glyphs.
        static Rectangle SliderTrack(Rectangle row)
        {
            return new Rectangle(row.Left + 34, row.Top + (row.Height - 6) / 2, row.Width - 68, 6); // the same thin track as every other slider
        }

        void DrawSlider(Graphics g, PanelRow r, Color accent, bool light)
        {
            Rectangle track = SliderTrack(r.Rect);
            Color fillColor = accent;
            if (r.Card)
            {
                // Display / Sound card: rounded glass, label on top, thin white track underneath, no knob.
                FillRound(g, r.Rect, 24, light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255));
                using (var lb = new SolidBrush(light ? Color.FromArgb(255, 28, 28, 30) : Color.FromArgb(255, 245, 245, 250)))
                using (var lf = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
                    g.DrawStringAA(r.Off ? r.Text + " (" + r.Sub + ")" : r.Text ?? "", tileTitle, lb, new Rectangle(r.Rect.Left + 18, r.Rect.Top + 8, r.Rect.Width - 36, 20), lf);
                track = new Rectangle(track.Left, r.Rect.Top + 40, track.Width, 6);
                if (!light) fillColor = Color.White;
            }
            fillColor = light ? Color.FromArgb(215, 28, 28, 30) : Color.White; // one slider look everywhere
            Color restColor = light ? Color.FromArgb(50, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
            float rad = track.Height / 2f;
            FillRound(g, track, rad, restColor);

            int filled = r.Off ? 0 : (int)Math.Round(track.Width * Math.Max(0, Math.Min(1, r.Value)));
            if (filled > 0) FillRound(g, new Rectangle(track.Left, track.Top, Math.Max(track.Height, filled), track.Height), rad, fillColor);

            if (!r.Off) SliderKnob.Draw(g, track, r.Value, dragging == r, PanelRow.Scale, fillColor, restColor, "row:" + r.Text, KnobFrame);

            float cy = track.Top + track.Height / 2f;
            Color glyph = light ? Color.FromArgb(120, 60, 60, 67) : Color.FromArgb(170, 235, 235, 245);
            // The same SF Symbols as Control Center: sun.min / sun.max for brightness, speaker / speaker.wave for volume.
            CcGlyphs.Draw(g, r.Sun ? "sunmin" : "speaker0", r.Rect.Left + 16, cy, 0.7f, glyph);
            CcGlyphs.DrawLevelIcon(g, r.Sun, r.Rect.Right - 13, cy, 0.64f, glyph, r.Value); // clear of the knob at 100%
        }

        Bitmap onSurface; // content already copied into the surface: a fade frame then only changes the window opacity

        // One line per Control Center opening, so speed can be checked from dock.log.
        void LogOpen()
        {
            if (openLogged || !glass || rows.Count == 0 || openWatch == null) return;
            openLogged = true;
            Program.Log("CC open: screen capture " + capturedAt.ToString("0") + " ms, blur done " + blurredAt.ToString("0") + " ms, first full frame " + openWatch.Elapsed.TotalMilliseconds.ToString("0") + " ms, GPU rendering " + (GpuSurface.Wanted ? "on" : "off"));
        }

        // Draws the cached panel bitmap with the current spring scale/opacity and hands it to Windows.
        void Compose()
        {
            if (!IsHandleCreated || content == null) return;
            long perfAt = Perf == null ? 0 : Stopwatch.GetTimestamp();
            ComposeFrame();
            if (Perf != null && open.Value > 0.001) Perf.Frame(perfAt);
        }

        void ComposeFrame()
        {
            if (surface == null) surface = new Surface(Width, Height);
            if (media != null) { ComposeMedia(); return; }
            LiveBlur.Set(this, glassShapes); // one shape per tile or card

            float p = (float)Math.Max(0, open.Value);
            float alpha = Math.Max(0, Math.Min(1, p)); // menu-style fade: opacity only, no scaling
            float scale = 1f;
            float ox = anchor.X - Left, oy = Gutter;

            if (alpha < 0.999f && PopAnim.On && !(dragRow != null && dragActive))
            {
                scale = PopAnim.Scale(alpha, closing);
                surface.ScaleFrom(content, scale, ox, oy, PopAnim.Slide * (1 - alpha)); // grows out of the status-bar icon
                onSurface = null;
                LiveBlur.Transform(this, scale, ox, oy, -PopAnim.Slide * (1 - alpha));
                surface.Present(Handle, Left, Top, (byte)Math.Round(alpha * 255));
                if (!closing) LogOpen();
                return;
            }

            LiveBlur.Transform(this, 1, 0, 0, 0);
            if (GpuSurface.Wanted && !(dragRow != null && dragActive))
            {
                if (onSurface != content || surface == null) { using (Graphics sg = surface.Begin()) sg.DrawImageUnscaled(content, 0, 0); onSurface = content; }
                if (alpha >= 0.999f && tileFx != null && tileFx.Active) { tileFx.Apply(surface, 1, new Rectangle(0, 0, Width, Height)); onSurface = null; } // effects change the pixels: blit afresh next time
                surface.Present(Handle, Left, Top, (byte)Math.Round(alpha * 255));
                LogOpen();
                return;
            }
            onSurface = null;

            var m = new ColorMatrix { Matrix00 = 1, Matrix11 = 1, Matrix22 = 1, Matrix33 = alpha, Matrix44 = 1 };
            fade.SetColorMatrix(m);

            using (Graphics g = surface.Begin())
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.TranslateTransform(ox, oy);
                g.ScaleTransform(scale, scale);
                g.TranslateTransform(-ox, -oy);
                // Settled and fully opaque: a plain copy is much cheaper than a color-matrix blit.
                if (alpha >= 0.999f && Math.Abs(scale - 1f) < 0.0005f) g.DrawImageUnscaled(content, 0, 0);
                else g.DrawImage(content, new Rectangle(0, 0, Width, Height), 0, 0, Width, Height, GraphicsUnit.Pixel, fade);

                if (dragRow != null && dragActive)
                {
                    g.ResetTransform();
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    PanelRow t = DragTarget(dragNow);
                    if (t != null)
                        using (var path = Layered.RoundedRect(Rectangle.Inflate(t.Rect, 2, 2), 22))
                        using (var pen = new Pen(Color.FromArgb(230, 255, 255, 255), 2.5f))
                            g.DrawPath(pen, path);
                    // Lifted preview of the tile under the cursor, slightly translucent.
                    Rectangle src = dragRow.Rect;
                    Rectangle dst = new Rectangle(dragNow.X - dragFrom.X + src.X, dragNow.Y - dragFrom.Y + src.Y, src.Width, src.Height);
                    var gm = new ColorMatrix { Matrix00 = 1, Matrix11 = 1, Matrix22 = 1, Matrix33 = 0.82f, Matrix44 = 1 };
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetColorMatrix(gm);
                        g.DrawImage(content, dst, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                    }
                }
            }
            if (alpha >= 0.999f && tileFx != null && dragRow == null) tileFx.Apply(surface, 1, new Rectangle(0, 0, Width, Height));
            surface.Present(Handle, Left, Top);
            LogOpen();
        }

        // Panel rows and tiles react to the pointer like the desktop widgets: soft light, hand, press and spring back.
        PressFx tileFx;
        PressFx TileFx
        {
            get { return tileFx ?? (tileFx = new PressFx(this, TileArea, () => { if (!closing && open.Value >= 0.999) Compose(); }) { AlwaysHand = true, Flat = a => media != null || rows.Any(x => x.Kind == RowKind.Slider && (RectangleF)x.Rect == a), Radii = r => !glass ? Sx(7) : r.Height > Sx(CcLayout.Unit + 8) ? Sx(CcLayout.CardRadius) : Math.Min(r.Width, r.Height) / 2 }); }
        }

        RectangleF? TileArea(PointF p)
        {
            if (closing || rows.Any(x => x.DragId != null)) return null; // not while editing
            if (media != null)
            {
                Point at = Point.Round(p);
                foreach (var bar in media.Bars) if (bar.Hit.Contains(at)) return bar.Hit;
                if (media.Scrub.Contains(at)) return media.Scrub;
                if (media.Sheet == "focus") foreach (var h in media.Hits) if (h.Key.Contains(at)) return h.Key;
                return media.Volume.Contains(at) ? media.Volume : (RectangleF?)null;
            }
            foreach (PanelRow r in rows)
                if (r.Kind != RowKind.Month && r.Kind != RowKind.Custom && !r.Editable && r.Interactive && ((RectangleF)r.Rect).Contains(p)) return r.Rect;
            return null;
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (tileFx != null) tileFx.Leave(); }

        // ---------- animation + input polling ----------

        void Step()
        {
            ticks++;

            double dt = clock.Next();
            // Animated (the clock starts at the first frame, so a slow first paint doesn't eat the start), a plain 120/80 ms
            // fade when switched off, or instant with Reduce Motion.
            bool anim = PopAnim.On;
            double length = Motion.Reduced || (instant && !closing) ? 0 : anim ? (closing ? PopAnim.CloseMs : PopAnim.OpenMs) : (closing ? 80 : 120);
            if (animStarted || closing) animT += vd.Frame(dt) * 1000; // the first opening frame is time 0
            if (!animStarted) { if (!closing) animT = vd.Dt * 1000; /* the first frame is already visible */ animStarted = true; if (anim && !closing) fadeStart = animLast = fadeWatch.Elapsed.TotalMilliseconds; }
            double now = fadeWatch.Elapsed.TotalMilliseconds;
            double fadeT = length <= 0 ? 1 : Math.Max(0, Math.Min(1, (anim ? animT : now - fadeStart) / length));
            double was = open.Value;
            open.Value = closing ? (1 - fadeT) * (anim ? closeFrom : 1) : 1 - Math.Pow(1 - fadeT, 3);
            bool settled = fadeT >= 1;
            if (!settled) PopAnim.Touch();

            if (closing && open.Value < 0.04)
            {
                if (Perf != null) { Perf.End(vd.Dt); Perf = null; }
                Close();
                return;
            }

            bool tilesMoved = StepTiles(dt);
            tilesMoved |= StepLayout(dt);
            if (tilesMoved) RenderContent();
            bool playerMoved = StepMedia(dt);
            // "was": the landing frame is drawn too. Nothing is redrawn while the panel just sits there.
            if (!settled || open.Value != was || dragging != null || tilesMoved) Compose();
            if (Perf != null && settled && !closing) { Perf.End(vd.Dt); Perf = null; }
            if (animLast > 0 && !closing)
            {
                // One line per animated opening, so smoothness can be checked from dock.log.
                if (animFrames++ > 0) animMaxGap = Math.Max(animMaxGap, now - animLast);
                animMaxDraw = Math.Max(animMaxDraw, fadeWatch.Elapsed.TotalMilliseconds - now);
                animLast = now;
                if (settled)
                {
                    Program.Log((glass ? "CC" : "Panel") + " anim: " + animFrames + " frames in " + (now - fadeStart).ToString("0") + " ms, longest gap " + animMaxGap.ToString("0.0") + " ms, slowest frame " + animMaxDraw.ToString("0.0") + " ms, refresh " + (vd.Dt * 1000).ToString("0.0") + " ms");
                    animLast = 0;
                }
            }
            if (settled && Landed != null && !closing) { Action read = Landed; Landed = null; read(); }
            if (settled && heldRows != null && !closing) SetRows(heldRows);
            if (settled && dragging == null && !tilesMoved && !playerMoved) { if (vd.Active) vd.Sleep(); timer.Interval = 15; if (!timer.Enabled) timer.Start(); }
            else if (!vd.Active) { timer.Stop(); vd.Wake(); } // moving: one step per refresh of this monitor

            if (settled && !closing && rows.Any(r => r.Spin) && spinShown != SpinFrame) { spinShown = SpinFrame; RenderContent(); Compose(); }

            if (settled || ticks % 2 == 0) PollInput(); // every tick once idle, so a quick tap outside is not missed
        }

        // Glass layout: rows glide to their new place and size (soft ease-out) after a reorder, resize or add/remove.
        bool StepLayout(double dt)
        {
            if (!glass) return false;
            bool moved = false;
            double k = 1 - Math.Exp(-Math.Min(dt, 0.05) * 11); // gentle ease-out so resizes and moves settle softly
            foreach (PanelRow r in rows)
            {
                if (!r.HasShown || r.Fixed.IsEmpty) continue;
                RectangleF t = r.Fixed, s = r.Shown;
                if (Math.Abs(t.X - s.X) + Math.Abs(t.Y - s.Y) + Math.Abs(t.Width - s.Width) + Math.Abs(t.Height - s.Height) < 0.6f) s = t;
                else
                {
                    s = new RectangleF(s.X + (t.X - s.X) * (float)k, s.Y + (t.Y - s.Y) * (float)k, s.Width + (t.Width - s.Width) * (float)k, s.Height + (t.Height - s.Height) * (float)k);
                    moved = true;
                }
                r.Shown = s;
                r.Rect = new Rectangle(Gutter + (int)Math.Round(s.X), Gutter + (int)Math.Round(s.Y), (int)Math.Round(s.Width), (int)Math.Round(s.Height));
            }
            return moved;
        }

        // Eases each tile's colour toward its on/off state. Returns true while any tile is still moving.
        bool iconsMoving; // one more redraw after the last animated frame
        bool StepTiles(double dt)
        {
            bool icons = CcGlyphs.IconsMoving, moved = icons || iconsMoving;
            iconsMoving = icons;
            foreach (PanelRow r in rows)
            {
                if (r.Kind != RowKind.Tile && r.Kind != RowKind.Round) continue;
                double target = r.Active ? 1 : 0;
                if (Math.Abs(target - r.Anim) < 0.002) { r.Anim = target; continue; }
                r.Anim += (target - r.Anim) * (1 - Math.Exp(-dt * 14)); // about a quarter second
                moved = true;
            }
            return moved;
        }

        static Color Lerp(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                                  (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // A macOS menu row: round icon (filled with its colour when on), title, small grey subtitle.
        void DrawMenuRow(Graphics g, PanelRow r, bool light, bool hot)
        {
            Rectangle rc = r.Rect;
            double t = Math.Max(0, Math.Min(1, r.Anim));
            if (hot) FillRound(g, rc, Sx(7), light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(66, 255, 255, 255)); // the same fill as every menu row
            Color fg = light ? Color.FromArgb(255, 28, 28, 30) : Color.FromArgb(255, 245, 245, 250);
            Color muted = light ? Color.FromArgb(150, 60, 60, 67) : Color.FromArgb(150, 235, 235, 245);
            int d = Sx(28);
            var ic = new Rectangle(rc.Left + Sx(6), rc.Top + (rc.Height - d) / 2, d, d);
            using (var b = new SolidBrush(Lerp(light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255), CcGlyphs.Accent(r.Glyph), t))) g.FillEllipse(b, ic);
            DrawGlyph(g, r.Glyph, ic, Lerp(fg, Color.White, t), CcGlyphs.PressScale(r.Key ?? r.Glyph));
            int x = ic.Right + Sx(10), w = rc.Right - x - Sx(6);
            using (var one = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var tb = new SolidBrush(fg))
            using (var sb = new SolidBrush(muted))
            {
                g.DrawStringAA(r.Text, body, tb, string.IsNullOrEmpty(r.Sub) ? new Rectangle(x, rc.Top, w, rc.Height) : new Rectangle(x, rc.Top + Sx(3), w, Sx(19)), one);
                g.DrawStringAA(r.Sub ?? "", small, sb, new Rectangle(x, rc.Top + Sx(21), w, Sx(18)), one);
            }
        }

        // Control Center pill: rounded tile, round icon, title and subtitle. Colours cross-fade with Anim.
        void DrawTile(Graphics g, PanelRow r, bool light, bool hot = false)
        {
            Rectangle rc = r.Rect;
            double t = Math.Max(0, Math.Min(1, r.Anim));

            Color offFill = light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255);
            // As in the reference, only Dark Mode turns the whole pill white; the others keep the glass and light up the icon.
            // Dark Mode "on" pill contrasts with the panel: dark on the white panel, light on the dark grey one.
            Color onFill = r.WhiteWhenOn ? (light ? Color.FromArgb(255, 44, 44, 46) : Color.FromArgb(255, 245, 245, 250)) : offFill;
            FillRound(g, rc, rc.Height / 2f, Lerp(offFill, onFill, t));
            if (hot) FillRound(g, rc, rc.Height / 2f, light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255)); // same grey hover as the menus

            Rectangle ic = new Rectangle(rc.Left + 14, rc.Top + (rc.Height - 36) / 2, 36, 36);
            Color iconOff = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
            Color iconOn = CcGlyphs.Accent(r.Glyph);
            Color glyphOff = light ? Color.FromArgb(255, 28, 28, 30) : Color.FromArgb(255, 245, 245, 250);
            Color textOff = light ? Color.FromArgb(255, 28, 28, 30) : Color.FromArgb(255, 245, 245, 250);
            Color textOn = r.WhiteWhenOn ? (light ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 28, 28, 30)) : textOff;
            Color subOff = light ? Color.FromArgb(150, 60, 60, 67) : Color.FromArgb(150, 235, 235, 245);
            Color subOn = r.WhiteWhenOn ? (light ? Color.FromArgb(200, 255, 255, 255) : Color.FromArgb(170, 28, 28, 30)) : subOff;

            Color iconFill = Lerp(iconOff, iconOn, t);
            float press = CcGlyphs.PressScale(r.Key ?? r.Glyph);
            using (var b = new SolidBrush(iconFill)) g.FillEllipse(b, RectangleF.Inflate(ic, ic.Width * (press - 1) / 2, ic.Height * (press - 1) / 2));
            DrawGlyph(g, r.Glyph, ic, Lerp(glyphOff, Color.White, t), press);

            var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using (var tb = new SolidBrush(Lerp(textOff, textOn, t)))
                g.DrawStringAA(r.Text, tileTitle, tb, new Rectangle(rc.Left + 58, string.IsNullOrEmpty(r.Sub) ? rc.Top + (rc.Height - 20) / 2 : rc.Top + 12, rc.Width - 66, 20), left);
            using (var sb = new SolidBrush(Lerp(subOff, subOn, t)))
                g.DrawStringAA(r.Sub ?? "", small, sb, new Rectangle(rc.Left + 58, rc.Top + 32, rc.Width - 66, 18), left);
        }

        static void DrawGlyph(Graphics g, string glyph, Rectangle ic, Color c, float press)
        {
            CcGlyphs.DrawTileIcon(g, glyph, ic.Left + ic.Width / 2f, ic.Top + ic.Height / 2f, ic.Width / 36f * press, c);
        }

        void PollInput()
        {
            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            var screen = new Point(p.X, p.Y);

            bool escape = (Win32.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            if (media != null && !closing)
            {
                wasEscape = escape; wasDown = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Win32.GetAsyncKeyState(0x02) & 0x8000) != 0;
                MediaPoll(screen, wasDown, escape);
                return;
            }
            if (escape && !wasEscape && nameEditor == null) BeginClose();
            wasEscape = escape;

            bool down = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Win32.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (down && !wasDown && !Bounds.Contains(screen) && screen.Y >= barHeight) BeginClose();
            wasDown = down;

            if (dragging != null) return;
            if (!closing && !Opening && unchecked(Environment.TickCount - syncedAt) >= 200)
            {
                syncedAt = Environment.TickCount;
                bool changed = false;
                foreach (PanelRow r in rows) if (r.Sync != null) changed |= r.Sync();
                if (changed) { RenderContent(); Compose(); }
            }
            int index = -1;
            if (Bounds.Contains(screen) && open.Value > 0.9 && !Opening)
            {
                Point local = PointToClient(screen);
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Interactive && rows[i].Rect.Contains(local)) { index = i; break; }
            }
            if (index != hover)
            {
                hover = index;
                RenderContent();
                Compose();
            }
        }

        // ---------- mouse ----------

        void KnobFrame() { if (!IsDisposed && !closing) { RenderContent(); Compose(); } }

        void SetSlider(PanelRow r, int x)
        {
            Rectangle track = Track(r);
            r.Value = Math.Max(0, Math.Min(1, (x - track.Left) / (double)track.Width));
            if (r.ValueChanged != null) r.ValueChanged(r.Value);
            RenderContent();
            Compose();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            TileFx.Down(e.Location);
            if (media != null) { MediaMouseDown(e.Location); return; }
            for (int i = rows.Count - 1; i >= 0; i--) // press-in on the tile under the mouse
                if (rows[i].Rect.Contains(e.Location))
                {
                    if (rows[i].Kind == RowKind.Tile || rows[i].Kind == RowKind.Round) { CcGlyphs.Press(rows[i].Key ?? rows[i].Glyph); RenderContent(); Compose(); }
                    break;
                }
            foreach (PanelRow r in rows)
            {
                if (r.Kind == RowKind.Slider && !r.Off && r.Rect.Contains(e.Location) && !(r.Extra != null && r.ExtraRect.Contains(e.Location)) && !CardOpens(r, e.Location))
                {
                    dragging = r;
                    Capture = true;
                    SetSlider(r, e.X);
                    return;
                }
            }
            // Edit mode: pressing a draggable tile (not one of its small buttons) may start a reorder drag.
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                PanelRow r = rows[i];
                if (!r.Rect.Contains(e.Location)) continue;
                if (r.Resize != null)
                {
                    resizeRow = r; resizeFrom = e.Location; Capture = true;
                    r.Resize(0, 0, false);
                    return;
                }
                if (r.DragId != null)
                {
                    dragRow = r; dragFrom = e.Location; dragNow = e.Location; dragActive = false;
                    Capture = true;
                }
                return;
            }
        }

        PanelRow DragTarget(Point p)
        {
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                PanelRow r = rows[i];
                if (r.DragId != null && r.DragId != dragRow.DragId && r.Rect.Contains(p)) return r;
            }
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            TileFx.Move(e.Location);
            if (media != null) // sliders in an expanded card follow the held pointer
            {
                if (e.Button == MouseButtons.Left && (media.Scrubbing || media.Voluming || media.Dragging >= 0)) MediaDrag(e.X);
                return;
            }
            if (dragging != null) SetSlider(dragging, e.X);
            if (resizeRow != null) resizeRow.Resize(e.X - resizeFrom.X, e.Y - resizeFrom.Y, false);
            if (dragRow != null)
            {
                dragNow = e.Location;
                if (!dragActive && (Math.Abs(e.X - dragFrom.X) > 6 || Math.Abs(e.Y - dragFrom.Y) > 6)) dragActive = true;
                if (dragActive) Compose();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            CcGlyphs.Release();
            if (tileFx != null) tileFx.Up();
            if (media != null) { if (e.Button == MouseButtons.Left) MediaMouseUp(e.Location); return; }
            if (resizeRow != null)
            {
                PanelRow rr = resizeRow;
                resizeRow = null; Capture = false;
                rr.Resize(e.X - resizeFrom.X, e.Y - resizeFrom.Y, true);
                return;
            }
            if (dragRow != null)
            {
                PanelRow src = dragRow;
                bool was = dragActive;
                dragRow = null; dragActive = false; Capture = false;
                if (was)
                {
                    PanelRow t = null;
                    for (int i = rows.Count - 1; i >= 0; i--)
                        if (rows[i].DragId != null && rows[i].DragId != src.DragId && rows[i].Rect.Contains(e.Location)) { t = rows[i]; break; }
                    if (t != null && src.Drop != null) src.Drop(t.DragId);
                    else { RenderContent(); Compose(); }
                    return;
                }
            }
            if (dragging != null)
            {
                dragging = null;
                Capture = false;
                RenderContent(); // the knob goes back to its resting shape
                Compose();
                return;
            }
            if (e.Button != MouseButtons.Left && !(glass && e.Button == MouseButtons.Right)) return;

            for (int ri = rows.Count - 1; ri >= 0; ri--) // topmost first: edit-mode buttons sit over their tile
            {
                PanelRow r = rows[ri];
                if (glass && !CcEditor.Active && SheetOpens(r, e.Location, e.Button == MouseButtons.Right)) { ExpandSheet(r); return; }
                if (e.Button != MouseButtons.Left) continue;
                if (CardOpens(r, e.Location)) { ExpandMedia(r); return; }
                if (r.Extra != null && r.ExtraRect.Contains(e.Location)) { BeginClose(); r.Extra(); return; }
                foreach (var h in r.Hits)
                    if (h.Key.Contains(e.Location)) { h.Value(); RenderContent(); Compose(); return; }
                if (r.Kind == RowKind.Media && r.DragId == null && r.Rect.Contains(e.Location)) { ExpandMedia(r); return; }
                if (r.Toggle.HasValue && r.ToggleRect.Contains(e.Location))
                {
                    r.Toggle = !r.Toggle.Value;
                    if (r.Toggled != null) r.Toggled(r.Toggle.Value);
                    RenderContent();
                    Compose();
                    return;
                }
                if (r.Editable && r.Rect.Contains(e.Location)) { ClickProfile(r, e.Location); return; }
                if (r.Click != null && r.Rect.Contains(e.Location))
                {
                    Action click = r.Click;
                    if (r.KeepOpen)
                    {
                        click();
                        if (r.Kind == RowKind.Tile || r.Kind == RowKind.Round) CcGlyphs.Animate(r.Glyph, r.Active);
                        RenderContent();
                        Compose();
                    }
                    else
                    {
                        BeginClose();
                        click();
                    }
                    return;
                }
            }
        }
    }

    // Builds the content for each status icon and fills in slow data (networks, devices) in the background.
    static partial class Panels
    {
        const int Width = 330;
        static int Sx(int v) { return (int)Math.Round(v * PanelRow.Scale); }

        // Raised when a panel asks for another panel (Control Center -> Wi-Fi, for example).
        public static event Action<string> Navigate;

        static Action Open(string target)
        {
            return () => { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
        }

        static Action Go(string id)
        {
            return () => { if (Navigate != null) Navigate(id); };
        }

        public static GlassPanel Create(string id, Point anchor, int barHeight, Action closed)
        {
            PanelRow.Scale = id == "control" ? CcScale(anchor) : Math.Max(1f, Dpi.Of(new Rectangle(anchor, new Size(1, 1))));
            PanelPerf perf = PanelPerf.Begin(id + " open");
            PopAnim.Touch(); // from the click on, slow housekeeping waits
            List<PanelRow> rows;
            switch (id)
            {
                case "wifi": rows = new List<PanelRow> { PanelRow.Title("Wi-Fi"), PanelRow.Info("Status", "Scanning...") }; break;
                case "bluetooth": rows = new List<PanelRow> { PanelRow.Title("Bluetooth"), PanelRow.Info("Status", "Checking...") }; break;
                case "sound": rows = SoundRows(null, null, null); break;
                case "battery": rows = BatteryRows(); break;
                case "control": rows = new List<PanelRow>(); break;
                case "localsend": rows = new List<PanelRow> { PanelRow.Title("LocalSend"), PanelRow.Info("Status", "Looking for devices...") }; break;
                case "airdrop": rows = AirDropRows(); break;
                case "cast": rows = new List<PanelRow> { PanelRow.Title("Screen Mirroring"), PanelRow.Info("Status", "Looking for displays...") }; break;
                case "nightlight": rows = NightLightRows(); break;
                case "accessibility": rows = AccessibilityRows(); break;
                case "hearing": rows = HearingRows(); break;
                case "clock": case "worldclock": case "weather": rows = new List<PanelRow>(); break;
                default: rows = ProfileRows(); break;
            }

            var panel = new GlassPanel(id == "control" ? Sx(CcLayout.Width) : id == "weather" ? Sx(Width) : Width, rows, anchor, barHeight, closed);
            if (id == "control") { PanelRow.Scale = CcScale(anchor); panel.EnableGlass(); } // the constructor set the screen's scale
            panel.Perf = perf; panel.PerfName = id;

            // Remembered values go in before the window shows, so its first frame is the full panel at its final size; the
            // live pass (scans, WMI, radios) then waits until the opening has landed.
            bool full = false;
            if (id == "clock") { panel.SetRows(panel.CalendarRows()); panel.Landed = panel.CalendarLoad; } // events are read once the opening has landed
            if (id == "worldclock") { panel.SetRows(panel.ClockRows()); full = true; if (ClockCities.TimeOpens == "both") panel.Landed = panel.CalendarLoad; }
            try
            {
                if (id == "weather") { WeatherFeed.Ensure(); panel.SetRows(panel.WeatherRows()); full = true; }
                List<PanelRow> cached = CachedRows(id, panel);
                if (cached != null) { panel.SetRows(cached); full = true; }
            }
            catch (Exception ex) { Program.Log(ex); }
            Action live = null;
            if (id == "wifi") live = () => { Background(panel, () => WifiRows(panel)); Background(panel, () => WifiRows(panel, true)); }; // cached list at once, fresh scan after
            else if (id == "bluetooth") live = () => Background(panel, () => BluetoothRows(panel));
            else if (id == "nightlight" && NightLight.NeedsRead) { full = true; live = () => Background(panel, () => { NightLight.ReadActual(); return NightLightRows(); }); }
            else if (id == "sound") live = () => Background(panel, () => SoundDeviceRows(panel));
            else if (id == "battery" && LenovoShortcutsOn && Lenovo.IsLenovoPc) live = () => Background(panel, () => { ReadBarCharge(); return BatteryRows(); });
            else if (id == "control") live = () => Background(panel, () => ControlRows(panel));
            else if (id == "localsend") live = () => Background(panel, () => LocalSendRows(panel));
            else if (id == "airdrop") live = () => AirDropLive(panel);
            else if (id == "cast") live = () => { Background(panel, () => CastRows(panel)); Task.Run(() => CastScan(panel, 25)); };
            if (live != null) { if (full) panel.Landed = live; else live(); }
            return panel;
        }

        // What was last read for a panel (null: nothing yet).
        static List<PanelRow> CachedRows(string id, GlassPanel panel)
        {
            if (id == "control") return ccWarm ? ControlRows(panel, true) : null;
            if (id == "wifi") return wifiSeen != null ? WifiRows(panel, false, true) : null;
            if (id == "bluetooth") return btSeen != null ? BluetoothRows(panel, true) : null;
            if (id == "sound") return soundSeen != null ? SoundRows(panel, soundSeen.Item1, soundSeen.Item2) : null;
            if (id == "localsend") return LocalSend.Node != null ? LocalSendRows(panel, true) : null;
            if (id == "cast") return castSeen != null ? CastRows(panel, true) : null;
            return null;
        }

        static volatile Tuple<bool?, List<WifiNetwork>> wifiSeen;
        static volatile Tuple<bool?, List<BtDevice>, List<string>> btSeen;
        static volatile Tuple<List<KeyValuePair<string, string>>, string> soundSeen;

        // Builds each panel once without showing it, one at a time after startup: code, fonts and glyphs are then ready for
        // the first real opening. Nothing is kept.
        public static void PrewarmPanels(Func<Point> anchor, int barHeight)
        {
            string[] ids = { "control", "wifi", "bluetooth", "sound", "battery", "profile", "localsend", "nightlight", "cast", "clock", "worldclock", "weather" };
            int next = 0;
            var t = new System.Windows.Forms.Timer { Interval = 8000 };
            t.Tick += (s, e) =>
            {
                t.Interval = 900;
                if (PopAnim.Busy) return;
                string id = ids[next++];
                if (next >= ids.Length) { t.Stop(); t.Dispose(); }
                try
                {
                    Point at = anchor();
                    PanelRow.Scale = Math.Max(1f, Dpi.Of(new Rectangle(at, new Size(1, 1))));
                    List<PanelRow> rows = id == "battery" ? BatteryRows() : id == "profile" ? ProfileRows() : id == "nightlight" ? NightLightRows() : new List<PanelRow>();
                    using (var panel = new GlassPanel(id == "control" ? Sx(CcLayout.Width) : id == "weather" ? Sx(Width) : Width, rows, at, barHeight, null))
                    {
                        if (id == "control") { PanelRow.Scale = CcScale(at); panel.EnableGlass(); }
                        List<PanelRow> cached = CachedRows(id, panel);
                        if (id == "clock") cached = panel.CalendarRows();
                        if (id == "worldclock") cached = panel.ClockRows();
                        if (id == "weather") cached = panel.WeatherRows();
                        if (cached != null) panel.SetRows(cached);
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
            };
            t.Start();
        }

        static void Background(GlassPanel panel, Func<List<PanelRow>> build)
        {
            Task.Run(() =>
            {
                List<PanelRow> rows;
                try { rows = build(); } catch (Exception ex) { Program.Log(ex); return; }
                try
                {
                    if (!panel.IsDisposed) panel.BeginInvoke(new Action(() => panel.SetRows(rows)));
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
        }

        // True for panels that are opened from another panel rather than from their own status icon.
        public static bool IsSub(string id) { return id == "localsend" || id == "airdrop" || id == "nightlight" || id == "cast" || id == "accessibility" || id == "hearing" || id == "worldclock"; }


        static volatile Tuple<string, int> castSeen; // connected wireless display (or null), display topology

        static readonly KeyValuePair<string, int>[] CastModes =
        {
            new KeyValuePair<string, int>("Duplicate", Mirror.Clone), new KeyValuePair<string, int>("Extend", Mirror.Extend),
            new KeyValuePair<string, int>("Second screen only", Mirror.External), new KeyValuePair<string, int>("PC screen only", Mirror.Internal)
        };

        // Screen Mirroring: the connected display, the wireless displays in range, and the display mode (Duplicate / Extend / ...).
        static List<PanelRow> CastRows(GlassPanel panel, bool cached = false)
        {
            string linked; int mode;
            if (cached && castSeen != null) { linked = castSeen.Item1; mode = castSeen.Item2; }
            else { linked = Mirror.ConnectedName(); mode = Mirror.Mode(); castSeen = Tuple.Create(linked, mode); }

            var rows = new List<PanelRow>();
            rows.Add(PanelRow.Title("Screen Mirroring"));
            if (linked != null)
            {
                PanelRow cur = PanelRow.Item(linked, "Disconnect", true, null);
                cur.KeepOpen = true;
                cur.Click = () =>
                {
                    cur.Sub = "Disconnecting...";
                    Task.Run(() => { Mirror.Disconnect(); System.Threading.Thread.Sleep(900); Background(panel, () => CastRows(panel)); });
                };
                rows.Add(cur);
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Header("Displays"));
            List<MirrorDevice> found = Mirror.Devices();
            foreach (MirrorDevice dev in found.Take(8))
            {
                bool on = dev.Name == linked;
                rows.Add(PanelRow.Item(dev.Name, on ? "Connected" : "Connect", on, Mirror.OpenConnect));
            }
            if (found.Count == 0)
            {
                if (Mirror.Scanning)
                {
                    PanelRow looking = PanelRow.Item("Looking for displays...", null, false, null);
                    looking.Spin = true;
                    rows.Add(looking);
                }
                else rows.Add(PanelRow.Info("No displays found", "Turn on the display and its wireless mode"));
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Header("Display mode"));
            foreach (KeyValuePair<string, int> m in CastModes)
            {
                int topology = m.Value;
                PanelRow item = PanelRow.Item(m.Key, null, mode == topology, null);
                item.KeepOpen = true;
                item.Click = () => Task.Run(() => { Mirror.SetMode(topology); System.Threading.Thread.Sleep(700); Background(panel, () => CastRows(panel)); });
                rows.Add(item);
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Connect to a wireless display...", Mirror.OpenConnect));
            rows.Add(PanelRow.Button("Display Settings...", Open("ms-settings:display")));
            return rows;
        }

        // Watches for wireless displays while the panel is open: refreshes the list as they appear, stops with the panel or after `seconds`.
        static void CastScan(GlassPanel panel, int seconds)
        {
            int scan = Mirror.Start(), seen = -1;
            var watch = Stopwatch.StartNew();
            while (!panel.IsDisposed && Mirror.Current(scan) && watch.Elapsed.TotalSeconds < seconds)
            {
                if (seen != Mirror.Version) { seen = Mirror.Version; Background(panel, () => CastRows(panel, true)); }
                System.Threading.Thread.Sleep(500);
            }
            Mirror.Stop(scan);
            if (!panel.IsDisposed) Background(panel, () => CastRows(panel));
        }

        static PanelRow CastTile()
        {
            string linked = castSeen != null ? castSeen.Item1 : null;
            return PanelRow.Tile("Mirroring", linked ?? "", "mirror", linked != null, true, Go("cast"));
        }

        // Quick pass (multicast, ~1 s) shows the list straight away; the subnet scan then runs behind it and refreshes the list.
        static List<PanelRow> LocalSendRows(GlassPanel panel, bool scan = false)
        {
            LocalSendNode n = LocalSend.Node;
            var rows = new List<PanelRow>();
            if (n == null) { rows.Add(PanelRow.Title("LocalSend")); rows.Add(PanelRow.Info("Status", LocalSend.Status)); return rows; }
            rows.Add(PanelRow.Title("LocalSend", n.ReceiveEnabled, on => n.ReceiveEnabled = on));
            if (!scan)
            {
                n.Discover(false);
                System.Threading.Thread.Sleep(1200);
                Task.Run(() =>
                {
                    try { n.Discover(true); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    try { if (!panel.IsDisposed) panel.BeginInvoke(new Action(() => panel.SetRows(LocalSendRows(panel, true)))); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                });
            }
            List<LsPeer> peers = n.Peers();
            rows.Add(PanelRow.Header("↓ RECEIVE"));
            rows.Add(PanelRow.Info("This device", n.Alias));
            string leaf = System.IO.Path.GetFileName(n.SaveDir.TrimEnd('\\', '/'));
            rows.Add(PanelRow.Item("Save to  (change...)", string.IsNullOrEmpty(leaf) ? n.SaveDir : leaf, false, LocalSend.ChooseFolder));
            PanelRow auto = PanelRow.Item("Autosave incoming files", "no prompt", LocalSend.AutoAccept, null);
            auto.KeepOpen = true;
            auto.Click = () => { LocalSend.AutoAccept = !LocalSend.AutoAccept; Background(panel, () => LocalSendRows(panel, true)); };
            rows.Add(auto);
            if (!n.ReceiveEnabled) rows.Add(PanelRow.Info("Receiving", "Off (switch above)"));
            rows.Add(PanelRow.Separator());
            int pend; lock (LocalSend.Pending) pend = LocalSend.Pending.Count;
            rows.Add(PanelRow.Header(pend > 0 ? "↑ SEND " + pend + (pend == 1 ? " FILE TO" : " FILES TO") : "↑ SEND TO"));
            if (pend > 0)
            {
                PanelRow clr = PanelRow.Item("Clear selected files", "", false, null);
                clr.KeepOpen = true;
                clr.Click = () => { lock (LocalSend.Pending) LocalSend.Pending.Clear(); Background(panel, () => LocalSendRows(panel, true)); };
                rows.Add(clr);
            }
            if (peers.Count == 0) rows.Add(PanelRow.Info("None found", "Open LocalSend on iPhone, iPad or Mac"));
            foreach (LsPeer p in peers.Take(8))
            {
                LsPeer peer = p;
                rows.Add(PanelRow.Item(peer.Alias, peer.Ip + (string.IsNullOrEmpty(peer.Model) ? "" : "  " + peer.Model), false, () => { if (pend > 0) LocalSend.SendPending(peer); else LocalSend.PickAndSend(peer); }));
            }
            rows.Add(PanelRow.Separator());
            PanelRow rescan = PanelRow.Button("Rescan", null);
            rescan.KeepOpen = true;
            rescan.Click = () => Background(panel, () => LocalSendRows(panel));
            rows.Add(rescan);
            if (!string.IsNullOrEmpty(LocalSend.Status)) rows.Add(PanelRow.Info("Last", LocalSend.Status));
            return rows;
        }

        static List<PanelRow> WifiRows(GlassPanel panel, bool rescan = false, bool cached = false)
        {
            Tuple<bool?, List<WifiNetwork>> seen = cached ? wifiSeen : null;
            bool? radio = seen != null ? seen.Item1 : DeviceFeed.RadioOn("WiFi");
            List<WifiNetwork> networks = seen != null ? seen.Item2 : radio == false ? new List<WifiNetwork>() : Wifi.Scan(rescan);
            wifiSeen = Tuple.Create(radio, networks);
            WifiNetwork current = networks.FirstOrDefault(n => n.Connected);

            var rows = new List<PanelRow>();
            rows.Add(PanelRow.Title("Wi-Fi", radio, on => Task.Run(() =>
            {
                DeviceFeed.SetRadio("WiFi", on);
                System.Threading.Thread.Sleep(on ? 2500 : 300);
                Background(panel, () => WifiRows(panel));
            })));

            if (radio == null && SystemInfo.Net == NetKind.Ethernet)
                rows.Add(PanelRow.Info("Ethernet", "Connected"));
            else if (radio == null)
                rows.Add(PanelRow.Info("Wi-Fi", "Not available on this PC"));
            else
                rows.Add(current != null ? PanelRow.Info("Connected", current.Name) : PanelRow.Info("Status", radio == true ? "Not connected" : "Off"));

            if (radio == true)
            {
                rows.Add(PanelRow.Separator());
                rows.Add(PanelRow.Header("Networks"));
                foreach (WifiNetwork net in networks.Take(8))
                {
                    WifiNetwork n = net;
                    string detail = (n.Profile != null ? "Saved" : n.Security) + "  " + n.Signal + "%";
                    PanelRow item = PanelRow.Item(n.Name, n.Connected ? "Disconnect" : detail, n.Connected, null);
                    item.KeepOpen = true;
                    item.Click = () => WifiClick(panel, item, n);
                    rows.Add(item);
                }
                if (Wifi.LocationBlocked) rows.Add(PanelRow.Item("Location access is off", "Open Settings", false, Open("ms-settings:privacy-location")));
                else if (networks.Count == 0) rows.Add(PanelRow.Info("Networks", rescan ? "None found" : "Scanning..."));
            }
            rows.Add(PanelRow.Separator());
            PanelRow again = PanelRow.Button("Rescan", null);
            again.KeepOpen = true;
            again.Click = () => { again.Text = "Scanning..."; Background(panel, () => WifiRows(panel, true)); };
            rows.Add(again);
            rows.Add(PanelRow.Button("Wi-Fi Settings...", Open("ms-settings:network-wifi")));
            return rows;
        }

        static void WifiClick(GlassPanel panel, PanelRow item, WifiNetwork n)
        {
            if (!n.Connected && n.Profile == null && n.Secured)
            {
                panel.BeginClose();
                if (n.Enterprise) Open("ms-settings:network-wifi")();   // work/school sign-in: Windows handles it
                else WifiPasswordForm.Ask(n, null);
                return;
            }
            item.Sub = n.Connected ? "Disconnecting..." : "Connecting...";
            var ui = System.Threading.SynchronizationContext.Current;
            Task.Run(() =>
            {
                string result = n.Connected ? Wifi.Disconnect(n) : Wifi.Connect(n, null);
                if (n.Connected) System.Threading.Thread.Sleep(1000);
                // A saved password that no longer works: ask for the new one.
                else if (result != null && n.Secured && !n.Enterprise && ui != null) ui.Post(_ => WifiPasswordForm.Ask(n, result), null);
                Background(panel, () =>
                {
                    List<PanelRow> r2 = WifiRows(panel);
                    if (result != null) r2.Insert(2, PanelRow.Info("Error", result));
                    return r2;
                });
            });
        }

        static List<PanelRow> BluetoothRows(GlassPanel panel, bool cached = false)
        {
            Tuple<bool?, List<BtDevice>, List<string>> seen = cached ? btSeen : null;
            bool? radio = seen != null ? seen.Item1 : DeviceFeed.RadioOn("Bluetooth");
            List<BtDevice> devices = seen != null ? seen.Item2 : radio == true ? BtClassic.Paired() : new List<BtDevice>();
            List<string> le = seen != null ? seen.Item3 : radio == true ? DeviceFeed.ConnectedBluetooth() : new List<string>();
            btSeen = Tuple.Create(radio, devices, le);

            if (radio.HasValue) TopBar.BtState = radio == false ? 0 : devices.Any(x => x.Connected) || le.Count > 0 ? 2 : 1;

            var rows = new List<PanelRow>();
            rows.Add(PanelRow.Title("Bluetooth", radio, on => Task.Run(() =>
            {
                DeviceFeed.SetRadio("Bluetooth", on);
                System.Threading.Thread.Sleep(on ? 2000 : 300);
                Background(panel, () => BluetoothRows(panel));
            })));
            if (radio == null)
            {
                rows.Add(PanelRow.Info("Bluetooth", "Not available on this PC"));
            }
            else
            {
                rows.Add(PanelRow.Info("Status", radio == true ? "On" : "Off"));
                if (radio == true)
                {
                    rows.Add(PanelRow.Separator());
                    rows.Add(PanelRow.Header("My devices"));
                    foreach (BtDevice dev in devices.Take(8))
                    {
                        BtDevice d = dev;
                        PanelRow item = PanelRow.Item(d.Name, d.Connected ? "Disconnect" : "Connect", d.Connected, null);
                        item.KeepOpen = true;
                        item.Click = () =>
                        {
                            item.Sub = d.Connected ? "Disconnecting..." : "Connecting...";
                            Task.Run(() =>
                            {
                                BtClassic.SetConnected(d.Address, !d.Connected);
                                System.Threading.Thread.Sleep(1500);
                                Background(panel, () => BluetoothRows(panel));
                            });
                        };
                        rows.Add(item);
                    }
                    foreach (string n in le)
                        if (!devices.Any(x => x.Name == n)) rows.Add(PanelRow.Info(n, "Connected"));
                    if (devices.Count == 0 && le.Count == 0) rows.Add(PanelRow.Info("Devices", "None paired"));
                    NearbyRows(panel, rows);
                }
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Bluetooth Settings...", Open("ms-settings:bluetooth")));
            return rows;
        }

        static void NearbyRows(GlassPanel panel, List<PanelRow> rows)
        {
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Header("Nearby devices"));
            foreach (string[] dev in BtScan.Devices().Take(8))
            {
                string[] d = dev;
                bool busy = d[2] == "Pairing...";
                PanelRow item = PanelRow.Item(d[1], busy ? PairingText : d[2], false, null);
                item.KeepOpen = true;
                item.Spin = busy;
                item.Click = () =>
                {
                    if (item.Spin) return;
                    item.Spin = true; item.Sub = PairingText;
                    Task.Run(() =>
                    {
                        if (BtScan.Pair(d[0])) System.Threading.Thread.Sleep(1500);
                        Background(panel, () => BluetoothRows(panel));
                    });
                };
                rows.Add(item);
            }
            PanelRow scan = PanelRow.Item(BtScan.Scanning ? "Scanning..." : "Scan for devices", null, false, null);
            scan.KeepOpen = true;
            scan.Spin = BtScan.Scanning;
            scan.Click = () =>
            {
                if (scan.Spin) return;
                scan.Spin = true; scan.Text = "Scanning...";
                Task.Run(() => ScanFor(panel, 30));
            };
            rows.Add(scan);
        }

        const string PairingText = "Pairing...        "; // trailing space leaves room for the spinner

        // Runs one discovery pass, refreshing the panel as devices appear; ends early if the panel closes.
        static void ScanFor(GlassPanel panel, int seconds)
        {
            int scan = BtScan.Start(), seen = -1;
            var watch = Stopwatch.StartNew();
            while (!panel.IsDisposed && BtScan.Current(scan) && watch.Elapsed.TotalSeconds < seconds)
            {
                if (seen != BtScan.Version) { seen = BtScan.Version; Background(panel, () => BluetoothRows(panel)); }
                System.Threading.Thread.Sleep(700);
            }
            BtScan.Stop(scan);
            if (!panel.IsDisposed) Background(panel, () => BluetoothRows(panel));
        }

        // Worker thread: lists the output devices, giving up after 4 s so the panel never sits on "Loading...".
        static List<PanelRow> SoundDeviceRows(GlassPanel panel)
        {
            var task = Task.Run(() => { string d; var l = Audio.Outputs(out d); return Tuple.Create(l, d); });
            bool done = false;
            try { done = task.Wait(4000); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            if (done) soundSeen = task.Result;
            return done ? SoundRows(panel, task.Result.Item1, task.Result.Item2)
                        : SoundRows(panel, new List<KeyValuePair<string, string>>(), null);
        }

        static PanelRow VolumeSlider(float volume)
        {
            PanelRow s = PanelRow.Slider(volume, v => { Audio.Volume = (float)v; if (Audio.Muted) Audio.Muted = false; });
            s.Sync = () =>
            {
                float now = Audio.Volume;
                if (now < 0 || Math.Abs(now - s.Value) < 0.004) return false;
                s.Value = now;
                return true;
            };
            return s;
        }

        static List<PanelRow> SoundRows(GlassPanel panel, List<KeyValuePair<string, string>> outputs, string defaultId)
        {
            float volume = Audio.Volume;
            var rows = new List<PanelRow>();
            rows.Add(PanelRow.Title("Sound"));

            if (volume < 0)
            {
                rows.Add(PanelRow.Info("Output", "No audio device"));
            }
            else
            {
                rows.Add(VolumeSlider(volume));
                PanelRow mute = PanelRow.Item("Mute", null, Audio.Muted, null);
                mute.KeepOpen = true;
                mute.Click = () => { Audio.Muted = !Audio.Muted; mute.Checked = Audio.Muted; };
                mute.Sync = () => { bool m = Audio.Muted; if (m == mute.Checked) return false; mute.Checked = m; return true; };
                rows.Add(mute);
            }

            if (outputs != null)
            {
                var apps = AppVolume.List();
                if (apps.Count > 0)
                {
                    rows.Add(PanelRow.Separator());
                    rows.Add(PanelRow.Header("Apps"));
                    foreach (AppSession a in apps.Take(6)) { AppSession s = a; rows.Add(PanelRow.Info(s.Name, "")); PanelRow bar = PanelRow.Slider(s.Level, v => s.Set((float)v)); bar.Text = s.Name; rows.Add(bar); } // the name keys each knob's press animation
                }
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Header("Output"));
            if (outputs == null) rows.Add(PanelRow.Info("Devices", "Loading..."));
            else
            {
                foreach (var o in outputs.Take(6))
                {
                    string deviceId = o.Key;
                    PanelRow dev = PanelRow.Item(o.Value, null, deviceId == defaultId, null);
                    dev.KeepOpen = true;
                    dev.Click = () => { Audio.SetDefault(deviceId); Background(panel, () => SoundDeviceRows(panel)); };
                    rows.Add(dev);
                }
                if (outputs.Count == 0) rows.Add(PanelRow.Info("Devices", "None found"));
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Sound Settings...", Open("ms-settings:sound")));
            return rows;
        }

        static string FormatTime(int seconds)
        {
            if (seconds < 0) return "Calculating...";
            return (seconds / 3600) + " h " + (seconds % 3600) / 60 + " min";
        }

        static int prevSaverLevel = 0; // threshold to restore when Battery Saver is switched off
        static List<PanelRow> BatteryRows()
        {
            SystemInfo.UpdateFast();
            var rows = new List<PanelRow>();
            int saverLvl = SetSys.BatterySaverLevel();
            PanelRow head = PanelRow.Title("Battery");
            head.Menu = true;
            if (SystemInfo.HasBattery) head.Sub = SystemInfo.BatteryPercent + "%";
            rows.Add(head);

            if (!SystemInfo.HasBattery)
            {
                rows.Add(PanelRow.Info("Battery", "None detected"));
                rows.Add(PanelRow.Info("Power source", "AC power"));
            }
            else
            {
                string status = SystemInfo.Charging ? "Charging" : !SystemInfo.OnAc ? "On battery" : SystemInfo.BatteryPercent >= 100 ? "Fully charged" : "Not charging";
                rows.Add(PanelRow.Info("Status", status));
                rows.Add(PanelRow.Info("Power Source", SystemInfo.OnAc ? "Power Adapter" : "Battery"));
                if (!SystemInfo.OnAc) rows.Add(PanelRow.Info("Time remaining", FormatTime(SystemInfo.BatterySecondsLeft)));
                else if (SystemInfo.Charging) rows.Add(PanelRow.Info("Time to full", FormatTime(BatteryTimes.SecondsToFull())));
                if (LenovoShortcutsShown) AddLenovoShortcuts(rows); // includes Battery Saver
                else if (saverLvl >= 0)
                {
                    rows.Add(PanelRow.MenuLine());
                    rows.Add(PanelRow.Title("Low Power Mode", SetSys.BatterySaverOn() || saverLvl >= 100, on => Task.Run(() =>
                    {
                        if (on) { int cur = SetSys.BatterySaverLevel(); if (cur >= 0 && cur < 100) prevSaverLevel = cur; SetSys.SetBatterySaverLevel(100); }
                        else SetSys.SetBatterySaverLevel(prevSaverLevel);
                    })));
                    if (saverLvl >= 100 && !SetSys.BatterySaverOn()) rows.Add(PanelRow.Info("Starts", "when unplugged"));
                }
            }
            rows.Add(PanelRow.MenuLine());
            rows.Add(PanelRow.Button("Battery Settings...", Open("ms-settings:batterysaver")));
            return rows;
        }

        static PanelRow MuteTile()
        {
            bool on = Audio.Volume >= 0 && Audio.Muted;
            PanelRow tile = PanelRow.Tile("Mute", on ? "Muted" : "Off", "mute", on, true, null);
            tile.KeepOpen = true;
            tile.Click = () => { Audio.Muted = !Audio.Muted; tile.Active = Audio.Muted; tile.Sub = tile.Active ? "Muted" : "Off"; };
            return tile;
        }

        // Do Not Disturb: Windows 11 keeps it in NOC_GLOBAL_SETTING_TOASTS_ENABLED (0 = banners off).
        static PanelRow DndTile()
        {
            bool on = DoNotDisturb.IsOn();
            PanelRow tile = PanelRow.Tile(on ? CcFocus.ModeName : "Focus", on ? "On" : "Off", "moon", on, true, null);
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                tile.Active = !tile.Active;
                tile.Sub = tile.Active ? "On" : "Off";
                bool want = tile.Active;
                Task.Run(() => { CcFocus.Set(null, null); DoNotDisturb.Set(want); });
            };
            return tile;
        }


        static PanelRow RadioTile(string title, string kind, bool? on, string glyph, string settings)
        {
            if (on == null) return PanelRow.Tile(title, "Not available", glyph, false, true, null);
            PanelRow tile = PanelRow.Tile(title, on.Value ? "On" : "Off", glyph, on.Value, true, null);
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                tile.Active = !tile.Active;
                tile.Sub = tile.Active ? "On" : "Off";
                bool want = tile.Active;
                Task.Run(() => DeviceFeed.SetRadio(kind, want));
            };
            return tile;
        }

        // Night Light toggles through Windows' stored switch (see NightLight). If that value isn't present on this PC
        // the tile opens the Night Light settings page instead.
        static PanelRow NightLightTile()
        {
            bool? on = NightLight.IsOn();
            if (on == null) return PanelRow.Tile("Night Light", "Opens Settings", "warm", false, true, Open("ms-settings:nightlight"));
            return PanelRow.Tile("Night Light", on.Value ? "On" : "Off", "warm", on.Value, true, Go("nightlight"));
        }

        // Night Light menu: on/off switch and the strength slider (colour temperature, 6500 K = 0% down to 1200 K = 100%).
        static List<PanelRow> NightLightRows()
        {
            bool? on = NightLight.IsOn();
            var rows = new List<PanelRow>();
            rows.Add(PanelRow.Title("Night Light", on, v => Task.Run(() => NightLight.Set(v))));
            int pct = NightLight.Strength();
            if (pct >= 0)
            {
                PanelRow s = PanelRow.Slider(pct / 100.0, v => NightLight.SetStrengthLatest((int)Math.Round(v * 100)));
                rows.Add(PanelRow.Header("Strength"));
                rows.Add(s);
            }
            else rows.Add(PanelRow.Info("Strength", "Not available"));
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Night Light Settings...", Open("ms-settings:nightlight")));
            return rows;
        }

        // Battery saver: state comes from Windows' power status; there is no public toggle, so a click opens its Settings page.
        static PanelRow BatterySaverTile()
        {
            // Windows has no direct switch. Setting the "turn on at" level to 100% makes it engage whenever the PC runs on
            // battery (immediately if already unplugged); 0 turns that off. The tile reads the real state plus that setting.
            bool live = SetSys.BatterySaverOn();
            bool armed = SetSys.BatterySaverLevel() >= 100;
            PanelRow tile = PanelRow.Tile("Battery", live ? "Saver on" : armed ? "Saver armed" : "Saver off", "saver", live || armed, true, null);
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                tile.Active = !tile.Active;
                tile.Sub = tile.Active ? "Saver on" : "Saver off";
                bool want = tile.Active;
                Task.Run(() => SetSys.SetBatterySaverLevel(want ? 100 : 0));
            };
            return tile;
        }

        // Airplane mode = every radio off. Uses the same Radio API as Windows' own switch for Wi-Fi and Bluetooth.
        static PanelRow AirplaneTile(bool? wifi, bool? bt)
        {
            if (!wifi.HasValue && !bt.HasValue) return PanelRow.Tile("Airplane", "Not available", "airplane", false, true, Open("ms-settings:network-airplanemode"));
            bool on = wifi != true && bt != true;
            PanelRow tile = PanelRow.Tile("Airplane", on ? "On" : "Off", "airplane", on, true, null);
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                tile.Active = !tile.Active;
                tile.Sub = tile.Active ? "On" : "Off";
                bool air = tile.Active;
                Task.Run(() =>
                {
                    if (wifi.HasValue) DeviceFeed.SetRadio("WiFi", !air);
                    if (bt.HasValue) DeviceFeed.SetRadio("Bluetooth", !air);
                });
            };
            return tile;
        }

        static PanelRow CaptureTile(bool record)
        {
            if (!record) return PanelRow.Tile("Screenshot", "Capture screen", "shot", false, false, () => ScreenCapture.Screenshot());
            bool on = ScreenCapture.Recording;
            return PanelRow.Tile("Record", on ? "Stop " + ScreenCapture.RecClock : "Screen", "rec", on, false, () => ScreenCapture.ToggleRecord());
        }

        static PanelRow DarkModeTile()
        {
            bool on = DarkMode.IsOn();
            PanelRow tile = PanelRow.Tile("Dark Mode", on ? "On" : "Off", "dark", on, true, null);
            tile.WhiteWhenOn = true;
            tile.KeepOpen = true;
            tile.Click = () =>
            {
                tile.Active = !tile.Active;
                tile.Sub = tile.Active ? "On" : "Off";
                bool want = tile.Active;
                Task.Run(() => DarkMode.Set(want));
            };
            return tile;
        }

        static List<PanelRow> ProfileRows()
        {
            string role = "Standard user";
            try { role = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator) ? "Administrator" : "Standard user"; }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }

            var rows = new List<PanelRow>();
            var card = PanelRow.Big(ProfileName.Current(), Environment.UserDomainName + "\\" + Environment.UserName);
            card.Avatar = true;
            card.Editable = true;
            rows.Add(card);
            rows.Add(PanelRow.Info("Computer", Environment.MachineName));
            rows.Add(PanelRow.Info("Account type", role));
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Account Settings...", Open("ms-settings:yourinfo")));
            rows.Add(PanelRow.Button("Lock Screen", Saver.Lock));
            rows.Add(PanelRow.Button("Sign Out...", () =>
            {
                if (MacBox.Show("Sign out of Windows now?", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    Process.Start("shutdown", "/l");
            }));
            return rows;
        }
    }
}
