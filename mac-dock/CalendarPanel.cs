// The menu bar's date and time drop-down: a macOS-style month grid (today highlighted) with the picked day's agenda,
// from the same sources as the Island calendar. Settings (dock.txt): bar-clock-windows = open the Windows flyout instead.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Threading;

namespace MacDock
{
    sealed partial class GlassPanel
    {
        DateTime calMonth, calDay;
        List<CalEvent> calEvents = new List<CalEvent>();
        int calLoad;
        bool calLoading = true;

        static readonly Color CalRed = Color.FromArgb(255, 69, 58);

        DateTime CalGridStart
        {
            get
            {
                int first = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
                return calMonth.AddDays(-(((int)calMonth.DayOfWeek - first + 7) % 7));
            }
        }

        int CalWeeks { get { return (int)Math.Ceiling(((calMonth - CalGridStart).Days + DateTime.DaysInMonth(calMonth.Year, calMonth.Month)) / 7.0); } }

        // Month, then the picked day's events. Opens on today.
        public List<PanelRow> CalendarRows()
        {
            if (calMonth == default(DateTime)) { calDay = DateTime.Today; calMonth = new DateTime(calDay.Year, calDay.Month, 1); }
            var rows = new List<PanelRow> { new PanelRow { Kind = RowKind.Month, Tall = 66 + CalWeeks * 34 }, PanelRow.Separator() };
            DateTime next = calDay.AddDays(1);
            rows.Add(PanelRow.Header((calDay == DateTime.Today ? "Today  ·  " : "") + calDay.ToString("dddd, d MMMM")));
            int shown = 0;
            string holiday = Holidays.NameOn(calDay);
            if (holiday != null) { rows.Add(new PanelRow { Kind = RowKind.Event, Tall = 40, Text = holiday, Sub = "Holiday  ·  All day", Tint = CalRed }); shown++; }
            foreach (CalEvent e in calEvents)
            {
                if (shown >= 6 || !(e.Start < next && (e.End > calDay || e.Start >= calDay))) continue;
                string when = e.AllDay ? "All day" : e.Start.Date < calDay ? "Until " + e.End.ToString("t") : e.Start.ToString("t") + " – " + e.End.ToString("t");
                var row = new PanelRow { Kind = RowKind.Event, Tall = 40, Text = e.Title, Sub = when, Tint = CalendarView.EventColour(e) };
                string join = e.JoinUrl;
                if (join != null)
                {
                    row.Sub += "  ·  Click to join";
                    row.Click = () =>
                    {
                        Uri link;
                        if (!Pwa.IsSafeLink(join, out link)) return;
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); }
                        catch (Exception ex) { Program.Log(ex); }
                    };
                }
                rows.Add(row); shown++;
            }
            if (shown == 0) rows.Add(PanelRow.Info(calLoading ? "Loading…" : "No events", ""));
            return rows;
        }

        // Reads the month's events off the UI thread (classic Outlook can be slow).
        public void CalendarLoad()
        {
            int id = ++calLoad;
            DateTime from = CalGridStart, to = from.AddDays(42);
            calLoading = true;
            new Thread(() =>
            {
                List<CalEvent> found;
                try { CalendarFeed.Ensure(); found = CalendarFeed.Range(from, to); }
                catch (Exception ex) { Program.Log(ex); found = new List<CalEvent>(); }
                try { if (!IsDisposed) BeginInvoke(new Action(() => { if (id != calLoad) return; calEvents = found; calLoading = false; SetRows(DateRows()); })); }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // closed meanwhile
            }) { IsBackground = true }.Start();
        }

        void CalendarShow(DateTime day)
        {
            bool turned = day.Year != calMonth.Year || day.Month != calMonth.Month;
            calDay = day; calMonth = new DateTime(day.Year, day.Month, 1);
            if (turned) { calEvents = new List<CalEvent>(); CalendarLoad(); }
            SetRows(DateRows());
        }

        void CalendarStep(int months)
        {
            DateTime m = calMonth.AddMonths(months);
            CalendarShow(m.Year == DateTime.Today.Year && m.Month == DateTime.Today.Month ? DateTime.Today : m);
        }

        void DrawCalendarText(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment align)
        {
            s = Typography.Safe(s);
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(s, Typography.FontFor(f, s), b, r, sf);
        }

        void DrawMonth(Graphics g, PanelRow r, Color text, Color muted)
        {
            r.Hits.Clear();
            Rectangle rc = r.Rect;
            int bar = Sx(34), dow = Sx(20), rh = Sx(34), d = Sx(26);
            DrawCalendarText(g, calMonth.ToString("MMMM yyyy"), semibold, text, new RectangleF(rc.Left + 6, rc.Top, rc.Width - Sx(90), bar), StringAlignment.Near);

            // chevron.left, today (circle.fill), chevron.right
            for (int i = 0; i < 3; i++)
            {
                var b = new Rectangle(rc.Right - Sx(28) * (3 - i), rc.Top + (bar - Sx(26)) / 2, Sx(26), Sx(26));
                float cx = b.Left + b.Width / 2f, cy = b.Top + b.Height / 2f, u = b.Height / 8f;
                if (i == 1) using (var dot = new SolidBrush(muted)) g.FillEllipse(dot, cx - u, cy - u, u * 2, u * 2);
                else
                {
                    int dir = i == 0 ? -1 : 1;
                    using (var pen = new Pen(muted, 1.8f * PanelRow.Scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawLines(pen, new[] { new PointF(cx - dir * u * 0.65f, cy - u * 1.3f), new PointF(cx + dir * u * 0.65f, cy), new PointF(cx - dir * u * 0.65f, cy + u * 1.3f) });
                }
                int which = i;
                r.Hits.Add(new KeyValuePair<Rectangle, Action>(b, () => { if (which == 1) CalendarShow(DateTime.Today); else CalendarStep(which - 1); }));
            }

            DateTime start = CalGridStart;
            float cw = rc.Width / 7f;
            var names = CultureInfo.CurrentCulture.DateTimeFormat;
            for (int i = 0; i < 7; i++)
                DrawCalendarText(g, names.GetShortestDayName(start.AddDays(i).DayOfWeek).Substring(0, 1), header, muted, new RectangleF(rc.Left + i * cw, rc.Top + bar + Sx(4), cw, dow), StringAlignment.Center);
            int top = rc.Top + bar + dow + Sx(8);
            for (int i = 0; i < CalWeeks * 7; i++)
            {
                DateTime day = start.AddDays(i);
                var cell = new RectangleF(rc.Left + i % 7 * cw, top + i / 7 * rh, cw, rh);
                float cx = cell.Left + cw / 2;
                var circle = new RectangleF(cx - d / 2f, cell.Top, d, d);
                bool inMonth = day.Month == calMonth.Month, today = day == DateTime.Today;
                bool weekend = day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday;
                if (today) using (var red = new SolidBrush(CalRed)) g.FillEllipse(red, circle);
                else if (day == calDay) using (var sel = new SolidBrush(Color.FromArgb(55, muted))) g.FillEllipse(sel, circle);
                Color c = today ? Color.White : !inMonth ? Color.FromArgb(muted.A / 2, muted) : weekend ? muted : text;
                DrawCalendarText(g, day.Day.ToString(), body, c, circle, StringAlignment.Center);
                // dot: the day has an event or a holiday
                DateTime end = day.AddDays(1);
                if (inMonth && (Holidays.NameOn(day) != null || calEvents.Exists(e => e.Start < end && (e.End > day || e.Start >= day))))
                    using (var dot = new SolidBrush(Holidays.NameOn(day) != null ? CalRed : muted)) g.FillEllipse(dot, cx - Sx(2), cell.Top + d + Sx(1), Sx(4), Sx(4));
                DateTime picked = day;
                r.Hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(cell), () => CalendarShow(picked)));
            }
        }

        void DrawEvent(Graphics g, PanelRow r, Color text, Color muted)
        {
            Rectangle rc = r.Rect;
            using (var bar = new SolidBrush(r.Tint))
            using (var path = Layered.RoundedRect(new RectangleF(rc.Left + 8, rc.Top + Sx(6), Sx(4), rc.Height - Sx(12)), Sx(2)))
                g.FillPath(bar, path);
            DrawCalendarText(g, r.Text, body, text, new RectangleF(rc.Left + 22, rc.Top + Sx(2), rc.Width - 30, Sx(19)), StringAlignment.Near);
            DrawCalendarText(g, r.Sub, small, muted, new RectangleF(rc.Left + 22, rc.Top + Sx(21), rc.Width - 30, Sx(17)), StringAlignment.Near);
        }
    }
}
