// The expanded calendar: a month grid with an agenda, like the iOS Calendar widget and app. Events come from the
// Island calendar's sources (already loaded); holidays from Holidays.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class CalendarView : SheetView
    {
        static readonly Color Red = Color.FromArgb(255, 69, 58), Blue = Color.FromArgb(10, 132, 255), Green = Color.FromArgb(48, 209, 88), Orange = Color.FromArgb(255, 159, 10);

        DateTime month, selected;
        bool dayOnly;                       // the agenda shows only the selected day
        List<CalEvent> events = new List<CalEvent>();
        int loadId;
        bool loading;

        public CalendarView()
        {
            selected = DateTime.Today;
            month = new DateTime(selected.Year, selected.Month, 1);
        }

        public override string Title { get { return "Calendar"; } }
        public override string Symbol { get { return "calendar"; } }
        public override Color Tint { get { return Red; } }
        public override void Opened() { LoadEvents(); }
        public override bool HasPlus { get { return true; } }
        public override void Act() { S.Show(new EventEditView(this, selected)); }
        DateTime pickedAt, pickedDay;       // for the double-click that adds an event
        public override void Closed() { loadId++; }

        static Color A(Color c, int alpha) { return IslandSheet.A(c, alpha); }
        // ---------- data ----------

        DateTime GridStart
        {
            get
            {
                int first = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
                return month.AddDays(-(((int)month.DayOfWeek - first + 7) % 7));
            }
        }

        void LoadEvents()
        {
            int id = ++loadId;
            DateTime from = GridStart, to = from.AddDays(42);
            loading = true;
            var t = new Thread(() =>
            {
                List<CalEvent> found = CalendarFeed.Range(from, to);
                try { S.BeginInvoke((Action)(() => { if (id != loadId) return; events = found; loading = false; S.Changed(); })); }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // closed meanwhile
            }) { IsBackground = true };
            t.Start();
        }

        public void LoadEventsNow() { events = CalendarFeed.Range(GridStart, GridStart.AddDays(42)); loading = false; }

        List<CalEvent> EventsOn(DateTime day)
        {
            DateTime next = day.AddDays(1);
            return events.FindAll(e => e.Start < next && (e.End > day || e.Start >= day));
        }

        internal static Color EventColour(CalEvent e)
        {
            if (e.Source == 3) return LocalEvents.Colours[Math.Abs(e.Colour) % LocalEvents.Colours.Length];
            return e.Source == 2 ? Orange : e.Source == 1 ? Green : Blue;
        }

        // ---------- input ----------

        public void GoMonth(int delta)
        {
            month = month.AddMonths(delta);
            selected = month.Year == DateTime.Today.Year && month.Month == DateTime.Today.Month ? DateTime.Today : month;
            dayOnly = false; S.ScrollTop();
            events = new List<CalEvent>();
            LoadEvents();
            S.Changed();
        }

        void Pick(DateTime day)
        {
            if (day == pickedDay && (DateTime.Now - pickedAt).TotalMilliseconds <= SystemInformation.DoubleClickTime)
            {
                pickedDay = DateTime.MinValue; selected = day;
                S.Show(new EventEditView(this, day));
                return;
            }
            pickedDay = day; pickedAt = DateTime.Now;
            dayOnly = !(dayOnly && selected == day);
            selected = day; S.ScrollTop();
            S.Changed();
        }

        public override bool Key(Keys key)
        {
            switch (key)
            {
                case Keys.PageUp: GoMonth(-1); return true;
                case Keys.PageDown: GoMonth(1); return true;
                case Keys.Left: MoveSelection(-1); return true;
                case Keys.Right: MoveSelection(1); return true;
                case Keys.Up: MoveSelection(-7); return true;
                case Keys.Down: MoveSelection(7); return true;
            }
            return false;
        }

        void MoveSelection(int days)
        {
            DateTime day = selected.AddDays(days);
            if (day.Month != month.Month || day.Year != month.Year) GoMonth((day.Year - month.Year) * 12 + day.Month - month.Month);
            selected = day; dayOnly = true; S.ScrollTop();
            S.Changed();
        }

        // ---------- drawing ----------
        // SF chevron.left / chevron.right in a round button.
        void Chevron(Graphics g, RectangleF r, int dir, int a, Action click)
        {
            S.Round(g, r, r.Height / 2, A(Color.FromArgb(36, 255, 255, 255), a));
            float cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2, u = r.Height / 8f;
            using (var p = new Pen(A(Red, a), 2f * S.Ds) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(cx - dir * u * 0.7f, cy - u * 1.4f), new PointF(cx + dir * u * 0.7f, cy), new PointF(cx - dir * u * 0.7f, cy + u * 1.4f) });
            S.AddHit(Rectangle.Round(r), click);
        }

        public override void Draw(Graphics g, RectangleF p, int a)
        {
            Color white = A(Color.White, a), gray = A(Color.FromArgb(150, 255, 255, 255), a), faint = A(Color.FromArgb(70, 255, 255, 255), a), red = A(Red, a);
            var fmt = CultureInfo.CurrentCulture.DateTimeFormat;
            float left = p.Left + 18, width = p.Width - 36, y = p.Top + 2 * S.Ds;

            // header: month, year, then previous / Today / next
            S.Say(g, month.ToString("MMMM yyyy"), S.TitleFont, white, new RectangleF(left, y, width - 146 * S.Ds, 28 * S.Ds));
            float bd = 28 * S.Ds, right = p.Right - 18;
            Chevron(g, new RectangleF(right - bd, y, bd, bd), 1, a, () => GoMonth(1));
            var today = new RectangleF(right - bd - 8 * S.Ds - 60 * S.Ds, y, 60 * S.Ds, bd);
            S.Round(g, today, bd / 2, A(Color.FromArgb(36, 255, 255, 255), a));
            S.Say(g, "Today", S.Caption, red, today, StringAlignment.Center);
            S.AddHit(Rectangle.Round(today), () =>
            {
                GoMonth((DateTime.Today.Year - month.Year) * 12 + DateTime.Today.Month - month.Month);
                selected = DateTime.Today; S.Changed();
            });
            Chevron(g, new RectangleF(today.Left - 8 * S.Ds - bd, y, bd, bd), -1, a, () => GoMonth(-1));
            y += 36 * S.Ds;

            // grid
            float cw = width / 7f, rh = 34 * S.Ds;
            DateTime start = GridStart;
            int weeks = (int)Math.Ceiling(((month - start).Days + DateTime.DaysInMonth(month.Year, month.Month)) / 7.0);
            for (int i = 0; i < 7; i++)
                S.Say(g, fmt.GetShortestDayName(start.AddDays(i).DayOfWeek).Substring(0, 1), S.Small, gray, new RectangleF(left + i * cw, y, cw, 16 * S.Ds), StringAlignment.Center);
            y += 18 * S.Ds;
            for (int i = 0; i < weeks * 7; i++)
            {
                DateTime day = start.AddDays(i);
                if (day.Month != month.Month) continue;
                var cell = new RectangleF(left + i % 7 * cw, y + i / 7 * rh, cw, rh);
                float cx = cell.Left + cw / 2, d = 24 * S.Ds, cy = cell.Top + d / 2 + 1;
                bool isToday = day == DateTime.Today, weekend = day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday;
                string holiday = Holidays.NameOn(day);
                if (isToday) S.Dot(g, red, cx, cy, d);
                else if (day == selected) S.Dot(g, A(Color.FromArgb(60, 255, 255, 255), a), cx, cy, d);
                S.Say(g, day.Day.ToString(), S.Number, isToday ? white : holiday != null ? red : weekend ? gray : white, new RectangleF(cell.Left, cell.Top + 1, cw, d), StringAlignment.Center);
                // dots: one per calendar with something that day, and one for a holiday
                var colors = new List<Color>();
                if (holiday != null) colors.Add(red);
                foreach (CalEvent e in EventsOn(day))
                {
                    Color c = A(EventColour(e), a);
                    if (!colors.Contains(c)) colors.Add(c);
                }
                float dd = 4 * S.Ds, dx = cx - (colors.Count - 1) * (dd + 2) / 2f;
                foreach (Color c in colors) { S.Dot(g, c, dx, cell.Top + d + 5 * S.Ds, dd); dx += dd + 2; }
                DateTime picked = day;
                S.AddHit(Rectangle.Round(cell), () => Pick(picked));
            }
            y += weeks * rh + 4 * S.Ds;
            using (var pen = new Pen(A(Color.FromArgb(40, 255, 255, 255), a), 1f)) g.DrawLine(pen, left, y, left + width, y);
            y += 4 * S.Ds;

            Agenda(g, new RectangleF(p.Left + 12, y, p.Width - 24, p.Bottom - 10 * S.Ds - y), a, white, gray, faint, red);
        }

        // One day when a day was tapped; otherwise everything from the selected day to the end of the month.
        void Agenda(Graphics g, RectangleF area, int a, Color white, Color gray, Color faint, Color red)
        {
            var state = g.Save();
            g.SetClip(area, CombineMode.Intersect);
            float y = area.Top - S.Scroll, top = y;
            DateTime last = dayOnly ? selected : month.AddMonths(1).AddDays(-1);
            int shown = 0;
            for (DateTime day = selected; day <= last; day = day.AddDays(1))
            {
                string holiday = Holidays.NameOn(day);
                List<CalEvent> list = EventsOn(day);
                if (holiday == null && list.Count == 0 && !dayOnly) continue;
                string head = (day == DateTime.Today ? "TODAY  ·  " : day == DateTime.Today.AddDays(1) ? "TOMORROW  ·  " : "") + day.ToString("dddd, d MMMM").ToUpper();
                S.Say(g, head, S.Small, day == DateTime.Today ? red : gray, new RectangleF(area.Left + 6, y, area.Width - 12, 20 * S.Ds));
                y += 22 * S.Ds;
                if (holiday != null) { AgendaRow(g, area, y, red, holiday, "Holiday  ·  All day", white, gray, a, null, null); y += 40 * S.Ds; shown++; }
                foreach (CalEvent e in list)
                {
                    string when = e.AllDay ? "All day" : (e.Start.Date < day ? "Until " + e.End.ToString("t") : e.Start.ToString("t") + " – " + e.End.ToString("t"));
                    string id = e.LocalId;
                    if (e.JoinUrl != null && id == null) when += "  ·  Tap to join";
                    Action edit = id == null ? (Action)null : () => { LocalEvent own = LocalEvents.Find(id); if (own != null) S.Show(new EventEditView(this, own)); };
                    AgendaRow(g, area, y, A(EventColour(e), a), e.Title, when, white, gray, a, id == null ? e.JoinUrl : null, edit);
                    y += 40 * S.Ds; shown++;
                }
                if (holiday == null && list.Count == 0) { S.Say(g, loading ? "Loading…" : "No events", S.Caption, faint, new RectangleF(area.Left + 6, y, area.Width - 12, 24 * S.Ds)); y += 28 * S.Ds; }
                y += 4 * S.Ds;
            }
            if (shown == 0 && !dayOnly)
                S.Say(g, loading ? "Loading…" : CalendarFeed.HasSource ? "No more events this month" : "No events. Tap + to add one.", S.Caption, gray, new RectangleF(area.Left + 6, y + 8 * S.Ds, area.Width - 12, 24 * S.Ds));
            S.ScrollLimit(y - top - area.Height);
            g.Restore(state);
        }

        void AgendaRow(Graphics g, RectangleF area, float y, Color bar, string name, string when, Color white, Color gray, int a, string join, Action edit)
        {
            var r = new RectangleF(area.Left, y, area.Width, 36 * S.Ds);
            if (r.Bottom < area.Top || r.Top > area.Bottom) return;
            S.Round(g, r, 10 * S.Ds, A(Color.FromArgb(28, 255, 255, 255), a));
            S.Round(g, new RectangleF(r.Left + 8, r.Top + 6 * S.Ds, 4 * S.Ds, r.Height - 12 * S.Ds), 2 * S.Ds, bar);
            S.Say(g, name, S.Row, white, new RectangleF(r.Left + 22, r.Top + 2 * S.Ds, r.Width - 30, 17 * S.Ds));
            S.Say(g, when, S.Caption, gray, new RectangleF(r.Left + 22, r.Top + 18 * S.Ds, r.Width - 30, 16 * S.Ds));
            if (join == null && edit == null) return;
            var hit = Rectangle.Round(RectangleF.Intersect(r, area));
            if (edit != null) { S.AddHit(hit, edit); return; }
            S.AddHit(hit, () =>
            {
                Uri link;
                if (!Pwa.IsSafeLink(join, out link)) return;
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); S.Dismiss(false); }
                catch (Exception ex) { Program.Log(ex); }
            });
        }
    }
}
