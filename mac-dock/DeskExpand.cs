// Click a desktop widget and it grows into a larger detail view; click anywhere else (or press Esc) and it goes back.
// The compositor runs the motion (FanGpu.cs), so it moves at the screen's own refresh rate; without a usable graphics
// card the view scales on the processor, one step per refresh. Setting (dock.txt): desktop-widget-expand.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class DeskExpand : Form
    {
        const int W = 520, H = 560;
        const double OpenMs = DeskGlide.OpenMs, CloseMs = DeskGlide.CloseMs;
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint process);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

        public static bool Enabled { get { return SetCfg.GetBool("desktop-widget-expand", true); } }
        static DeskExpand open;

        public static void Open(DeskWindow from)
        {
            DeskWidgets.Used(from.Item.Face().Type);
            if (open != null && !open.IsDisposed) { bool same = open.from == from; open.Dismiss(); if (same) return; }
            try
            {
                string sheet = DeskArt.SheetFor(from.Item.Face());
                if (sheet != null && IslandForm.OpenSheetFromDesk(sheet, from)) { Program.Log("Widget " + from.Item.Face().Type + " opened the Island view " + sheet); return; }
                open = new DeskExpand(from); open.Begin();
            }
            catch (Exception e) { Program.Log("Widget expand: " + e); if (open != null) open.Dispose(); open = null; }
        }

        public static void Shut() { if (open != null && !open.IsDisposed) open.Dismiss(); }
        public static void SavePicture(string path) { if (open != null && open.surface != null) open.surface.Bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png); }
        public static DeskWindow From { get { return open == null ? null : open.from; } }
        public static Rectangle Area { get { return open == null ? Rectangle.Empty : open.Bounds; } }

        readonly DeskWindow from;
        readonly DeskItem item; // the widget that was clicked (a stack's front card)
        readonly float scale;
        readonly Surface surface;
        Surface moving;
        readonly FrameTimer frames;
        readonly FrameClock clock = new FrameClock();
        readonly System.Windows.Forms.Timer live = new System.Windows.Forms.Timer { Interval = 100 };
        readonly System.Windows.Forms.Timer step = new System.Windows.Forms.Timer();
        readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
        double shown; bool closing, settled, mouseWasDown = true;
        string drawn;
        int beat, settledAt;

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80; return cp; } }

        DeskExpand(DeskWindow w)
        {
            from = w;
            item = w.Item.Face();
            Screen s = DeskWidgets.ScreenOf(w.Item);
            Rectangle a = Free(s), tile = w.Bounds;
            scale = Math.Min(Dpi.Of(s), Math.Min((a.Width - 16f) / W, (a.Height - 16f) / H));
            int wide = (int)(W * scale), high = (int)(H * scale);
            Point at = DeskGlide.Anchor(tile, a, wide, high);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            KeyPreview = true;
            Text = "";
            Bounds = new Rectangle(at.X, at.Y, wide, high);
            surface = new Surface(wide, high);
            frames = new FrameTimer(this);
            frames.Tick += (o, e) => Frame();
            live.Tick += (o, e) => { try { Live(); } catch (Exception ex) { Program.Log("Widget view: " + ex.Message); } };
            DeskArt.EditPins = false;
            DeskArt.MonthShift = 0;
            DeskArt.ScreenDay = 0;
            DeskArt.ForgetUndo();
            DeskArt.Sticky = item.Type == "stickies" ? new StickyEditor(item) : null;
        }

        // The monitor work area without the menu bar at the top and the dock at the bottom (neither reserves space).
        internal static Rectangle Free(Screen s)
        {
            Rectangle a = s.WorkingArea;
            int top = a.Top, bottom = a.Bottom;
            float k = Dpi.Of(s);
            foreach (Form f in Application.OpenForms)
            {
                if (!f.Visible || Screen.FromRectangle(f.Bounds).DeviceName != s.DeviceName) continue;
                if (f is TopBar && f.Top <= s.Bounds.Top + 1) top = Math.Max(top, Math.Min(f.Bottom, s.Bounds.Top + (int)(48 * k)));
                else if (f is DockForm) bottom = Math.Min(bottom, s.Bounds.Bottom - (int)(78 * k));
            }
            return Rectangle.FromLTRB(a.Left, top, a.Right, Math.Max(top + 200, bottom));
        }

        void Begin()
        {
            Render();
            if (Motion.Reduced) { Show(); DeskGlide.Hold(from, true); Settle(); return; }
            shown = 0;
            // shown and drawn in full while still off screen, blur and all
            IntPtr made = Handle; // the window must exist to be held
            DeskGlide.Hold(this, true);
            Show();
            Blur(new RectangleF(0, 0, Width, Height), DeskArt.PanelRadius * scale);
            surface.Present(Handle, Left, Top);
            try { if (Glide(false)) return; }
            catch (Exception e) { FanGpu.Fail(e); Drop(); }
            Frame();          // the first picture already has its blur and tint
            DeskGlide.Hold(this, false);
            DeskGlide.Hold(from, true); // the tile is now the thing that grows
            clock.Reset(); frames.Start();
        }

        // The view is where it belongs: listen.
        void Settle()
        {
            if (closing) return;
            settled = true; shown = 1; settledAt = Environment.TickCount;
            FanGpu g = gpu;
            Blur(new RectangleF(0, 0, Width, Height), DeskArt.PanelRadius * scale);
            surface.Present(Handle, Left, Top);
            DeskGlide.Swap(g, false, this);
            if (g != null) Later(50, () => { if (gpu == g) Drop(); });
            NetFeed feed = DeskNet.Of(item.Type);
            if (feed != null) feed.Want(false, true);
            Activate(); SetForegroundWindow(Handle);
            live.Start();
            Program.Log("Widget " + item.Type + " expanded at " + Left + "," + Top + " scale " + scale.ToString("0.###", CultureInfo.InvariantCulture));
        }

        void Blur(RectangleF r, float radius) { LiveBlur.Set(this, new GlassShape(r, radius)); }

        void Dismiss()
        {
            if (closing) return;
            uint front; GetWindowThreadProcessId(Win32.GetForegroundWindow(), out front);
            Program.Log("Widget view " + item.Type + " closing; front process " + front + ", by " + new System.Diagnostics.StackTrace().GetFrame(1).GetMethod().Name);
            closing = true; live.Stop(); frames.Stop();
            if (fx != null) fx.Reset();
            if (open == this) open = null;
            if (!from.IsDisposed) from.Refresh(true);
            if (Motion.Reduced || from.IsDisposed) { Finish(); return; }
            if (!settled) DeskGlide.Hold(this, false); // closed on the way up
            Drop();
            try { if (Glide(true)) return; }
            catch (Exception e) { FanGpu.Fail(e); Drop(); }
            DeskGlide.Hold(this, false);
            shown = Math.Max(0, Math.Min(1, shown));
            clock.Reset(); Frame(); frames.Start();
        }

        // The tile comes back before the view goes, so the glass never disappears in between.
        void Finish() { DeskGlide.Hold(from, false); Close(); }

        // ---------- motion: one timing and curve for every widget ----------

        // One step per screen refresh. The blur and tint are at full strength in every frame: only the shape and the
        // content move.
        void Frame()
        {
            double dt = clock.Next();
            PopAnim.Touch();
            shown = closing ? shown - dt * 1000 / CloseMs : shown + dt * 1000 / OpenMs;
            if (closing && shown <= 0) { frames.Stop(); Finish(); return; }
            if (!closing && shown >= 1) { frames.Stop(); Settle(); return; }
            double u = Math.Max(0, Math.Min(1, shown));
            float p = (float)(closing ? 1 - DeskGlide.Curve(1 - u, true) : DeskGlide.Curve(u, false));
            Rectangle t = from.Bounds, b = Bounds;
            var now = new RectangleF((t.X - b.X) * (1 - p), (t.Y - b.Y) * (1 - p), t.Width + (b.Width - t.Width) * p, t.Height + (b.Height - t.Height) * p);
            float small = DeskArt.Radius * from.Zoom, radius = small + (DeskArt.PanelRadius * scale - small) * p;
            float mix = DeskGlide.Mix(p); // from the tile's picture to the large one
            if (moving == null) moving = new Surface(surface.Width, surface.Height);
            using (Graphics g = moving.Begin())
            using (GraphicsPath clip = Layered.RoundedRect(now, radius))
            {
                g.SetClip(clip);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                // weights add up to one, so the tint keeps its strength through the cross over
                Weighted(g, from.Picture, now, 1 - mix);
                Weighted(g, surface.Bitmap, now, mix);
            }
            Blur(now, radius);
            moving.Present(Handle, Left, Top);
        }

        static void Weighted(Graphics g, Bitmap b, RectangleF to, float alpha)
        {
            if (alpha <= 0.004f) return;
            using (var fade = new System.Drawing.Imaging.ImageAttributes())
            {
                fade.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = Math.Min(1, alpha) });
                g.DrawImage(b, Rectangle.Round(to), 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, fade);
            }
        }

        // ---------- content ----------

        string Signature()
        {
            string s = DeskArt.Signature(item) + DeskArt.ViewState + Theme.Light + DeskArt.MonthShift + "," + DeskArt.ScreenDay + DeskArt.EditPins;
            if (item.Type == "digital" || item.Type == "worldclock") s += DateTime.Now.Second;
            if (Note != null) s += Note.State;
            if (item.Type == "timer") { var t = DeskArt.Clock(item); s += t.Watch + " " + t.Running + t.Done + t.Length + t.Value.ToString("0.0", CultureInfo.InvariantCulture); }
            return s;
        }

        void Live()
        {
            // a press outside closes the view even when it never became the active window
            bool down = ((GetAsyncKeyState(1) | GetAsyncKeyState(2)) & 0x8000) != 0;
            if (down && !mouseWasDown && !Bounds.Contains(Cursor.Position) && !from.Bounds.Contains(Cursor.Position)) { Dismiss(); return; }
            mouseWasDown = down;
            if (from.IsDisposed) { Dismiss(); return; }
            if (++beat % 10 == 0) DeskArt.Feed(new List<DeskWindow> { from }, beat / 10);
            if (Signature() != drawn) { Render(); Present(); }
        }

        void Render()
        {
            drawn = Signature();
            hits.Clear();
            using (Graphics g = surface.Begin())
            {
                g.ScaleTransform(scale, scale);
                try { DeskArt.Detail(g, item, new RectangleF(0, 0, W, H), hits); }
                catch (Exception e) { Program.Log("Widget view " + item.Type + ": " + e.Message); }
            }
        }

        void Again() { if (!closing) { Render(); if (settled) Present(); } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (fx != null) fx.Up();
            if (e.Button != MouseButtons.Left || closing || !settled) return;
            if (Note != null && Note.Up()) return; // the end of a text selection
            var at = new PointF(e.X / scale, e.Y / scale);
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].Key.Contains(at))
                {
                    Fx.Fade(surface);
                    try { hits[i].Value(); } catch (Exception ex) { Program.Log(ex); }
                    Again();
                    return;
                }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Dismiss(); return; }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            DeskItem i = item; char c = e.KeyChar;
            if (i.Type == "calculator")
            {
                if (c == '\r' || c == '=') DeskArt.CalcKey(i, "=");
                else if (c == '\b') DeskArt.CalcKey(i, "Del");
                else if (c == '*') DeskArt.CalcKey(i, "×");
                else if (c == '/') DeskArt.CalcKey(i, "÷");
                else if (c == '-') DeskArt.CalcKey(i, "−");
                else if (char.IsDigit(c) || "+.%()^".IndexOf(c) >= 0) DeskArt.CalcKey(i, c.ToString());
                else return;
            }
            else if (i.Type == "stickies" && Note != null) Note.Type(c);
            else return;
            e.Handled = true;
            Again();
        }

        // A window of MacDock closing just as this one lands can take the focus for a moment: take it back instead.
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!settled) return;
            if (unchecked(Environment.TickCount - settledAt) < 600) { Later(60, () => { if (!closing) { Activate(); SetForegroundWindow(Handle); } }); return; }
            Dismiss();
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (open == this) open = null;
                DeskGlide.Hold(from, false);
                Drop();
                if (fx != null) fx.Dispose();
                live.Dispose(); step.Dispose(); frames.Dispose(); surface.Dispose();
                if (moving != null) moving.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------- what the large view shows, in 96-dpi units (520 x 560) ----------

    static partial class DeskArt
    {
        public static int MonthShift;

        public static void Detail(Graphics g, DeskItem i, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits, bool moving = false)
        {
            onTile = false;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            bool sky = i.Type == "weather" && WeatherFeed.NetOn && WeatherFeed.Data != null;
            using (GraphicsPath p = Layered.RoundedRect(r, PanelRadius))
            {
                Glass(g, p, r, moving, true);
                if (sky) WxArt.FillSky(g, p, r, WeatherFeed.Data, 255);
            }
            Rim(g, r, PanelRadius);
            if (i.Type != "photos" && i.Type != "stickies" && i.Type != "applemusic" && !sky) Title(g, Array.Find(Types, t => t[0] == i.Type)[1]);
            if (!DetailMine(g, i, hits))
            switch (i.Type)
            {
                case "clock": ClockView(g, r); break;
                case "digital": DigitalView(g, r); break;
                case "calendar": CalendarView(g, hits); break;
                case "agenda": AgendaView(g, hits); break;
                case "weather": if (sky) WeatherView(g, r, WeatherFeed.Data); else Scaled(g, i, hits); WeatherActions(g, hits); break;
                case "reminders": RemindersView(g, hits); break;
                case "notes": NotesView(g, hits); break;
                case "battery": BatteryView(g); break;
                case "music": MusicView(g, hits); break;
                case "system": SystemView(g); break;
                case "sensors": SensorView(g, i, hits); break;
                case "worldclock": WorldView(g, i, hits); break;
                case "calculator": CalcView(g, i, hits); break;
                case "screentime": ScreenView(g, i, hits); break;
                case "shortcuts": PinsView(g, i, hits); break;
                case "activity": ActivityView(g); break;
                case "photos": PhotosView(g, i, r, hits); break;
                case "stickies": StickyView(g, i, r, hits); break;
                case "timer": TimerView(g, i, hits); break;
                case "netdisk": NetView(g); break;
                case "switches": Scaled(g, i, hits); break;
                case "islandcard": IslandView(g, i, hits); break;
                case "actions": Actions(g, new RectangleF(40, 90, 440, 400), 3, hits); break;
                case "stocks": StocksView(g, hits); break;
                case "gold": GoldView(g, hits); break;
                case "cricket": CricketView(g, hits); break;
                case "funds": FundsView(g, hits); break;
                case "applemusic": AppleMusicView(g, hits); break;
                case "podcasts": PodcastsView(g, hits); break;
                case "news": NewsView(g, hits); break;
                case "browser": BrowserView(g, hits); break;
                case "tips": TipsView(g, hits); break;
                case "journal": JournalView(g, hits); break;
            }
            if (i.Type == "calendar" || i.Type == "agenda" || i.Type == "reminders" || i.Type == "notes") Toast(g, hits);
        }

        // The large tile drawn bigger in the middle; its hit areas move with it.
        static void Scaled(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            const float K = 1.35f, X = (520 - 344 * K) / 2, Y = 60;
            var own = new List<KeyValuePair<RectangleF, Action>>();
            GraphicsState state = g.Save();
            g.TranslateTransform(X, Y); g.ScaleTransform(K, K);
            var tile = new DeskItem { Id = i.Id, Type = i.Type, Size = 2, Data = i.Data };
            var area = new RectangleF(0, 0, 344, 344);
            if (i.Type == "switches") Switches(g, area, 2, own);
            else Weather(g, area, tile.Size);
            g.Restore(state);
            foreach (var h in own) Hit(hits, new RectangleF(X + h.Key.X * K, Y + h.Key.Y * K, h.Key.Width * K, h.Key.Height * K), h.Value);
        }

        static void ClockView(Graphics g, RectangleF r)
        {
            DateTime now = DateTime.Now;
            Face(g, r.Width / 2, 262, 190, true);
            T(g, now.ToString("dddd, d MMMM yyyy"), 17, true, Ink, 20, 474, r.Width - 40, 24, StringAlignment.Center);
            T(g, TimeZoneInfo.Local.StandardName, 13, false, Dim, 20, 502, r.Width - 40, 20, StringAlignment.Center);
        }

        static void DigitalView(Graphics g, RectangleF r)
        {
            DateTime now = DateTime.Now;
            bool h24 = WeatherFeed.Hours24;
            T(g, now.ToString("dddd, d MMMM"), 22, true, Orange, 20, 110, r.Width - 40, 30, StringAlignment.Center);
            T(g, now.ToString(h24 ? "HH:mm:ss" : "h:mm:ss", Inv), 96, true, Ink, 0, 160, r.Width, 120, StringAlignment.Center);
            T(g, h24 ? "" : now.ToString("tt", Inv), 22, true, Dim, 20, 285, r.Width - 40, 28, StringAlignment.Center);
            int week = CultureInfo.CurrentCulture.Calendar.GetWeekOfYear(now, CalendarWeekRule.FirstFourDayWeek, DayOfWeek.Monday);
            Row(g, 356, "Week", week.ToString()); Row(g, 408, "Day of the year", now.DayOfYear + " of " + (DateTime.IsLeapYear(now.Year) ? 366 : 365)); Row(g, 460, "Time zone", TimeZoneInfo.Local.StandardName);
        }

        static void Row(Graphics g, float y, string name, string value)
        {
            Fill(g, Faint, new RectangleF(28, y, 464, 42), 12);
            T(g, name, 14, false, Dim, 44, y, 220, 42);
            T(g, value, 15, true, Ink, 190, y, 286, 42, StringAlignment.Far);
        }

        static void CalendarView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            DateTime today = DateTime.Today, month = new DateTime(today.Year, today.Month, 1).AddMonths(MonthShift);
            T(g, month.ToString("MMMM yyyy"), 18, true, Red, 28, 60, 260, 30);
            Pill(g, hits, new RectangleF(318, 60, 44, 30), "<", false, () => MonthShift--);
            Pill(g, hits, new RectangleF(368, 60, 70, 30), "Today", false, () => MonthShift = 0);
            Pill(g, hits, new RectangleF(444, 60, 44, 30), ">", false, () => MonthShift++);
            DayOfWeek start = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            int lead = ((int)month.DayOfWeek - (int)start + 7) % 7, days = DateTime.DaysInMonth(month.Year, month.Month);
            float cw = 464f / 7;
            for (int k = 0; k < 7; k++) T(g, CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames[((int)start + k) % 7], 12, true, Dim, 28 + k * cw, 102, cw, 20, StringAlignment.Center);
            for (int d = 1; d <= days; d++)
            {
                int k = lead + d - 1;
                float x = 28 + (k % 7) * cw, y = 126 + (k / 7) * 44;
                bool now = month.AddDays(d - 1) == today;
                if (now) Dot(g, Red, x + cw / 2, y + 20, 19);
                T(g, d.ToString(), 17, now, now ? Color.White : Ink, x, y, cw, 40, StringAlignment.Center);
            }
            List<CalEvent> l = Coming();
            float at = 400;
            T(g, l.Count == 0 ? "No coming events" : "Up next", 13, true, Dim, 28, at, 300, 20);
            foreach (CalEvent e in l.Take(2)) { at += 40; EventRow(g, e, at - 16); EventActions(g, e, at - 16, hits); }
            Holiday(g, month);
            Pill(g, hits, new RectangleF(374, 18, 114, 30), "New event", true, () => { Rectangle tile = DeskExpand.Area; After(() => IslandForm.NewEventFromDesk(MonthShift == 0 ? today : month, tile)); }, 12);
        }

        static void EventRow(Graphics g, CalEvent e, float y)
        {
            Fill(g, LocalEvents.Colours[Math.Max(0, e.Colour) % LocalEvents.Colours.Length], new RectangleF(28, y + 3, 4, 30), 2);
            T(g, e.Title, 14, true, Ink, 40, y, 448, 19);
            T(g, Day(e.Start) + (e.AllDay ? "" : ", " + WeatherFeed.Clock(e.Start) + " - " + WeatherFeed.Clock(e.End)), 12, false, Dim, 40, y + 19, 448, 17);
        }

        static void AgendaView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            T(g, DateTime.Today.ToString("dddd d MMMM").ToUpper(), 13, true, Red, 28, 58, 460, 20);
            List<CalEvent> l = Coming();
            if (l.Count == 0) { T(g, "No coming events in the next two weeks", 15, false, Dim, 28, 260, 464, 24, StringAlignment.Center); return; }
            float y = 92;
            foreach (CalEvent e in l.Take(10)) { EventRow(g, e, y); EventActions(g, e, y, hits); y += 45; }
        }

        static void WeatherView(Graphics g, RectangleF r, WxData d)
        {
            Color white = Color.White, soft = Color.FromArgb(200, 255, 255, 255);
            T(g, d.Place, 22, true, white, 28, 18, 360, 28);
            T(g, Deg(d.Temp), 72, false, white, 24, 48, 220, 84);
            WxArt.Icon(g, d.Code, d.Day, 450, 60, 1.8f, 255);
            T(g, WxArt.Condition(d.Code), 16, true, white, 240, 90, 252, 22, StringAlignment.Far);
            if (d.DMax.Length == 0) return;
            T(g, "H:" + Deg(d.DMax[0]) + "  L:" + Deg(d.DMin[0]), 15, false, soft, 240, 114, 252, 20, StringAlignment.Far);
            DateTime now = DateTime.UtcNow.AddSeconds(d.Offset);
            int first = 0;
            while (first + 1 < d.HTime.Length && WeatherFeed.At(d.HTime[first + 1]) <= now) first++;
            for (int n = 0; n < Math.Min(9, d.HTime.Length - first); n++)
            {
                int k = first + n; float x = 22 + n * 53;
                T(g, n == 0 ? "Now" : WeatherFeed.Hour(WeatherFeed.At(d.HTime[k])), 12, true, soft, x - 4, 152, 60, 17, StringAlignment.Center);
                WxArt.Icon(g, d.HCode[k], d.HDay[k] > 0, x + 26, 190, 1, 255);
                T(g, Deg(d.HTemp[k]), 15, true, white, x, 208, 52, 20, StringAlignment.Center);
            }
            using (var pen = new Pen(Color.FromArgb(60, 255, 255, 255))) g.DrawLine(pen, 28, 240, r.Width - 28, 240);
            int days = Math.Min(7, Math.Min(d.DTime.Length, d.DMax.Length));
            double lo = d.DMin.Take(days).Min(), hi = d.DMax.Take(days).Max(), span = Math.Max(1, hi - lo);
            for (int n = 0; n < days; n++)
            {
                float y = 246 + n * 33;
                T(g, n == 0 ? "Today" : WeatherFeed.At(d.DTime[n]).ToString("dddd"), 15, true, white, 28, y, 130, 32);
                WxArt.Icon(g, d.DCode[n], true, 190, y + 16, 1, 255);
                T(g, Deg(d.DMin[n]), 15, false, soft, 226, y, 56, 32, StringAlignment.Far);
                Fill(g, Color.FromArgb(70, 255, 255, 255), new RectangleF(296, y + 13, 130, 6), 3);
                Fill(g, Orange, new RectangleF(296 + (float)((d.DMin[n] - lo) / span * 130), y + 13, Math.Max(6, (float)((d.DMax[n] - d.DMin[n]) / span * 130)), 6), 3);
                T(g, Deg(d.DMax[n]), 15, true, white, 436, y, 56, 32, StringAlignment.Far);
            }
        }

        static void MusicView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            MediaInfo m = MacDock.Feed.Media;
            var art = new RectangleF(110, 60, 300, 300);
            bool drawn = false;
            if (m != null && m.Art != null) try { Picture(g, m.Art, art, 18, true); drawn = true; } catch (Exception) { } // the picture can be replaced while it is read
            if (!drawn) { Fill(g, Faint, art, 18); CcGlyphs.Draw(g, "play", 260, 210, 5, Dim); }
            if (m != null) OpenOn(hits, art, new RectangleF(28, 376, 464, 52));
            T(g, m == null ? "Not playing" : m.Title, 20, true, Ink, 28, 376, 464, 28, StringAlignment.Center);
            T(g, m == null ? "" : m.Artist, 15, false, Dim, 28, 406, 464, 22, StringAlignment.Center);
            T(g, m == null ? "" : m.Album ?? "", 12.5f, false, Dim, 28, 430, 464, 18, StringAlignment.Center);
            Progress(g, new RectangleF(60, 458, 400, 6), Color.FromArgb(50, Ink), Ink, hits, true);
            Transport(g, 260, 514, 1.3f, 96, m != null && m.Playing, hits);
        }

        static void SystemView(Graphics g)
        {
            ActivityData.Sample();
            Ring(g, 100, 130, 56, SystemInfo.Cpu, Blue, SystemInfo.Cpu + "%");
            Ring(g, 260, 130, 56, SystemInfo.Ram, Purple, SystemInfo.Ram + "%");
            Ring(g, 420, 130, 56, SystemInfo.DiskPct, Green, SystemInfo.DiskPct + "%");
            string[] names = { "CPU", "Memory", "Disk" };
            for (int k = 0; k < 3; k++) T(g, names[k], 14, true, Dim, 40 + k * 160, 198, 120, 20, StringAlignment.Center);
            T(g, "Network", 13, true, Ink, 28, 240, 200, 20);
            Graph(g, ActivityData.Down, ActivityData.Up, new RectangleF(28, 266, 464, 90), Blue, Green);
            TimeSpan up = TimeSpan.FromMilliseconds((uint)Environment.TickCount);
            Row(g, 374, "Download", SystemInfo.Speed(SystemInfo.NetDownBps));
            Row(g, 426, "Upload", SystemInfo.Speed(SystemInfo.NetUpBps));
            Row(g, 478, "Running for", (up.Days > 0 ? up.Days + " d " : "") + up.Hours + " h " + up.Minutes + " min");
        }

        static void WorldView(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            List<string> chosen = Chosen(i);
            T(g, "Click a city to show or hide it. The first ones show on the widget.", 12, false, Dim, 28, 50, 464, 18);
            var order = chosen.Concat(MoreCities.Where(n => !chosen.Contains(n) && MacDock.Cities.Zone(n) != null)).Take(12).ToList();
            for (int k = 0; k < order.Count; k++)
            {
                string name = order[k];
                var r = new RectangleF(24 + (k % 2) * 240, 76 + (k / 2) * 78, 232, 70);
                bool on = chosen.Contains(name);
                Fill(g, on ? Color.FromArgb(60, Blue) : Faint, r, 16);
                DateTime t; string off;
                if (CityTime(name, out t, out off))
                {
                    MiniFace(g, r.X + 36, r.Y + 35, 26, t);
                    T(g, name, 14, true, Ink, r.X + 70, r.Y + 8, 156, 20);
                    T(g, WeatherFeed.Clock(t), 18, false, Ink, r.X + 70, r.Y + 28, 90, 24);
                    T(g, off.Substring(off.IndexOf(' ') + 1), 11, false, Dim, r.X + 160, r.Y + 33, 62, 16, StringAlignment.Far);
                }
                Hit(hits, r, () => { if (on) ClockCities.Remove(name); else ClockCities.Add(name); });
            }
        }

        static void CalcView(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            string e = i.Data ?? "", v = Answer(e);
            for (int k = 0; k < Math.Min(2, Sums.Count); k++) T(g, Sums[k], 12.5f, false, Dim, 28, 80 - k * 20, 464, 18, StringAlignment.Far);
            T(g, e.Length == 0 ? " " : e, 18, false, Dim, 28, 104, 464, 24, StringAlignment.Far);
            T(g, v ?? "...", v != null && v.Length > 14 ? 34 : 52, false, Ink, 28, 128, 464, 64, StringAlignment.Far);
            Keypad(g, i, new RectangleF(60, 200, 400, 330), 10, 22, hits);
            Pill(g, hits, new RectangleF(28, 18 + 40, 60, 28), "Del", false, () => CalcKey(i, "Del"), 12);
            Pill(g, hits, new RectangleF(96, 58, 66, 28), "Copy", false, () => { if (v != null) try { Clipboard.SetText(v); } catch (Exception ex) { Program.Log(ex); } }, 12);
        }

        static void PinsView(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            List<string> l = Pins(i);
            for (int k = 0; k < Math.Min(20, l.Count); k++)
            {
                string path = l[k];
                var cell = new RectangleF(24 + (k % 4) * 118, 60 + (k / 4) * 86, 118, 86);
                Bitmap icon = AppIcon(path);
                if (icon != null) g.DrawImage(icon, cell.X + 31, cell.Y + 4, 56, 56); else Fill(g, Faint, new RectangleF(cell.X + 31, cell.Y + 4, 56, 56), 14);
                T(g, System.IO.Path.GetFileNameWithoutExtension(path), 12, false, Ink, cell.X + 4, cell.Y + 64, 110, 18, StringAlignment.Center);
                if (EditPins)
                {
                    Dot(g, Red, cell.X + 34, cell.Y + 8, 10);
                    using (var pen = new Pen(Color.White, 2.4f)) g.DrawLine(pen, cell.X + 29, cell.Y + 8, cell.X + 39, cell.Y + 8);
                    Hit(hits, cell, () => { List<string> now = Pins(i); now.Remove(path); i.Data = string.Join("|", now); DeskWidgets.Save(); });
                }
                else Hit(hits, cell, () => { Run(path); DeskExpand.Shut(); });
            }
            Pill(g, hits, new RectangleF(140, 508, 110, 34), "Add", true, () => AddPin(i));
            Pill(g, hits, new RectangleF(270, 508, 110, 34), EditPins ? "Done" : "Remove", false, () => EditPins = !EditPins);
        }

        static void ActivityView(Graphics g)
        {
            int screen, hours, done;
            ActivityNumbers(out screen, out hours, out done);
            Rings(g, 260, 190, 124, 30, new[] { screen / (float)ScreenGoal, hours / (float)HourGoal, done / (float)DoneGoal });
            Row(g, 338, "Screen time (goal 6h)", ScreenUse.Span(screen));
            Row(g, 390, "Active hours (goal " + HourGoal + ")", hours.ToString());
            Row(g, 442, "Reminders done (goal " + DoneGoal + ")", done.ToString());
            Bars(g, ScreenUse.Read(false).Bars, new RectangleF(28, 498, 464, 42), Color.FromArgb(250, 17, 79));
        }

        static void PhotosView(Graphics g, DeskItem i, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            Album a = AlbumOf(i);
            if (a.Shown != null) Picture(g, a.Shown, new RectangleF(12, 12, 496, 482), 22, false);
            else T(g, a.Files.Length == 0 && !a.Busy ? "No pictures in this folder" : "Loading...", 15, false, Dim, 28, 240, 464, 24, StringAlignment.Center);
            Pill(g, hits, new RectangleF(24, 508, 56, 34), "<", false, () => a.Step--);
            Pill(g, hits, new RectangleF(88, 508, 56, 34), ">", false, () => a.Step++);
            Pill(g, hits, new RectangleF(210, 508, 140, 34), "Choose folder", true, () => After(() =>
            {
                using (var d = new MacFolderDialog { Description = "Pictures to show", SelectedPath = PhotoFolder(i) })
                    if (d.ShowDialog() == DialogResult.OK) { i.Data = d.SelectedPath; DeskWidgets.Save(); }
            }));
            Pill(g, hits, new RectangleF(386, 508, 110, 34), "Open", false, () => { if (a.ShownPath != null) { Run(a.ShownPath); DeskExpand.Shut(); } });
        }

        static void StickyView(Graphics g, DeskItem i, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            (Sticky != null && Sticky.Item == i ? Sticky : new StickyEditor(i)).Draw(g, r, hits);
        }

        static void TimerView(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            TimerState s = Clock(i);
            Segment(g, hits, new RectangleF(284, 18, 90, 28), "Timer", !s.Watch, () => ShowWatch = false, 12);
            Segment(g, hits, new RectangleF(382, 18, 110, 28), "Stopwatch", s.Watch, () => ShowWatch = true, 12);
            float part = s.Watch ? (float)(s.Elapsed % 60 / 60) : (float)(1 - s.Elapsed / s.Length);
            Ring(g, 260, 210, 128, (int)(Math.Max(0, part) * 100), Orange, "");
            T(g, Mmss(s.Watch ? s.Elapsed : s.Value, s.Watch), 58, false, Ink, 0, 174, 520, 72, StringAlignment.Center);
            if (s.Done) T(g, "Time is up", 15, true, Orange, 0, 256, 520, 22, StringAlignment.Center);
            Pill(g, hits, new RectangleF(130, 362, 120, 40), s.Running ? "Pause" : "Start", true, s.Toggle, 15);
            Pill(g, hits, new RectangleF(270, 362, 120, 40), "Reset", false, s.Reset, 15);
            if (!s.Watch)
            {
                int[] minutes = { 1, 5, 10, 25, 60 };
                for (int k = 0; k < minutes.Length; k++)
                {
                    int m = minutes[k];
                    Segment(g, hits, new RectangleF(36 + k * 92, 428, 80, 34), m + " min", s.Length == m * 60, () => { s.Reset(); s.Length = m * 60; });
                }
                Pill(g, hits, new RectangleF(150, 482, 100, 34), "- 1 min", false, () => s.Length = Math.Max(60, s.Length - 60));
                Pill(g, hits, new RectangleF(270, 482, 100, 34), "+ 1 min", false, () => s.Length = Math.Min(24 * 3600, s.Length + 60));
                return;
            }
            Pill(g, hits, new RectangleF(210, 416, 100, 32), "Lap", false, () => { if (s.Running) s.Laps.Add(s.Elapsed); });
            for (int k = 0; k < Math.Min(3, s.Laps.Count); k++) Lap(g, 458 + k * 30, s.Laps.Count - k, s.Laps[s.Laps.Count - 1 - k]);
        }

        static void Lap(Graphics g, float y, int n, double at)
        {
            T(g, "Lap " + n, 14, false, Dim, 120, y, 120, 24);
            T(g, Mmss(at, true), 14, true, Ink, 260, y, 140, 24, StringAlignment.Far);
        }

        static void NetView(Graphics g)
        {
            int n = ActivityData.Points - 1;
            T(g, "↓ " + Rate(ActivityData.Down[n]), 16, true, Blue, 28, 58, 220, 22);
            T(g, "↑ " + Rate(ActivityData.Up[n]), 16, true, Green, 272, 58, 220, 22, StringAlignment.Far);
            Graph(g, ActivityData.Down, ActivityData.Up, new RectangleF(28, 86, 464, 110), Blue, Green);
            T(g, "Disk read " + Rate(ActivityData.Read[n]), 14, true, Orange, 28, 216, 230, 20);
            T(g, "write " + Rate(ActivityData.Write[n]), 14, true, Purple, 272, 216, 220, 20, StringAlignment.Far);
            Graph(g, ActivityData.Read, ActivityData.Write, new RectangleF(28, 242, 464, 100), Orange, Purple);
            DriveRows(g, 28, 366, 464, 5);
        }
    }
}
