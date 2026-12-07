// Control Center tiles expanded in place (see CcMedia.cs for the shared grow animation): Wi-Fi, Bluetooth, Focus, Screen
// Mirroring, LocalSend, Night Light, Battery, Accessibility Shortcuts and Hearing show their list inside the grown card.
// The rows and their actions are the same ones the standalone panels use.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class GlassPanel
    {
        // The list a Control Center tile expands into (null: it doesn't expand).
        static string SheetOf(PanelRow r)
        {
            if (r.Key == null || (r.Kind != RowKind.Tile && r.Kind != RowKind.Round)) return null;
            if (r.Key == "stage#1") return "cast";
            switch (r.Key.Substring(0, Math.Max(0, r.Key.IndexOf('#'))))
            {
                case "wifi": return "wifi";
                case "bluetooth": return "bluetooth";
                case "focus": return "focus";
                case "cast": return "cast";
                case "localsend": return "localsend";
                case "airdrop": return "airdrop";
                case "nightlight": return "nightlight";
                case "battery": case "saver": return "battery";
                case "accessibility": return "accessibility";
                case "hearing": return "hearing";
                case "iphone": return "share";
                default: return null;
            }
        }

        // As in macOS: on a switch tile the icon toggles and the rest opens the list; other tiles open from anywhere.
        // A small round switch only toggles (right-click opens it).
        bool SheetOpens(PanelRow r, Point p, bool right)
        {
            string id = SheetOf(r);
            if (id == null || r.DragId != null || r.Resize != null || !r.Rect.Contains(p)) return false;
            bool toggles = r.Click != null && (id == "wifi" || id == "bluetooth" || id == "focus" || r.Key.StartsWith("saver"));
            if (right || !toggles) return true;
            if (r.Kind == RowKind.Round) return false;
            bool card = r.Rect.Height > Sx(CcLayout.Unit + 8);
            return card ? p.Y > r.Rect.Top + Sx(60) : p.X > r.Rect.Left + Sx(56);
        }

        void ExpandSheet(PanelRow tile)
        {
            if (media != null) return;
            string id = SheetOf(tile);
            ExpandMedia(tile, id);
            if (media != null && media.Sheet == id) Panels.SheetLoad(id, this);
        }

        int SheetHeight(List<PanelRow> list)
        {
            int h = Sx(52) + list.Skip(1).Sum(r => r.Height) + Sx(10);
            int max = DockForm.ClearBottom(Screen.FromPoint(anchor)) - Top - Gutter * 2;
            return Math.Max(Sx(120), Math.Min(h, max));
        }

        // New rows for the open list (a scan finished, a device connected).
        void SheetSet(List<PanelRow> list)
        {
            MediaView v = media;
            if (v == null || v.Sheet == null || list[0].Text != v.SheetRows[0].Text) return; // closed, or another tile's late result
            if (v.Moving || v.Dragging >= 0) { v.Pending = list; return; }
            v.Pending = null;
            v.SheetRows = list;
            int h = SheetHeight(list);
            if (h != v.Full.Height)
            {
                v.Full.Height = h;
                if (v.Body != null) { v.Body.Dispose(); v.Body = null; }
                int height = Math.Max(v.OldHeight, v.Full.Bottom + Gutter);
                if (height != Height)
                {
                    Height = height;
                    if (surface != null) { surface.Dispose(); surface = null; }
                    onSurface = null;
                }
                v.Glass.Dispose(); v.Tint.Dispose(); MediaGlass();
            }
            MediaRefresh();
        }

        // The small tile shows the state chosen in the list when it comes back.
        void SheetMirror()
        {
            MediaView v = media;
            bool? on = v.Sheet == "focus" ? DoNotDisturb.IsOn() : v.Sheet == "wifi" || v.Sheet == "bluetooth" ? v.SheetRows[0].Toggle : null;
            if (on == null || v.Row.Active == on.Value) return;
            v.Row.Active = on.Value; v.Row.Anim = on.Value ? 1 : 0;
            v.Row.Sub = on.Value ? "On" : "Off";
            v.Mini.Clear(new Rectangle(0, 0, v.Mini.Width, v.Mini.Height));
            DrawSheetMini();
        }

        void DrawSheetMini()
        {
            MediaView v = media;
            mediaBare = true;
            using (Graphics g = v.Mini.Begin())
            {
                MediaPrepare(g);
                g.TranslateTransform(-v.Card.X, -v.Card.Y);
                if (v.Row.Kind == RowKind.Round) DrawGlassRound(g, v.Row, false); else DrawGlassTile(g, v.Row, false);
            }
            mediaBare = false;
        }

        void DrawSheet(Graphics g, Color fg, Color dim)
        {
            MediaView v = media;
            Rectangle f = v.Full;
            v.Bars.Clear();
            PanelRow title = v.SheetRows[0];
            if (title.Toggle.HasValue)
                SheetSwitch(g, new Rectangle(f.Right - Sx(58), f.Top + Sx(15), Sx(42), Sx(24)), title);

            var area = Rectangle.FromLTRB(f.Left + Sx(8), f.Top + Sx(52), f.Right - Sx(8), f.Bottom - Sx(6));
            v.ScrollMax = Math.Max(0, v.SheetRows.Skip(1).Sum(r => r.Height) - area.Height);
            if (smoothOf != v || !smooth.Active) v.Scroll = Math.Min(v.Scroll, v.ScrollMax);
            GraphicsState state = g.Save();
            g.SetClip(area);
            int y = area.Top - v.Scroll;
            foreach (PanelRow row in v.SheetRows.Skip(1))
            {
                PanelRow r = row;
                var rc = new Rectangle(area.Left, y, area.Width, r.Height);
                y += r.Height;
                if (rc.Bottom <= area.Top || rc.Top >= area.Bottom) continue;
                Rectangle hit = Rectangle.Intersect(rc, area);
                bool clickable = r.Click != null && (r.Kind == RowKind.Item || r.Kind == RowKind.Button);
                if (clickable)
                {
                    if (v.Hits.Count == v.Hover) FillRound(g, rc, Sx(7), Color.FromArgb(48, fg));
                    v.Hits.Add(new KeyValuePair<Rectangle, Action>(hit, () => SheetClick(r)));
                }
                switch (r.Kind)
                {
                    case RowKind.Title:
                        MediaText(g, r.Text, semibold, fg, new RectangleF(rc.Left + Sx(8), rc.Top, rc.Width - Sx(60), rc.Height), StringAlignment.Near);
                        if (r.Toggle.HasValue) SheetSwitch(g, new Rectangle(rc.Right - Sx(50), rc.Top + (rc.Height - Sx(24)) / 2, Sx(42), Sx(24)), r);
                        break;
                    case RowKind.Big:
                        MediaText(g, r.Text, big, fg, new RectangleF(rc.Left + Sx(8), rc.Top, rc.Width - Sx(16), rc.Height * 46 / 66), StringAlignment.Near);
                        MediaText(g, r.Sub, small, dim, new RectangleF(rc.Left + Sx(10), rc.Top + rc.Height * 46 / 66, rc.Width - Sx(20), rc.Height * 20 / 66), StringAlignment.Near);
                        break;
                    case RowKind.Info:
                        int labelW = TextWidth(g, r.Text, body, rc.Width / 2);
                        MediaText(g, r.Text, body, dim, new RectangleF(rc.Left + Sx(8), rc.Top, labelW, rc.Height), StringAlignment.Near);
                        MediaText(g, r.Sub, body, fg, new RectangleF(rc.Left + Sx(16) + labelW, rc.Top, rc.Width - Sx(24) - labelW, rc.Height), StringAlignment.Far);
                        break;
                    case RowKind.Header:
                        MediaText(g, (r.Text ?? "").ToUpperInvariant(), header, dim, new RectangleF(rc.Left + Sx(8), rc.Top, rc.Width - Sx(16), rc.Height), StringAlignment.Near);
                        break;
                    case RowKind.Item:
                        if (r.Glyph != null || r.Half) { DrawFocusRow(g, r, rc, fg, dim); break; }
                        if (r.Checked) DrawCheck(g, rc.Left + Sx(16), rc.Top + rc.Height / 2f, Blue);
                        int spin = r.Spin ? Sx(24) : 0;
                        int subW = TextWidth(g, r.Sub, small, (rc.Width - Sx(30)) * 55 / 100);
                        MediaText(g, r.Text, body, fg, new RectangleF(rc.Left + Sx(30), rc.Top, rc.Width - Sx(38) - spin - (subW == 0 ? 0 : subW + Sx(8)), rc.Height), StringAlignment.Near);
                        if (subW > 0) MediaText(g, r.Sub, small, dim, new RectangleF(rc.Right - Sx(8) - spin - subW, rc.Top, subW, rc.Height), StringAlignment.Far);
                        if (r.Spin) DrawSpinner(g, rc.Right - Sx(16), rc.Top + rc.Height / 2f, dim);
                        break;
                    case RowKind.Button:
                        MediaText(g, r.Text, body, fg, new RectangleF(rc.Left + Sx(10), rc.Top, rc.Width - Sx(20), rc.Height), StringAlignment.Near);
                        break;
                    case RowKind.Slider:
                        var track = new Rectangle(rc.Left + Sx(12), rc.Top + rc.Height / 2 - Sx(3), rc.Width - Sx(24), Sx(6));
                        MediaBar(g, track, r.Value, fg);
                        SliderKnob.Draw(g, track, r.Value, v.Dragging == v.Bars.Count, PanelRow.Scale, fg, Color.FromArgb(62, fg), "sheet" + v.Bars.Count, () => { if (media != null) MediaRefresh(); });
                        v.Bars.Add(new DisplayBar { Track = track, Hit = Rectangle.Intersect(rc, area), Value = r.Value,Set = at => { r.Value = at; if (r.ValueChanged != null) r.ValueChanged(at); } });
                        break;
                    case RowKind.Custom:
                        DrawShare(g, rc, fg, dim);
                        break;
                    case RowKind.Separator:
                        using (var pen = new Pen(Color.FromArgb(40, fg))) g.DrawLine(pen, rc.Left + Sx(8), rc.Top + rc.Height / 2, rc.Right - Sx(8), rc.Top + rc.Height / 2);
                        break;
                }
            }
            g.Restore(state);
        }

        void SheetSwitch(Graphics g, Rectangle r, PanelRow row)
        {
            DrawSwitch(g, r, row.Toggle.Value, Theme.Light);
            media.Hits.Add(new KeyValuePair<Rectangle, Action>(r, () =>
            {
                row.Toggle = !row.Toggle.Value;
                if (row.Toggled != null) row.Toggled(row.Toggle.Value);
            }));
        }

        void SheetClick(PanelRow r)
        {
            Action click = r.Click;
            if (r.KeepOpen) { click(); MediaRefresh(); }
            else { BeginClose(); click(); }
        }

        // 200 ms poll: only a spinning row needs a redraw.
        bool SheetPoll()
        {
            if (media.Sheet != "share") return media.SheetRows.Any(r => r.Spin);
            if (shareSeen != ShareCard.State) { shareSeen = ShareCard.State; SheetSet(ShareCard.Rows()); }
            return false;
        }

        SmoothScroll smooth; MediaView smoothOf;

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (LevelWheel(e)) return;
            MediaView v = media;
            if (v == null || v.Sheet == null || v.Moving) return;
            if (smoothOf != v)
            {
                smoothOf = v;
                smooth = new SmoothScroll(this, () => v.Scroll, to => v.Scroll = (int)Math.Round(to), () => v.ScrollMax, () => v.Full.Height - Sx(58), MediaRefresh);
            }
            smooth.Wheel(e.Delta, Sx(40) / 120f);
        }
    }

    static partial class Panels
    {
        // Shows what is already known at once, then reads the live state in the background.
        internal static List<PanelRow> SheetFirst(string id, GlassPanel panel)
        {
            if (id == "share") { ShareCard.Enter(); return ShareCard.Rows(); }
            List<PanelRow> rows = null;
            try { if (id != "localsend" && id != "battery") rows = CachedRows(id, panel); }
            catch (Exception ex) { Program.Log(ex); }
            if (rows != null) return rows;
            string name = id == "wifi" ? "Wi-Fi" : id == "bluetooth" ? "Bluetooth" : id == "cast" ? "Screen Mirroring" : id == "localsend" ? "LocalSend" : id == "airdrop" ? "AirDrop"
                : id == "nightlight" ? "Night Light" : id == "battery" ? "Battery" : id == "accessibility" ? "Accessibility Shortcuts" : id == "hearing" ? "Hearing" : "Focus";
            return new List<PanelRow> { PanelRow.Title(name), PanelRow.Info("Status", "Loading...") };
        }

        internal static void SheetLoad(string id, GlassPanel panel)
        {
            switch (id)
            {
                case "wifi": Background(panel, () => WifiRows(panel)); Background(panel, () => WifiRows(panel, true)); break;
                case "bluetooth": Background(panel, () => BluetoothRows(panel)); break;
                case "cast": Background(panel, () => CastRows(panel)); Task.Run(() => CastScan(panel, 25)); break;
                case "localsend": Background(panel, () => LocalSendRows(panel)); break;
                case "airdrop": AirDropLive(panel); break;
                case "nightlight": Background(panel, () => { if (NightLight.NeedsRead) NightLight.ReadActual(); return NightLightRows(); }); break;
                case "battery": Background(panel, BatteryRows); break;
                case "accessibility": Background(panel, AccessibilityRows); break;
                case "hearing": Background(panel, HearingRows); break;
                case "focus": Background(panel, () => FocusRows(panel)); break;
            }
        }

        // Focus, laid out as in macOS: the modes with their round icons, the durations under the active mode (Do Not
        // Disturb when none is on), then Focus Settings. On Windows every mode is Do Not Disturb under its own name.
        static List<PanelRow> FocusRows(GlassPanel panel)
        {
            string active = DoNotDisturb.IsOn() ? CcFocus.Mode : null;
            DateTime? until = active != null ? CcFocus.Until : null;
            DateTime now = DateTime.Now;
            var rows = new List<PanelRow> { PanelRow.Title("Focus", active != null, want => Task.Run(() =>
            {
                CcFocus.Set(want ? CcFocus.Mode : null, null);
                DoNotDisturb.Set(want);
                Background(panel, () => FocusRows(panel));
            })) };
            Action<PanelRow, string, DateTime?> press = (row, mode, end) =>
            {
                row.KeepOpen = true;
                row.Click = () => Task.Run(() =>
                {
                    CcFocus.Set(mode, end);
                    DoNotDisturb.Set(mode != null);
                    Background(panel, () => FocusRows(panel));
                });
                rows.Add(row);
            };
            foreach (string[] m in CcFocus.Modes)
            {
                string id = m[0];
                bool on = active == id;
                string sub = !on ? null : until.HasValue ? "Until " + until.Value.ToShortTimeString() : "On";
                PanelRow mode = PanelRow.Item(m[1], sub, on, null);
                mode.Glyph = m[2];
                press(mode, on ? null : id, null);
                if (id != (active ?? "dnd")) continue;
                DateTime hour = now.AddHours(1);
                DateTime later = now.Hour < 18 ? now.Date.AddHours(18) : now.Date.AddDays(now.Hour < 7 ? 0 : 1).AddHours(7);
                string laterName = now.Hour < 18 ? "Until this evening" : "Until tomorrow morning";
                PanelRow one = PanelRow.Item("For 1 hour", null, until.HasValue && until.Value < later && (until.Value - now).TotalMinutes <= 60, null);
                one.Half = true;
                press(one, id, hour);
                PanelRow rest = PanelRow.Item(laterName, null, until.HasValue && Math.Abs((until.Value - later).TotalMinutes) < 1, null);
                rest.Half = true;
                press(rest, id, later);
            }
            rows.Add(PanelRow.Separator());
            rows.Add(PanelRow.Button("Focus Settings…", Open("ms-settings:notifications")));
            return rows;
        }
    }

    sealed partial class GlassPanel
    {
        // macOS Focus rows: a mode is a 30 pt circle (filled with the mode's colour when on) beside its name and state;
        // a duration is indented under the name, with the checkmark at the right.
        void DrawFocusRow(Graphics g, PanelRow r, Rectangle rc, Color fg, Color dim)
        {
            float cy = rc.Top + rc.Height / 2f;
            if (r.Half)
            {
                MediaText(g, r.Text, body, fg, new RectangleF(rc.Left + Sx(50), rc.Top, rc.Width - Sx(80), rc.Height), StringAlignment.Near);
                if (r.Checked) DrawCheck(g, rc.Right - Sx(16), cy, fg);
                return;
            }
            var circle = new RectangleF(rc.Left + Sx(8), cy - Sx(15), Sx(30), Sx(30));
            using (var b = new SolidBrush(r.Checked ? CcFocus.Colour(r.Glyph) : Color.FromArgb(34, fg))) g.FillEllipse(b, circle);
            CcGlyphs.Draw(g, r.Glyph, circle.Left + circle.Width / 2f, cy, 0.72f * PanelRow.Scale, r.Checked ? Color.White : fg);
            float x = rc.Left + Sx(50), w = rc.Width - Sx(58);
            if (r.Sub == null) MediaText(g, r.Text, semibold, fg, new RectangleF(x, rc.Top, w, rc.Height), StringAlignment.Near);
            else
            {
                MediaText(g, r.Text, semibold, fg, new RectangleF(x, cy - Sx(18), w, Sx(19)), StringAlignment.Near);
                MediaText(g, r.Sub, small, dim, new RectangleF(x, cy + Sx(1), w, Sx(17)), StringAlignment.Near);
            }
        }
    }

    static partial class CcGlyphs
    {
        static bool PaintFocus(Graphics g, string name, SolidBrush b, Pen p)
        {
            switch (name)
            {
                case "person": // person.fill
                    g.FillEllipse(b, -4.6f, -10f, 9.2f, 9.6f);
                    using (var body = new GraphicsPath())
                    {
                        body.AddArc(-8.6f, 1.2f, 17.2f, 13f, 180, 180);
                        body.AddArc(4.6f, 5.7f, 4f, 4f, 0, 90);
                        body.AddArc(-8.6f, 5.7f, 4f, 4f, 90, 90);
                        body.CloseFigure();
                        g.FillPath(b, body);
                    }
                    return true;
                case "bed": // bed.double.fill
                    using (GraphicsPath left = Round(-7.6f, -6.6f, 6.8f, 5f, 1.8f)) g.FillPath(b, left);
                    using (GraphicsPath right = Round(0.8f, -6.6f, 6.8f, 5f, 1.8f)) g.FillPath(b, right);
                    using (GraphicsPath cover = Round(-10.5f, -0.4f, 21f, 6.4f, 2.2f)) g.FillPath(b, cover);
                    p.Width = 2f;
                    g.DrawLine(p, -9.2f, 5.4f, -9.2f, 8.6f);
                    g.DrawLine(p, 9.2f, 5.4f, 9.2f, 8.6f);
                    return true;
                case "briefcase": // briefcase.fill
                    p.Width = 1.8f;
                    using (GraphicsPath handle = Round(-4f, -9f, 8f, 6f, 2f)) g.DrawPath(p, handle);
                    using (GraphicsPath top = Round(-10.5f, -5.6f, 21f, 6.2f, 2.4f)) g.FillPath(b, top);
                    using (GraphicsPath low = Round(-10.5f, 1.8f, 21f, 7.4f, 2.4f)) g.FillPath(b, low);
                    return true;
                default:
                    return false;
            }
        }
    }

    // The Focus modes, and the end of a timed one; both are saved, so they survive a dock restart.
    static class CcFocus
    {
        const string Key = "focus-until", ModeKey = "focus-mode";
        static System.Threading.Timer timer;

        public static readonly string[][] Modes =
        {
            new[] { "dnd", "Do Not Disturb", "moon" }, new[] { "sleep", "Sleep", "bed" },
            new[] { "personal", "Personal", "person" }, new[] { "work", "Work", "briefcase" }
        };

        public static Color Colour(string glyph)
        {
            return glyph == "bed" ? Color.FromArgb(0, 199, 190) : glyph == "person" ? Color.FromArgb(175, 82, 222)
                : glyph == "briefcase" ? Color.FromArgb(50, 173, 230) : Color.FromArgb(94, 92, 230);
        }

        public static string Mode
        {
            get { string m = SetCfg.Get(ModeKey); return Modes.Any(x => x[0] == m) ? m : "dnd"; }
        }

        public static string ModeName { get { string m = Mode; return Modes.First(x => x[0] == m)[1]; } }

        public static DateTime? Until
        {
            get { long t; return long.TryParse(SetCfg.Get(Key), out t) ? new DateTime(t, DateTimeKind.Utc).ToLocalTime() : (DateTime?)null; }
        }

        public static void Set(string mode, DateTime? local)
        {
            SetCfg.Set(ModeKey, mode, true);
            SetCfg.Set(Key, local.HasValue ? local.Value.ToUniversalTime().Ticks.ToString() : null, true);
            Resume();
        }

        public static void Resume()
        {
            if (timer == null && Until == null) return;
            if (timer == null) { var t = new System.Threading.Timer(_ => Tick()); if (System.Threading.Interlocked.CompareExchange(ref timer, t, null) != null) t.Dispose(); } // callers on several threads: keep one timer
            timer.Change(Until == null ? System.Threading.Timeout.Infinite : 0, Until == null ? System.Threading.Timeout.Infinite : 15000);
        }

        static void Tick()
        {
            try
            {
                DateTime? end = Until;
                if (end == null || DateTime.Now < end.Value) return;
                DoNotDisturb.Set(false);
                Set(null, null);
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }
}
