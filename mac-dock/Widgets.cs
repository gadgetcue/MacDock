// Dock widgets: live tiles in the dock (Kind.Widget) with an optional popover panel above the dock.
// Each widget has its own on/off switch (dock.txt: @widget-<id>), set in Settings > Widgets. Off by default unless the
// widget overrides DefaultOn. Written for C# 5 (the csc.exe MacDock builds with).
//
// Adding a widget: derive from DockWidget, add it to Widgets.All. Tile() draws the 128px tile, Rows() describes the popover.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    // One line of a popover panel.
    sealed class WidgetRow
    {
        public string Kind;                 // title, big, text, bar, btns, hist, cal, gap
        public string Text, Sub;
        public float Frac;
        public Color Col = Color.FromArgb(10, 132, 255);
        public float[] Hist;
        public Action<float> OnFrac;        // bar: clicking or dragging sets the value (0..1)
        public List<KeyValuePair<string, Action>> Btns;
        public List<bool> BtnOn;            // btns: lit state per button

        public static WidgetRow Title(string t) { return new WidgetRow { Kind = "title", Text = t }; }
        public static WidgetRow Big(string t, string sub) { return new WidgetRow { Kind = "big", Text = t, Sub = sub }; }
        public static WidgetRow Line(string t, string sub) { return new WidgetRow { Kind = "text", Text = t, Sub = sub }; }
        public static WidgetRow Bar(string t, string val, float frac, Color c) { return new WidgetRow { Kind = "bar", Text = t, Sub = val, Frac = frac, Col = c }; }
        public static WidgetRow Graph(float[] h, Color c) { return new WidgetRow { Kind = "hist", Hist = h, Col = c }; }
        public static WidgetRow Gap() { return new WidgetRow { Kind = "gap" }; }
        public static WidgetRow Calendar() { return new WidgetRow { Kind = "cal" }; }
        // A list entry: optional picture, name, short value; the row is clickable, or only its Side button when set.
        public Bitmap Img; public Action OnClick; public string Side;
        public List<Bitmap> Imgs;                                   // btns: a picture per button instead of its text
        public static WidgetRow Picture(Bitmap img) { return new WidgetRow { Kind = "pic", Img = img }; }
        public List<KeyValuePair<string, Color>> Strip;             // cells: a labelled strip of coloured boxes
        public static WidgetRow Cells(string t, List<KeyValuePair<string, Color>> cells) { return new WidgetRow { Kind = "cells", Text = t, Strip = cells }; }
        public static WidgetRow Entry(Bitmap img, string t, string sub, Action click) { return new WidgetRow { Kind = "entry", Img = img, Text = t, Sub = sub, OnClick = click }; }
        public static WidgetRow Buttons(params KeyValuePair<string, Action>[] b) { return new WidgetRow { Kind = "btns", Btns = b.ToList() }; }
        public static KeyValuePair<string, Action> B(string t, Action a) { return new KeyValuePair<string, Action>(t, a); }
    }

    abstract class DockWidget
    {
        public abstract string Id { get; }
        public abstract string Name { get; }
        public abstract string Desc { get; }
        public virtual bool DefaultOn { get { return false; } }
        public virtual string Category { get { return "Utilities"; } }
        public virtual void Tick() { }
        public virtual string Sig() { return ""; }                  // the tile is redrawn when this changes
        public abstract void DrawTile(Graphics g, int s);
        public virtual List<WidgetRow> Rows() { return new List<WidgetRow>(); }
        public virtual bool Click() { return false; }               // true: handled, no popover
        public virtual bool HasPanel { get { return true; } }
        public virtual bool Live { get { return false; } }           // true: the open panel repaints every display refresh
        public virtual bool Animating { get { return false; } }      // true: the tile is redrawn every display refresh
        public virtual void Removed() { }                            // switched off: release timers and system state
        public virtual bool KeepLook { get { return false; } }       // true: the tile is a picture, or styles itself
        public virtual void DrawOver(Graphics g, int s) { }          // drawn after the App icon style (parts already styled)

        // ---- drawing helpers ----
        protected static GraphicsPath RR(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
        }
        // The visible tile: an iOS-style continuous-corner squircle.
        protected static GraphicsPath Face(int s) { return IslandForm.Continuous(new RectangleF(2, 2, s - 4, s - 4), s * 0.225f); }
        protected static void Plate(Graphics g, int s, Color top, Color bottom)
        {
            var r = new RectangleF(2, 2, s - 4, s - 4);
            using (var p = Face(s))
            using (var b = new LinearGradientBrush(r, top, bottom, 90f)) g.FillPath(b, p);
        }
        protected static void Txt(Graphics g, string t, float px, FontStyle st, Color c, RectangleF r, StringAlignment h, StringAlignment v, string face)
        {
            using (var f = face == null ? Typography.Pixel(px, st, t) : Typography.SystemFont(face, px, st, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = h, LineAlignment = v, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(t, f, b, r, sf);
        }
        protected static Color Ramp(float f) { return f > 0.85f ? Color.FromArgb(255, 69, 58) : f > 0.65f ? Color.FromArgb(255, 159, 10) : Color.FromArgb(48, 209, 88); }
    }

    static class Widgets
    {
        public static readonly List<DockWidget> All = new List<DockWidget>
        {
            new ClockWidget(), new CalendarWidget(), new SystemWidget(), new ActivityWidget(), new BatteryWidget(), new ScreenshotWidget(), new CustomShotWidget(), new QuickWidget(),
            new FocusWidget(), new TaskWidget(), new NoteWidget(), new DiceWidget(), new PasswordWidget(), new ColorWidget(), new DrivesWidget(), new PhotoWidget(),
            new WeatherWidget(), new MediaWidget(), new ClipboardWidget(), new CalcWidget(), new FolderStackWidget(), new MeetingWidget(), new TopAppsWidget(), new WifiWidget(),
            new HabitWidget(), new ScreenTimeWidget(), new WallpaperWidget(), new QuoteWidget(), new SnippetWidget(), new EmojiWidget(), new PlannerWidget(), new DisplayWidget(),
            new SunWidget(), new AirWidget(), new CryptoWidget(), new NewsWidget(), new RulerWidget(), new QrWidget(), new StartupWidget(), new PrinterWidget(), new SearchWidget(), new LinkWidget(),
            new ImageReduceWidget(), new ImageConvertWidget(), new AiAppsWidget(),
            new DndWidget(), new PrivacyWidget(), new AwakeWidget(), new DesktopWidget(), new AlarmWidget(), new StopwatchWidget(), new CountdownWidget(),
            new SoundOutWidget(), new BtBatteryWidget(), new PowerWidget(), new SpeedWidget(), new LayoutWidget(), new YearWidget(), new EyeWidget()
        }.Concat(AiTileWidget.All()).ToList();
        public static Point LastAnchor; // screen point above the dock item last clicked or right-clicked

        public static bool On(DockWidget w) { return SetCfg.GetBool("widget-" + w.Id, w.DefaultOn); }
        public static void SetOn(DockWidget w, bool on)
        {
            SetCfg.SetBool("widget-" + w.Id, on);
            if (!on && popover != null && popId == w.Id) popover.Close();
            foreach (DockWidget x in All) if (!On(x)) try { x.Removed(); } catch (Exception e) { Program.Log(e); }
            try { if (DockForm.Instance != null) DockForm.Instance.RefreshWidgets(); } catch (Exception e) { Program.Log(e); }
        }
        public static DockWidget Find(string id) { return All.FirstOrDefault(w => w.Id == id); }
        public static IEnumerable<DockWidget> Enabled() { return All.Where(On).ToList(); }
        public static bool AnyOn { get { return All.Any(On); } }

        // ---- tile cache: one 128px bitmap per widget, redrawn when its Sig() changes ----
        static readonly Dictionary<string, Bitmap> tiles = new Dictionary<string, Bitmap>();
        static readonly Dictionary<string, string> sigs = new Dictionary<string, string>();

        public static Bitmap Tile(DockWidget w)
        {
            Bitmap b;
            if (!tiles.TryGetValue(w.Id, out b)) { b = Render(w); tiles[w.Id] = b; sigs[w.Id] = w.Sig(); }
            return b;
        }

        // The App icon style changed: every widget tile draws again.
        public static void Restyle() { sigs.Clear(); Refresh(); }

        static Bitmap Render(DockWidget w)
        {
            var bmp = new Bitmap(128, 128, PixelFormat.Format32bppPArgb);
            Draw(w, bmp);
            return bmp;
        }

        static void Draw(DockWidget w, Bitmap bmp)
        {
            try
            {
                using (Graphics g = Canvas(bmp)) { g.Clear(Color.Transparent); w.DrawTile(g, 128); }
                // Settings > Appearance > App icon style: the same Dark, Clear and Tinted looks as the app icons (IconGlass.cs).
                using (Bitmap styled = w.KeepLook ? null : IconGlass.Fresh(bmp))
                    using (Graphics g = Canvas(bmp))
                    {
                        if (styled != null) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImage(styled, new Rectangle(0, 0, 128, 128)); g.CompositingMode = CompositingMode.SourceOver; }
                        w.DrawOver(g, 128);
                    }
            }
            catch (Exception e) { Program.Log(e); }
        }

        static Graphics Canvas(Bitmap bmp)
        {
            Graphics g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            return g;
        }

        static readonly List<KeyValuePair<DateTime, Bitmap>> retired = new List<KeyValuePair<DateTime, Bitmap>>();

        // Once a second from the dock: samples data, redraws changed tiles into the dock items. True when something changed.
        public static bool Tick(List<Item> items)
        {
            bool changed = false;
            // replaced tiles are disposed after a minute, once no dock item still shows them
            for (int i = retired.Count - 1; i >= 0; i--)
                if ((DateTime.UtcNow - retired[i].Key).TotalSeconds > 60 && !items.Any(x => x.Icon == retired[i].Value)) { retired[i].Value.Dispose(); retired.RemoveAt(i); }
            foreach (Item it in items)
            {
                if (it.Kind != Kind.Widget) continue;
                DockWidget w = Find(it.Target.Substring(7));
                if (w == null) continue;
                try { w.Tick(); } catch (Exception e) { Program.Log(e); }
                if (w.Animating) { Animate(); continue; }
                string sig = w.Sig(), old;
                Bitmap cur;
                if (sigs.TryGetValue(w.Id, out old) && old == sig && tiles.TryGetValue(w.Id, out cur) && it.Icon == cur) continue;
                Bitmap nb = Render(w), prev;
                tiles.TryGetValue(w.Id, out prev);
                tiles[w.Id] = nb; sigs[w.Id] = sig; it.Icon = nb; changed = true;
                if (prev != null && !InRing(prev)) retired.Add(new KeyValuePair<DateTime, Bitmap>(DateTime.UtcNow, prev));
                // other Item objects of the same widget (rebuilds) pick up the cache; the old bitmap is not disposed here, as a paint may hold it
            }
            return changed;
        }

        // ---- animated tiles: redrawn once per display refresh into three reused bitmaps, only while a widget asks ----
        static readonly Dictionary<string, Bitmap[]> rings = new Dictionary<string, Bitmap[]>();
        static FrameTimer frames; static int frame;

        static bool InRing(Bitmap b) { return rings.Values.Any(r => r.Contains(b)); }

        // Redraw changed tiles now instead of waiting for the next one-second tick.
        public static void Refresh() { if (DockForm.Instance != null) DockForm.Instance.RefreshWidgetTiles(); }

        static void Animate()
        {
            if (DockForm.Instance == null) return;
            if (frames == null) { frames = new FrameTimer(DockForm.Instance); frames.Tick += (s, e) => { if (DockForm.Instance != null) DockForm.Instance.AnimateWidgets(); }; }
            frames.Start();
        }

        public static bool Frame(List<Item> items)
        {
            bool any = false; frame = (frame + 1) % 3;
            foreach (Item it in items)
            {
                if (it.Kind != Kind.Widget) continue;
                DockWidget w = Find(it.Target.Substring(7));
                if (w == null || !w.Animating) continue;
                Bitmap[] r;
                if (!rings.TryGetValue(w.Id, out r)) rings[w.Id] = r = new[] { new Bitmap(128, 128, PixelFormat.Format32bppPArgb), new Bitmap(128, 128, PixelFormat.Format32bppPArgb), new Bitmap(128, 128, PixelFormat.Format32bppPArgb) };
                Draw(w, r[frame]);
                Bitmap prev; if (tiles.TryGetValue(w.Id, out prev) && !InRing(prev)) retired.Add(new KeyValuePair<DateTime, Bitmap>(DateTime.UtcNow, prev));
                tiles[w.Id] = r[frame]; sigs[w.Id] = ""; it.Icon = r[frame]; any = true;
            }
            if (!any && frames != null) frames.Stop();
            return any;
        }

        // ---- popover ----
        static WidgetPopover popover; static string popId = ""; static DateTime closedAt = DateTime.MinValue; static string closedId = "";
        public static void Closed(string id) { popover = null; closedAt = DateTime.UtcNow; closedId = id; }
        public static void ClosePopover() { if (popover != null) popover.Close(); }

        // Called from DockForm.Activate with the screen point just above the item.
        public static void Click(Item it, Point anchor)
        {
            DockWidget w = Find(it.Target.Substring(7));
            if (w == null) return;
            LastAnchor = anchor;
            if (popover != null && popId == w.Id) { popover.Close(); return; }
            if (closedId == w.Id && (DateTime.UtcNow - closedAt).TotalMilliseconds < 300) return; // the press that closed it was this click
            ClosePopover();
            if (w.Click()) return;
            if (!w.HasPanel) return;
            OpenPanel(w, anchor);
        }

        public static void OpenPanel(DockWidget w, Point anchor)
        {
            ClosePopover();
            popId = w.Id;
            popover = new WidgetPopover(w, anchor);
            popover.Show();
        }

        public static void AddMenu(List<MenuEntry> list, Item it, Point anchor)
        {
            DockWidget w = Find(it.Target.Substring(7));
            if (w == null) return;
            LastAnchor = anchor;
            if (w is IWidgetMenu) ((IWidgetMenu)w).Menu(list);
            if (w.HasPanel) list.Add(MenuEntry.Item("Open " + w.Name, null, () => OpenPanel(w, anchor)));
            list.Add(MenuEntry.Item("Remove Widget from Dock", null, () => SetOn(w, false)));
            list.Add(MenuEntry.Item("Widget Settings...", null, () => SettingsForm.ShowSettings("widgets")));
        }
    }

    // The panel above the dock. Never takes focus; closes on a click elsewhere.
    sealed class WidgetPopover : Form
    {
        readonly DockWidget w;
        List<WidgetRow> rows = new List<WidgetRow>();
        readonly List<KeyValuePair<Rectangle, Action>> hits = new List<KeyValuePair<Rectangle, Action>>();
        readonly List<KeyValuePair<Rectangle, WidgetRow>> bars = new List<KeyValuePair<Rectangle, WidgetRow>>();
        readonly Timer refresh = new Timer { Interval = 1000 }, poll = new Timer { Interval = 40 };
        readonly FrameTimer anim;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly float sc; readonly int panelW; readonly Point anchor; int targetTop; WidgetRow dragBar;

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80 | 0x8; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } }

        public WidgetPopover(DockWidget widget, Point anchorAbove)
        {
            w = widget; anchor = anchorAbove; anim = new FrameTimer(this);
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) sc = Math.Max(1f, g.DpiX / 96f);
            panelW = (int)(300 * sc);
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true;
            BackColor = Color.FromArgb(30, 30, 34); DoubleBuffered = true; Opacity = 0;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Reload(true);
            refresh.Tick += (s, e) => { Reload(false); if (w.Live) anim.Start(); }; refresh.Start();
            poll.Tick += (s, e) =>
            {
                if (Control.MouseButtons != MouseButtons.None && !Bounds.Contains(Cursor.Position)) Close();
            };
            poll.Start();
            anim.Tick += (s, e) =>
            {
                double k = Math.Min(1, clock.ElapsedMilliseconds / 160.0); k = 1 - Math.Pow(1 - k, 3);
                if (Motion.Reduced) k = 1;
                Opacity = 0.98 * k; Top = targetTop + (int)((1 - k) * 10 * sc);
                if (k < 1) return;
                if (!w.Live) anim.Stop(); else if (dragBar == null) Reload(false);
            };
            anim.Start();
        }

        void Reload(bool first)
        {
            try { rows = w.Rows(); } catch (Exception e) { Program.Log(e); rows = new List<WidgetRow>(); }
            int h = (int)(Measure() + 24 * sc);
            Screen scr = Screen.FromPoint(anchor);
            int left = Math.Max(scr.WorkingArea.Left + 8, Math.Min(scr.WorkingArea.Right - panelW - 8, anchor.X - panelW / 2));
            int bottom = anchor.Y - (int)(8 * sc);
            targetTop = Math.Max(scr.WorkingArea.Top + 8, bottom - h);
            if (first) { Bounds = new Rectangle(left, targetTop + (int)(10 * sc), panelW, h); }
            else if (Height != h) { Bounds = new Rectangle(left, targetTop, panelW, h); }
            if (first || sized != Height) { ApplyRegion(); sized = Height; }
            Invalidate();
        }

        int sized;
        void ApplyRegion()
        {
            using (var p = Round(new RectangleF(0, 0, Width, Height), 18 * sc)) Region = new Region(p);
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
        }

        float RowH(WidgetRow r)
        {
            switch (r.Kind)
            {
                case "title": return 26 * sc;
                case "big": return 82 * sc;
                case "text": return 24 * sc;
                case "bar": return 38 * sc;
                case "btns": return 44 * sc;
                case "hist": return 58 * sc;
                case "cal": return 214 * sc;
                case "entry": return 34 * sc;
                case "cells": return 44 * sc;
                case "pic": return 220 * sc;
                default: return 8 * sc;
            }
        }
        float Measure() { float t = 14 * sc; foreach (WidgetRow r in rows) t += RowH(r); return t; }

        PressFx fx;
        PressFx Fx
        {
            get
            {
                if (fx == null)
                {
                    fx = new PressFx(this, p => { foreach (var b in bars) if (((RectangleF)b.Key).Contains(p)) return b.Key; return PressAreas.Last(hits, p); }, Invalidate) { AlwaysHand = true, Flat = a => bars.Exists(b => (RectangleF)b.Key == a) };
                    Disposed += (s, e) => fx.Dispose();
                }
                return fx;
            }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Fx.Leave(); }

        protected override void OnPaint(PaintEventArgs e) { Fx.Paint(e, ClientSize, Draw); }

        void Draw(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.FromArgb(30, 30, 34));
            using (var p = Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 18 * sc))
            using (var pen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f)) g.DrawPath(pen, p);
            hits.Clear(); bars.Clear();
            float pad = 18 * sc, x = pad, wd = Width - 2 * pad, y = 14 * sc;
            foreach (WidgetRow r in rows)
            {
                float h = RowH(r); var rc = new RectangleF(x, y, wd, h);
                try { DrawRow(g, r, rc); } catch (Exception ex) { Program.Log(ex); }
                y += h;
            }
        }

        static readonly Color Dim = Color.FromArgb(150, 255, 255, 255);

        void T(Graphics g, string t, float px, FontStyle st, Color c, RectangleF r, StringAlignment h, StringAlignment v)
        {
            using (var f = Typography.Pixel(px * sc, st, t)) using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = h, LineAlignment = v, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawStringAA(t ?? "", f, b, r, sf);
        }

        void DrawRow(Graphics g, WidgetRow r, RectangleF rc)
        {
            switch (r.Kind)
            {
                case "title": T(g, r.Text, 13, FontStyle.Bold, Color.White, rc, StringAlignment.Near, StringAlignment.Center); break;
                case "big":
                    T(g, r.Text, 40, FontStyle.Regular, Color.White, new RectangleF(rc.X, rc.Y, rc.Width, rc.Height * 0.65f), StringAlignment.Near, StringAlignment.Center);
                    T(g, r.Sub, 13, FontStyle.Regular, Dim, new RectangleF(rc.X, rc.Y + rc.Height * 0.62f, rc.Width, rc.Height * 0.38f), StringAlignment.Near, StringAlignment.Near);
                    break;
                case "text":
                    T(g, r.Text, 13, FontStyle.Regular, Color.White, rc, StringAlignment.Near, StringAlignment.Center);
                    T(g, r.Sub, 13, FontStyle.Regular, Dim, rc, StringAlignment.Far, StringAlignment.Center);
                    break;
                case "bar":
                    {
                        T(g, r.Text, 12, FontStyle.Regular, Dim, new RectangleF(rc.X, rc.Y, rc.Width, rc.Height * 0.5f), StringAlignment.Near, StringAlignment.Center);
                        T(g, r.Sub, 12, FontStyle.Regular, Color.White, new RectangleF(rc.X, rc.Y, rc.Width, rc.Height * 0.5f), StringAlignment.Far, StringAlignment.Center);
                        var tr = new RectangleF(rc.X, rc.Y + rc.Height * 0.62f, rc.Width, 7 * sc);
                        using (var p = Round(tr, tr.Height / 2)) using (var b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillPath(b, p);
                        float f = Math.Max(0, Math.Min(1, r.Frac));
                        if (f > 0.005f)
                        {
                            var fr = new RectangleF(tr.X, tr.Y, Math.Max(tr.Height, tr.Width * f), tr.Height);
                            using (var p = Round(fr, tr.Height / 2)) using (var b = new SolidBrush(r.OnFrac != null ? Color.White : r.Col)) g.FillPath(b, p);
                        }
                        if (r.OnFrac != null) SliderKnob.Draw(g, tr, f, dragBar == r, sc, Color.White, Color.FromArgb(40, 255, 255, 255), "widget:" + r.Text, () => { if (!IsDisposed) Invalidate(); });
                        if (r.OnFrac != null) bars.Add(new KeyValuePair<Rectangle, WidgetRow>(Rectangle.Round(new RectangleF(rc.X, rc.Y + rc.Height * 0.4f, rc.Width, rc.Height * 0.6f)), r));
                        break;
                    }
                case "btns":
                    {
                        int n = r.Btns.Count; float gap = 8 * sc, bw = (rc.Width - gap * (n - 1)) / n, bh = rc.Height - 8 * sc;
                        for (int i = 0; i < n; i++)
                        {
                            var br = new RectangleF(rc.X + i * (bw + gap), rc.Y + 2 * sc, bw, bh);
                            bool on = r.BtnOn != null && i < r.BtnOn.Count && r.BtnOn[i];
                            using (var p = Round(br, Math.Min(bw, bh) / 2)) using (var b = new SolidBrush(on ? r.Col : Color.FromArgb(46, 255, 255, 255))) g.FillPath(b, p);
                            if (r.Imgs != null && i < r.Imgs.Count) { float d = Math.Min(bw, bh) * 0.72f; g.DrawImage(r.Imgs[i], br.X + (bw - d) / 2, br.Y + (bh - d) / 2, d, d); }
                            else T(g, r.Btns[i].Key, 12, FontStyle.Regular, Color.White, br, StringAlignment.Center, StringAlignment.Center);
                            Action a = r.Btns[i].Value;
                            if (a != null) hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(br), a));
                        }
                        break;
                    }
                case "hist":
                    if (r.Hist != null && r.Hist.Length > 1)
                    {
                        var pts = new PointF[r.Hist.Length];
                        for (int i = 0; i < pts.Length; i++)
                            pts[i] = new PointF(rc.X + rc.Width * i / (pts.Length - 1), rc.Bottom - 4 * sc - (rc.Height - 8 * sc) * Math.Max(0, Math.Min(1, r.Hist[i])));
                        using (var pen = new Pen(r.Col, 2f * sc) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts);
                    }
                    break;
                case "cal": DrawCal(g, rc); break;
                case "pic":
                    {
                        float d = Math.Min(rc.Width, rc.Height - 8 * sc);
                        var state = g.Save(); g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.DrawImage(r.Img, rc.X + (rc.Width - d) / 2, rc.Y + 4 * sc, d, d);
                        g.Restore(state);
                        break;
                    }
                case "cells":
                    {
                        T(g, r.Text, 12, FontStyle.Regular, Dim, new RectangleF(rc.X, rc.Y, rc.Width, 18 * sc), StringAlignment.Near, StringAlignment.Center);
                        float cw = rc.Width / Math.Max(1, r.Strip.Count);
                        for (int i = 0; i < r.Strip.Count; i++)
                        {
                            var box = new RectangleF(rc.X + i * cw, rc.Y + 20 * sc, cw - 1, 18 * sc);
                            using (var b = new SolidBrush(r.Strip[i].Value)) g.FillRectangle(b, box);
                            T(g, r.Strip[i].Key, 7, FontStyle.Regular, Color.White, box, StringAlignment.Center, StringAlignment.Center);
                        }
                        break;
                    }
                case "entry":
                    {
                        float left = rc.X, right = rc.Right;
                        if (r.Img != null)
                        {
                            float box = 26 * sc, k = Math.Min(box / r.Img.Width, box / r.Img.Height), iw = r.Img.Width * k, ih = r.Img.Height * k;
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(r.Img, rc.X + (box - iw) / 2, rc.Y + (rc.Height - ih) / 2, iw, ih);
                            left += box + 8 * sc;
                        }
                        if (r.Side != null)
                        {
                            var br = new RectangleF(right - 54 * sc, rc.Y + 5 * sc, 54 * sc, rc.Height - 10 * sc);
                            using (var p = Round(br, br.Height / 2)) using (var b = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) g.FillPath(b, p);
                            T(g, r.Side, 12, FontStyle.Regular, Color.White, br, StringAlignment.Center, StringAlignment.Center);
                            if (r.OnClick != null) hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(br), r.OnClick));
                            right = br.X - 8 * sc;
                        }
                        else if (r.OnClick != null) hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(rc), r.OnClick));
                        float subW = string.IsNullOrEmpty(r.Sub) ? 0 : 66 * sc;
                        T(g, r.Text, 13, FontStyle.Regular, Color.White, new RectangleF(left, rc.Y, right - left - subW, rc.Height), StringAlignment.Near, StringAlignment.Center);
                        if (subW > 0) T(g, r.Sub, 12, FontStyle.Regular, Dim, new RectangleF(right - subW, rc.Y, subW, rc.Height), StringAlignment.Far, StringAlignment.Center);
                        break;
                    }
            }
        }

        void DrawCal(Graphics g, RectangleF rc)
        {
            DateTime now = DateTime.Now, first = new DateTime(now.Year, now.Month, 1);
            T(g, now.ToString("MMMM yyyy", CultureInfo.CurrentCulture), 15, FontStyle.Bold, Color.White, new RectangleF(rc.X, rc.Y, rc.Width, 28 * sc), StringAlignment.Near, StringAlignment.Center);
            float cw = rc.Width / 7f, ch = 26 * sc, top = rc.Y + 32 * sc;
            int start = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            for (int i = 0; i < 7; i++)
            {
                DayOfWeek d = (DayOfWeek)((start + i) % 7);
                T(g, CultureInfo.CurrentCulture.DateTimeFormat.GetShortestDayName(d), 11, FontStyle.Bold, Dim, new RectangleF(rc.X + i * cw, top, cw, ch), StringAlignment.Center, StringAlignment.Center);
            }
            int offset = ((int)first.DayOfWeek - start + 7) % 7, days = DateTime.DaysInMonth(now.Year, now.Month);
            for (int d = 1; d <= days; d++)
            {
                int cell = offset + d - 1; int col = cell % 7, row = cell / 7;
                var cr = new RectangleF(rc.X + col * cw, top + (row + 1) * ch, cw, ch);
                bool today = d == now.Day;
                if (today) using (var b = new SolidBrush(Color.FromArgb(255, 69, 58))) g.FillEllipse(b, cr.X + cw / 2 - 12 * sc, cr.Y + 1 * sc, 24 * sc, 24 * sc);
                T(g, d.ToString(), 12, today ? FontStyle.Bold : FontStyle.Regular, Color.White, cr, StringAlignment.Center, StringAlignment.Center);
            }
        }

        void Hit(Point p, bool down)
        {
            foreach (var b in bars)
                if (b.Key.Contains(p) && (down || dragBar == b.Value))
                {
                    dragBar = b.Value;
                    float f = Math.Max(0, Math.Min(1, (p.X - b.Key.Left) / (float)b.Key.Width));
                    try { b.Value.OnFrac(f); } catch (Exception e) { Program.Log(e); }
                    b.Value.Frac = f; Invalidate();
                    return;
                }
            if (!down) return;
            foreach (var h in hits.ToList())
                if (h.Key.Contains(p)) { try { h.Value(); } catch (Exception e) { Program.Log(e); } if (!IsDisposed) { Reload(false); if (w.Live) anim.Start(); } Widgets.Refresh(); return; } // an action may have closed the panel
        }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Fx.Down(e.Location); if (e.Button == MouseButtons.Left) Hit(e.Location, true); }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragBar == null) Fx.Move(e.Location);
            if (e.Button == MouseButtons.Left && dragBar != null)
            {
                float f = Math.Max(0, Math.Min(1, (e.X - 18 * sc) / (Width - 36 * sc)));
                try { dragBar.OnFrac(f); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                dragBar.Frac = f; Invalidate();
            }
        }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Fx.Up(); if (dragBar != null) { dragBar = null; Invalidate(); } }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            refresh.Stop(); poll.Stop(); anim.Stop(); refresh.Dispose(); poll.Dispose(); anim.Dispose();
            Widgets.Closed(w.Id);
            base.OnFormClosed(e);
        }
    }

    // ===================================================================== Clock
    sealed class ClockWidget : DockWidget
    {
        public override string Id { get { return "clock"; } }
        public override string Category { get { return "System"; } }
        public override string Name { get { return "Clock"; } }
        public override string Desc { get { return "Analog clock tile. Click for the digital time and world clocks."; } }
        public override string Sig() { return DateTime.Now.ToString("HHmmss"); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(252, 252, 254), Color.FromArgb(226, 226, 232));
            float c = s / 2f, rad = s * 0.38f;
            using (var pen = new Pen(Color.FromArgb(90, 40, 40, 46), 2f))
                for (int i = 0; i < 12; i++)
                {
                    double a = i * Math.PI / 6; float r1 = rad * (i % 3 == 0 ? 0.82f : 0.9f);
                    g.DrawLine(pen, c + (float)Math.Sin(a) * r1, c - (float)Math.Cos(a) * r1, c + (float)Math.Sin(a) * rad, c - (float)Math.Cos(a) * rad);
                }
            DateTime n = DateTime.Now;
            double sa = n.Second * Math.PI / 30, ma = (n.Minute + n.Second / 60.0) * Math.PI / 30, ha = ((n.Hour % 12) + n.Minute / 60.0) * Math.PI / 6;
            using (var pen = new Pen(Color.FromArgb(40, 40, 46), 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(pen, c, c, c + (float)Math.Sin(ha) * rad * 0.5f, c - (float)Math.Cos(ha) * rad * 0.5f);
            using (var pen = new Pen(Color.FromArgb(40, 40, 46), 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(pen, c, c, c + (float)Math.Sin(ma) * rad * 0.78f, c - (float)Math.Cos(ma) * rad * 0.78f);
            using (var pen = new Pen(Color.FromArgb(255, 69, 58), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(pen, c, c, c + (float)Math.Sin(sa) * rad * 0.86f, c - (float)Math.Cos(sa) * rad * 0.86f);
            using (var b = new SolidBrush(Color.FromArgb(255, 69, 58))) g.FillEllipse(b, c - 4, c - 4, 8, 8);
        }

        static readonly string[][] Zones = {
            new[] { "UTC", "UTC" }, new[] { "New York", "Eastern Standard Time" }, new[] { "London", "GMT Standard Time" },
            new[] { "Paris", "W. Europe Standard Time" }, new[] { "Mumbai", "India Standard Time" }, new[] { "Tokyo", "Tokyo Standard Time" }, new[] { "Sydney", "AUS Eastern Standard Time" }
        };

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow>();
            DateTime n = DateTime.Now;
            l.Add(WidgetRow.Big(n.ToString("T", CultureInfo.CurrentCulture), n.ToString("dddd, d MMMM", CultureInfo.CurrentCulture)));
            l.Add(WidgetRow.Title("World clocks"));
            foreach (string[] z in Zones)
                try
                {
                    TimeZoneInfo tz = TimeZoneInfo.FindSystemTimeZoneById(z[1]);
                    DateTime t = TimeZoneInfo.ConvertTime(DateTime.UtcNow, tz);
                    int days = (t.Date - n.Date).Days;
                    l.Add(WidgetRow.Line(z[0], t.ToString("t", CultureInfo.CurrentCulture) + (days > 0 ? "  +1d" : days < 0 ? "  -1d" : "")));
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return l;
        }
    }

    // ===================================================================== Calendar
    sealed class CalendarWidget : DockWidget
    {
        public override string Id { get { return "calendar"; } }
        public override string Category { get { return "System"; } }
        public override string Name { get { return "Calendar"; } }
        public override string Desc { get { return "Today's date as a tile. Click for the month."; } }
        public override string Sig() { return DateTime.Now.ToString("yyyyMMdd"); }
        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(254, 254, 255), Color.FromArgb(236, 236, 240));
            var band = new RectangleF(2, 2, s - 4, s * 0.3f);
            bool styled = IconGlass.Styled; // the styles read one background per tile: no red band, a red weekday instead
            var save = g.Save();
            using (var clip = Face(s)) g.SetClip(clip);
            if (!styled) using (var b = new SolidBrush(Color.FromArgb(255, 69, 58))) g.FillRectangle(b, band);
            g.Restore(save);
            DateTime n = DateTime.Now;
            Txt(g, n.ToString("ddd", CultureInfo.CurrentCulture).ToUpper(), s * 0.19f, FontStyle.Bold, styled ? Color.FromArgb(255, 69, 58) : Color.White, band, StringAlignment.Center, StringAlignment.Center, null);
            Txt(g, n.Day.ToString(), s * 0.5f, FontStyle.Regular, Color.FromArgb(30, 30, 34), new RectangleF(2, s * 0.3f, s - 4, s * 0.68f), StringAlignment.Center, StringAlignment.Center, null);
        }
        public override List<WidgetRow> Rows() { return new List<WidgetRow> { WidgetRow.Calendar() }; }
    }

    // ===================================================================== System monitor
    sealed class SystemWidget : DockWidget
    {
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)] struct MemStat { public uint Len, Load; public ulong TotPhys, AvailPhys, TotPage, AvailPage, TotVirt, AvailVirt, AvailExt; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStat m);

        public override string Id { get { return "system"; } }
        public override string Category { get { return "System"; } }
        public override string Name { get { return "System Monitor"; } }
        public override string Desc { get { return "Live CPU, memory and disk bars, with a CPU graph and network speed in the panel."; } }

        long pi, pk, pu, pNet; DateTime pNetAt = DateTime.MinValue;
        float cpu, ram, disk; double down, up; long pDown, pUp;
        readonly float[] hist = new float[60], histRam = new float[60];
        string diskText = "";

        public override void Tick()
        {
            long i, k, u;
            if (GetSystemTimes(out i, out k, out u))
            {
                long di = i - pi, dt = (k - pk) + (u - pu);
                if (pk != 0 && dt > 0) cpu = Math.Max(0, Math.Min(1, 1f - (float)di / dt));
                pi = i; pk = k; pu = u;
            }
            var m = new MemStat(); m.Len = (uint)Marshal.SizeOf(typeof(MemStat));
            if (GlobalMemoryStatusEx(ref m)) ram = m.Load / 100f;
            try
            {
                var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
                disk = 1f - (float)d.TotalFreeSpace / d.TotalSize;
                diskText = Gb(d.TotalSize - d.TotalFreeSpace) + " of " + Gb(d.TotalSize);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try
            {
                long rx = 0, tx = 0;
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var st = ni.GetIPv4Statistics(); rx += st.BytesReceived; tx += st.BytesSent;
                }
                double secs = (DateTime.UtcNow - pNetAt).TotalSeconds;
                if (pNetAt != DateTime.MinValue && secs > 0.2) { down = Math.Max(0, (rx - pDown) / secs); up = Math.Max(0, (tx - pUp) / secs); }
                pDown = rx; pUp = tx; pNetAt = DateTime.UtcNow;
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            Array.Copy(hist, 1, hist, 0, hist.Length - 1); hist[hist.Length - 1] = cpu;
            Array.Copy(histRam, 1, histRam, 0, histRam.Length - 1); histRam[histRam.Length - 1] = ram;
        }

        static string Gb(long b) { return (b / 1073741824.0).ToString("0") + " GB"; }
        static string Rate(double b) { return b > 1048576 ? (b / 1048576).ToString("0.0") + " MB/s" : (b / 1024).ToString("0") + " KB/s"; }
        public override string Sig() { return ((int)(cpu * 50)) + "|" + ((int)(ram * 50)) + "|" + ((int)(disk * 50)); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            string[] lab = { "CPU", "RAM", "DISK" }; float[] v = { cpu, ram, disk };
            float bw = s * 0.17f, gap = s * 0.1f, x0 = (s - (3 * bw + 2 * gap)) / 2, top = s * 0.16f, bh = s * 0.52f;
            for (int i = 0; i < 3; i++)
            {
                var tr = new RectangleF(x0 + i * (bw + gap), top, bw, bh);
                using (var p = RR(tr, bw / 2)) using (var b = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) g.FillPath(b, p);
                float fh = Math.Max(bw, bh * v[i]);
                var fr = new RectangleF(tr.X, tr.Bottom - fh, bw, fh);
                using (var p = RR(fr, bw / 2)) using (var b = new SolidBrush(Ramp(v[i]))) g.FillPath(b, p);
                Txt(g, lab[i], s * 0.095f, FontStyle.Bold, Color.FromArgb(190, 255, 255, 255), new RectangleF(tr.X - gap / 2, tr.Bottom + 4, bw + gap, s * 0.18f), StringAlignment.Center, StringAlignment.Near, null);
            }
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow>();
            l.Add(WidgetRow.Title("System"));
            l.Add(WidgetRow.Bar("CPU", (int)(cpu * 100) + "%", cpu, Ramp(cpu)));
            l.Add(WidgetRow.Graph((float[])hist.Clone(), Color.FromArgb(10, 132, 255)));
            l.Add(WidgetRow.Bar("Memory", (int)(ram * 100) + "%", ram, Ramp(ram)));
            l.Add(WidgetRow.Bar("Disk", diskText, disk, Ramp(disk)));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Line("Download", Rate(down)));
            l.Add(WidgetRow.Line("Upload", Rate(up)));
            return l;
        }
    }

    // ===================================================================== Battery
    sealed class BatteryWidget : DockWidget
    {
        public override string Id { get { return "battery"; } }
        public override string Category { get { return "System"; } }
        public override string Name { get { return "Battery"; } }
        public override string Desc { get { return "Battery level ring with charging state. Shows AC on desktops."; } }
        PowerStatus P { get { return SystemInformation.PowerStatus; } }
        bool Has { get { return (P.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0; } }
        float Pct { get { float f = P.BatteryLifePercent; return f > 1 ? 1 : f < 0 ? 0 : f; } }
        bool Charging { get { return P.PowerLineStatus == PowerLineStatus.Online; } }
        public override string Sig() { return Has + "|" + (int)(Pct * 100) + "|" + Charging; }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            var r = new RectangleF(s * 0.17f, s * 0.17f, s * 0.66f, s * 0.66f);
            using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255), s * 0.09f)) g.DrawEllipse(pen, r);
            Color c = !Has ? Color.FromArgb(10, 132, 255) : Charging ? Color.FromArgb(48, 209, 88) : Pct < 0.2f ? Color.FromArgb(255, 69, 58) : Color.White;
            using (var pen = new Pen(c, s * 0.09f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(pen, r, -90, Has ? 360f * Pct : 360f);
            Txt(g, Has ? (int)(Pct * 100) + "" : "AC", s * 0.25f, FontStyle.Bold, Color.White, r, StringAlignment.Center, StringAlignment.Center, null);
            if (Has && Charging) Txt(g, "⚡", s * 0.2f, FontStyle.Regular, Color.FromArgb(48, 209, 88), new RectangleF(r.X, r.Bottom - s * 0.27f, r.Width, s * 0.2f), StringAlignment.Center, StringAlignment.Center, "Segoe UI Symbol");
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow>();
            if (!Has) { l.Add(WidgetRow.Title("Battery")); l.Add(WidgetRow.Line("No battery", "Plugged in")); return l; }
            l.Add(WidgetRow.Big((int)(Pct * 100) + "%", Charging ? "Charging" : "On battery"));
            l.Add(WidgetRow.Bar("Charge", "", Pct, Charging ? Color.FromArgb(48, 209, 88) : Ramp(1 - Pct)));
            int secs = P.BatteryLifeRemaining;
            if (!Charging && secs > 0) l.Add(WidgetRow.Line("Time left", (secs / 3600) + " h " + ((secs % 3600) / 60) + " min"));
            l.Add(WidgetRow.Buttons(WidgetRow.B("Power & battery settings", () => { try { Process.Start(new ProcessStartInfo("ms-settings:batterysaver") { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } })));
            return l;
        }
    }

    // ===================================================================== One-click screenshot
    sealed class ScreenshotWidget : DockWidget
    {
        public override string Id { get { return "screenshot"; } }
        public override string Name { get { return "Screenshot"; } }
        public override string Desc { get { return "One click takes a screenshot of this monitor: saved to your screenshot folder, copied, with a preview you can click or drag out. Right-click for region, window, timer and recording."; } }
        public override bool DefaultOn { get { return true; } }
        static int delayLeft { get { return ScreenCapture.CountdownLeft; } }
        public override string Sig() { return ScreenCapture.Recording + "|" + delayLeft + "|" + (ScreenCapture.Recording ? (Environment.TickCount / 500) % 2 : 0); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(94, 92, 230), Color.FromArgb(50, 60, 170));
            float m = s * 0.24f, len = s * 0.17f; var w = Color.FromArgb(240, 255, 255, 255);
            using (var pen = new Pen(w, s * 0.05f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                float l = m, t = m, r = s - m, b = s - m;
                g.DrawLines(pen, new[] { new PointF(l, t + len), new PointF(l, t), new PointF(l + len, t) });
                g.DrawLines(pen, new[] { new PointF(r - len, t), new PointF(r, t), new PointF(r, t + len) });
                g.DrawLines(pen, new[] { new PointF(l, b - len), new PointF(l, b), new PointF(l + len, b) });
                g.DrawLines(pen, new[] { new PointF(r - len, b), new PointF(r, b), new PointF(r, b - len) });
            }
            bool rec = ScreenCapture.Recording; bool blink = (Environment.TickCount / 500) % 2 == 0;
            Color dot = rec ? (blink ? Color.FromArgb(255, 69, 58) : Color.FromArgb(150, 255, 69, 58)) : w;
            using (var b = new SolidBrush(dot)) g.FillEllipse(b, s / 2f - s * 0.1f, s / 2f - s * 0.1f, s * 0.2f, s * 0.2f);
            if (delayLeft > 0) Txt(g, delayLeft.ToString(), s * 0.3f, FontStyle.Bold, Color.White, new RectangleF(0, 0, s, s), StringAlignment.Center, StringAlignment.Center, null);
        }

        public override bool Click() { if (delayLeft == 0) Shoot(ShotKind.Monitor, 0); else ScreenCapture.CancelCountdown(); return true; }

        // Right-click panel: the extra modes.
        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow>();
            l.Add(WidgetRow.Title("Screenshot"));
            l.Add(WidgetRow.Buttons(WidgetRow.B("Screen", () => Shoot(ShotKind.Monitor, 0)), WidgetRow.B("Window", () => Shoot(ShotKind.Window, 0)), WidgetRow.B("Region", () => Shoot(ShotKind.Region, 0))));
            l.Add(WidgetRow.Buttons(WidgetRow.B("Repeat last region", () => Shoot(ShotKind.Repeat, 0))));
            l.Add(WidgetRow.Buttons(WidgetRow.B("3 s", () => Shoot(ShotKind.Monitor, 3)), WidgetRow.B("5 s", () => Shoot(ShotKind.Monitor, 5)), WidgetRow.B("10 s", () => Shoot(ShotKind.Monitor, 10))));
            var rec = WidgetRow.Buttons(WidgetRow.B(ScreenCapture.Recording ? "Stop recording" : "Record screen", () => { Widgets.ClosePopover(); ScreenCapture.ToggleRecord(); }));
            rec.Col = Color.FromArgb(255, 69, 58); rec.BtnOn = new List<bool> { ScreenCapture.Recording };
            l.Add(rec);
            l.Add(WidgetRow.Buttons(WidgetRow.B("Open Screenshots folder", ShotFolder.Open)));
            return l;
        }

        // Capture is the shared ScreenCapture.cs; the short wait lets the panel leave the screen first.
        void Shoot(ShotKind kind, int delaySeconds)
        {
            Widgets.ClosePopover();
            var t = new System.Windows.Forms.Timer { Interval = 350 };
            t.Tick += (s, e) =>
            {
                t.Stop(); t.Dispose();
                ScreenCapture.Take(kind, delaySeconds, true, Done);
            };
            t.Start();
        }

        // The corner popup (CaptureActions.cs). No white flash: the capture itself shows nothing on screen.
        internal static void Done(Shot shot) { CaptureAfter.Shot(shot); }
    }

    // ===================================================================== Quick actions
    sealed class QuickWidget : DockWidget
    {
        public override string Id { get { return "quick"; } }
        public override string Category { get { return "System"; } }
        public override string Name { get { return "Quick Actions"; } }
        public override string Desc { get { return "Wi-Fi, Bluetooth, Night Light, Battery Saver and volume in one panel."; } }

        bool? wifi, bt, night; float vol; bool muted; volatile bool reading; DateTime readAt = DateTime.MinValue, hold = DateTime.MinValue;

        public override void Tick()
        {
            if (reading || (DateTime.Now - readAt).TotalSeconds < 3 || DateTime.Now < hold) return;
            reading = true;
            Task.Run(() =>
            {
                bool? a = null, b = null, c = null; float v = vol; bool m = muted;
                try { a = DeviceFeed.RadioOn("WiFi"); b = DeviceFeed.RadioOn("Bluetooth"); c = NightLight.IsOn(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { v = Audio.Volume; m = Audio.Muted; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { if (DateTime.Now >= hold) saver = BatterySaver.IsOn; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                if (DateTime.Now >= hold) { wifi = a; bt = b; night = c; vol = v; muted = m; }
                readAt = DateTime.Now; reading = false;
            });
        }

        bool saver;
        public override string Sig() { return wifi + "|" + bt + "|" + night + "|" + saver + "|" + muted + "|" + (int)(vol * 10); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(70, 70, 78), Color.FromArgb(40, 40, 46));
            string[] glyph = { "", "", "", muted || vol <= 0.001f ? "" : "" };
            bool?[] st = { wifi, bt, night, !muted };
            Color[] on = { Color.FromArgb(10, 132, 255), Color.FromArgb(10, 132, 255), Color.FromArgb(255, 159, 10), Color.FromArgb(235, 235, 240) };
            float d = s * 0.3f, gap = s * 0.08f, x0 = (s - 2 * d - gap) / 2;
            for (int i = 0; i < 4; i++)
            {
                var r = new RectangleF(x0 + (i % 2) * (d + gap), x0 + (i / 2) * (d + gap), d, d);
                using (var b = new SolidBrush(st[i] == true ? on[i] : Color.FromArgb(60, 255, 255, 255))) g.FillEllipse(b, r);
                Txt(g, glyph[i], d * 0.5f, FontStyle.Regular, st[i] == true && i == 3 ? Color.FromArgb(50, 50, 56) : Color.White, r, StringAlignment.Center, StringAlignment.Center, "Segoe MDL2 Assets");
            }
        }

        void Flip(int i)
        {
            bool? cur = i == 0 ? wifi : i == 1 ? bt : night;
            if (cur == null) return;
            bool want = !cur.Value;
            if (i == 0) wifi = want; else if (i == 1) bt = want; else night = want;
            hold = DateTime.Now.AddSeconds(4);
            Task.Run(() =>
            {
                try { if (i == 2) NightLight.Set(want); else DeviceFeed.SetRadio(i == 0 ? "WiFi" : "Bluetooth", want); } catch (Exception e) { Program.Log(e); }
                readAt = DateTime.MinValue;
            });
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow>();
            l.Add(WidgetRow.Title("Quick Actions"));
            var r = WidgetRow.Buttons(WidgetRow.B("Wi-Fi", () => Flip(0)), WidgetRow.B("Bluetooth", () => Flip(1)), WidgetRow.B("Night Light", () => Flip(2)));
            r.BtnOn = new List<bool> { wifi == true, bt == true, night == true };
            l.Add(r);
            var sr = WidgetRow.Buttons(WidgetRow.B("Battery Saver", () => { bool want = !saver; saver = want; hold = DateTime.Now.AddSeconds(3); Task.Run(() => BatterySaver.Set(want)); }));
            sr.BtnOn = new List<bool> { saver };
            l.Add(sr);
            var vr = WidgetRow.Bar("Volume", muted ? "Muted" : (int)(vol * 100) + "%", muted ? 0 : vol, Color.White);
            vr.OnFrac = f => { try { Audio.SetLatest(f); vol = f; muted = false; hold = DateTime.Now.AddSeconds(2); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
            l.Add(vr);
            l.Add(WidgetRow.Buttons(WidgetRow.B(muted ? "Unmute" : "Mute", () => { try { Audio.Muted = !Audio.Muted; muted = !muted; hold = DateTime.Now.AddSeconds(2); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } })));
            return l;
        }
    }
}
