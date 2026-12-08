// Events added in the expanded calendar: saved on this PC (calendar-events.json), repeated and alerted offline,
// and merged with the Island calendar's other sources. The editor follows iOS Calendar's New Event sheet.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    public sealed class LocalEvent
    {
        public string Id, Title = "", Location = "", Notes = "";
        public string Start, End;           // "yyyy-MM-ddTHH:mm" local; an all-day End is the day after the last day
        public bool AllDay;
        public int Repeat;                  // 0 never, 1 daily, 2 weekly, 3 monthly, 4 yearly
        public int Alert = -1;              // minutes before the start, -1 none
        public int Colour;
        public string Alerted;              // start of the last occurrence already announced
    }

    static class LocalEvents
    {
        const string Format = "yyyy-MM-dd'T'HH:mm";
        public static readonly Color[] Colours =
        {
            Color.FromArgb(10, 132, 255), Color.FromArgb(48, 209, 88), Color.FromArgb(255, 159, 10),
            Color.FromArgb(255, 69, 58), Color.FromArgb(191, 90, 242), Color.FromArgb(255, 214, 10),
        };
        public static readonly string[] RepeatNames = { "Never", "Every day", "Every week", "Every month", "Every year" };
        public static readonly int[] Alerts = { -1, 0, 5, 15, 30, 60, 1440 };
        public static readonly string[] AlertNames = { "None", "At time of event", "5 minutes before", "15 minutes before", "30 minutes before", "1 hour before", "1 day before" };

        static readonly object gate = new object();
        static List<LocalEvent> items = new List<LocalEvent>();
        static DateTime stamp = DateTime.MinValue;
        static bool loaded;
        static string FilePath { get { return Path.Combine(AppPaths.DataDir, "calendar-events.json"); } }

        public static string Text(DateTime t) { return t.ToString(Format, CultureInfo.InvariantCulture); }
        public static bool Parse(string s, out DateTime t) { return DateTime.TryParseExact(s, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out t); }

        static List<LocalEvent> Load()
        {
            try
            {
                DateTime t = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
                if (loaded && t == stamp) return items;
                items = t == DateTime.MinValue ? new List<LocalEvent>() : new JavaScriptSerializer().Deserialize<List<LocalEvent>>(File.ReadAllText(FilePath, Encoding.UTF8)) ?? new List<LocalEvent>();
                stamp = t; loaded = true;
            }
            catch (Exception e)
            {
                // A damaged file is kept aside rather than overwritten by the next save.
                Program.Log("Calendar events: " + e.Message);
                try { File.Copy(FilePath, FilePath + ".damaged", true); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                items = new List<LocalEvent>(); loaded = true; stamp = File.GetLastWriteTimeUtc(FilePath);
            }
            return items;
        }

        static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(FilePath + ".tmp", new JavaScriptSerializer().Serialize(items), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Replace(FilePath + ".tmp", FilePath, null);
                else File.Move(FilePath + ".tmp", FilePath);
                stamp = File.GetLastWriteTimeUtc(FilePath);
            }
            catch (Exception e) { Program.Log("Calendar events: " + e.Message); }
        }

        public static bool Any { get { lock (gate) return Load().Count > 0; } }

        public static LocalEvent Find(string id) { lock (gate) return Load().Find(e => e.Id == id); }

        public static void Put(LocalEvent e)
        {
            lock (gate)
            {
                Load();
                int at = items.FindIndex(x => x.Id == e.Id);
                if (at < 0) items.Add(e); else items[at] = e;
                Save();
            }
            CalendarFeed.Reload();
        }

        public static void Remove(string id)
        {
            lock (gate) { Load().RemoveAll(e => e.Id == id); Save(); }
            CalendarFeed.Reload();
        }

        // Occurrences of one event that overlap [from, to).
        static IEnumerable<KeyValuePair<DateTime, DateTime>> Occurrences(LocalEvent e, DateTime from, DateTime to)
        {
            DateTime start, end;
            if (!Parse(e.Start, out start) || !Parse(e.End, out end)) yield break;
            TimeSpan length = end > start ? end - start : TimeSpan.Zero;
            int period = e.Repeat == 1 ? 1 : e.Repeat == 2 ? 7 : e.Repeat == 3 ? 31 : 366;
            int first = e.Repeat == 0 ? 0 : (int)Math.Max(0, (from - length - start).TotalDays / period - 1);
            for (int k = first; k < first + 2000; k++)
            {
                DateTime s = e.Repeat == 1 ? start.AddDays(k) : e.Repeat == 2 ? start.AddDays(7 * k) : e.Repeat == 3 ? start.AddMonths(k) : e.Repeat == 4 ? start.AddYears(k) : start;
                if (s >= to) yield break;
                // like iOS, a monthly or yearly event skips months that don't have its day
                bool real = e.Repeat < 3 || s.Day == start.Day;
                if (real && (s + length > from || s >= from)) yield return new KeyValuePair<DateTime, DateTime>(s, s + length);
                if (e.Repeat == 0) yield break;
            }
        }

        public static List<CalEvent> Range(DateTime from, DateTime to, bool allDay)
        {
            var l = new List<CalEvent>();
            lock (gate)
                foreach (LocalEvent e in Load())
                {
                    if (e.AllDay && !allDay) continue;
                    foreach (var o in Occurrences(e, from, to))
                        l.Add(new CalEvent { Title = e.Title, Start = o.Key, End = o.Value, AllDay = e.AllDay, Source = 3, LocalId = e.Id, Colour = e.Colour, JoinUrl = Ics.JoinLink(e.Location + " " + e.Notes) });
                }
            return l;
        }

        // The alerts that have come due (each once). An all-day event counts as starting at 9:00.
        public static List<LocalEvent> Due(DateTime now)
        {
            var due = new List<LocalEvent>();
            lock (gate)
            {
                bool changed = false;
                foreach (LocalEvent e in Load())
                {
                    if (e.Alert < 0) continue;
                    foreach (var o in Occurrences(e, now.AddDays(-2), now.AddDays(3)))
                    {
                        DateTime at = (e.AllDay ? o.Key.Date.AddHours(9) : o.Key).AddMinutes(-e.Alert);
                        string key = Text(o.Key);
                        if (at > now || now - at > TimeSpan.FromHours(1) || string.CompareOrdinal(key, e.Alerted ?? "") <= 0) continue;
                        e.Alerted = key; changed = true; due.Add(e);
                    }
                }
                if (changed) Save();
            }
            return due;
        }
    }

    sealed partial class IslandForm
    {
        DateTime lastEventCheck;
        readonly Queue<LocalEvent> eventAlerts = new Queue<LocalEvent>();

        // Called from the cards' timer; the toast waits while the island is busy.
        void CheckEventAlerts()
        {
            if ((DateTime.Now - lastEventCheck).TotalSeconds >= 15)
            {
                lastEventCheck = DateTime.Now;
                foreach (LocalEvent e in LocalEvents.Due(DateTime.Now)) eventAlerts.Enqueue(e);
            }
            if (eventAlerts.Count == 0 || !Enabled || !Visible || mode == Mode.Panel || mode == Mode.Notif || mode == Mode.Toast || IslandEntry.IsOpen || IslandSheet.IsOpen) return;
            LocalEvent ev = eventAlerts.Dequeue();
            DateTime start;
            if (!LocalEvents.Parse(ev.Alerted, out start)) return;
            AlertSounds.Reminder();
            string title = ev.Title.Length > 22 ? ev.Title.Substring(0, 21) + "…" : ev.Title;
            ShowToast(title, ev.AllDay ? start.ToString("ddd d MMM") : start.ToString(start.Date == DateTime.Today ? "t" : "ddd h:mm tt"), LocalEvents.Colours[Math.Abs(ev.Colour) % LocalEvents.Colours.Length], 5, -1, 12, null, null);
        }
    }

    // New Event / Edit Event.
    sealed class EventEditView : SheetView
    {
        readonly SheetView calendar;
        readonly LocalEvent source;
        readonly bool isNew;
        string title, location, notes;
        DateTime start, end;                // an all-day end is the last day itself
        bool allDay;
        int repeat, alert, colour;
        int focus;                          // 0 title, 1 location, 2 notes
        int picker;                         // 0 none, 1 starts, 2 ends
        DateTime pickerMonth;
        bool confirmDelete;
        Spring toggle;
        double toggledAt = -1;

        public EventEditView(SheetView calendar, DateTime day)
        {
            this.calendar = calendar; isNew = true;
            source = new LocalEvent { Id = Guid.NewGuid().ToString("N") };
            title = location = notes = "";
            DateTime now = DateTime.Now;
            start = day.Date.AddHours(day.Date == now.Date ? Math.Min(23, now.Hour + 1) : 9);
            end = start.AddHours(1);
            alert = 0;
            toggle = new Spring(0);
        }

        public EventEditView(SheetView calendar, LocalEvent e)
        {
            this.calendar = calendar; source = e;
            title = e.Title ?? ""; location = e.Location ?? ""; notes = e.Notes ?? "";
            if (!LocalEvents.Parse(e.Start, out start)) start = DateTime.Today.AddHours(9);
            if (!LocalEvents.Parse(e.End, out end)) end = start.AddHours(1);
            allDay = e.AllDay;
            if (allDay) end = end.AddDays(-1);
            repeat = e.Repeat; alert = e.Alert; colour = e.Colour;
            toggle = new Spring(allDay ? 1 : 0);
        }

        public override string Title { get { return isNew ? "New Event" : "Edit Event"; } }
        public override string Symbol { get { return null; } }
        public override Color Tint { get { return Color.FromArgb(255, 69, 58); } }
        public override string BackLabel { get { return "Cancel"; } }
        public override void Back() { S.Show(calendar); }
        public override string ActionLabel { get { return isNew ? "Add" : "Save"; } }
        public override bool ActionEnabled { get { return title.Trim().Length > 0; } }
        public override int RefreshMs { get { return IslandTime.Now - toggledAt < 0.5 ? 1 : 530; } }

        public override void Act()
        {
            if (!ActionEnabled) return;
            DateTime e = allDay ? (end.Date < start.Date ? start.Date : end.Date).AddDays(1) : end < start ? start : end;
            DateTime s = allDay ? start.Date : start;
            bool moved = source.Start != LocalEvents.Text(s) || source.Alert != alert;
            LocalEvents.Put(new LocalEvent
            {
                Id = source.Id, Title = title.Trim(), Location = location.Trim(), Notes = notes.Trim(),
                Start = LocalEvents.Text(s), End = LocalEvents.Text(e), AllDay = allDay, Repeat = repeat, Alert = alert, Colour = colour,
                Alerted = moved ? null : source.Alerted,
            });
            S.Show(calendar);
        }

        readonly LineInput[] inputs = { new LineInput(80), new LineInput(80), new LineInput(500) };
        string Value(int which) { return which == 0 ? title : which == 1 ? location : notes; }
        void Take()     // the focused field's text into the event
        {
            string v = inputs[focus].Text;
            if (focus == 0) title = v; else if (focus == 1) location = v; else notes = v;
            S.Changed();
        }

        public override void Typed(char c) { inputs[focus].Sync(Value(focus)); inputs[focus].Type(c); Take(); }
        public override bool Key(Keys key)
        {
            switch (key)
            {
                case Keys.Escape: Back(); return true;
                case Keys.Return: Act(); return true;
                case Keys.Tab: focus = (focus + 1) % 3; S.Changed(); return true;
                case Keys.Shift | Keys.Tab: focus = (focus + 2) % 3; S.Changed(); return true;
            }
            inputs[focus].Sync(Value(focus));
            if (inputs[focus].Key(key)) { Take(); return true; }            return false;
        }

        // Moving the start keeps the length.
        void SetStart(DateTime t) { TimeSpan length = end - start; start = t; end = t + (length < TimeSpan.Zero ? TimeSpan.Zero : length); S.Changed(); }
        void SetEnd(DateTime t) { end = t < start ? start : t; S.Changed(); }

        public override void Draw(Graphics g, RectangleF p, int a)
        {
            float s = S.Ds, left = p.Left + 18, w = p.Width - 36;
            var area = new RectangleF(p.Left, p.Top, p.Width, p.Height - 8 * s);
            var state = g.Save();
            g.SetClip(area, CombineMode.Intersect);
            float y = p.Top + 4 * s - S.Scroll, top = y;

            // title and location
            Group(g, left, y, w, 80 * s, a);
            Input(g, area, new RectangleF(left, y, w, 40 * s), 0, title, "Title", a); Line(g, left, y + 40 * s, w, a);
            Input(g, area, new RectangleF(left, y + 40 * s, w, 40 * s), 1, location, "Location or video link", a);
            y += 90 * s;

            // all-day, starts, ends
            float pickerH = picker == 0 ? 0 : (allDay ? 190 : 226) * s;
            Group(g, left, y, w, 120 * s + pickerH, a);
            S.Say(g, "All-day", S.Row, S.White(a), new RectangleF(left + 14, y, 120 * s, 40 * s));
            Switch(g, area, new RectangleF(left + w - 60 * s, y + 7 * s, 46 * s, 26 * s), a);
            y += 40 * s; Line(g, left, y, w, a);
            y = DateRow(g, area, left, y, w, "Starts", 1, start, a, white: true);
            Line(g, left, y, w, a);
            y = DateRow(g, area, left, y, w, "Ends", 2, end, a, end >= start);
            y += 10 * s;

            // repeat and alert
            Group(g, left, y, w, 80 * s, a);
            Choice(g, area, left, y, w, "Repeat", LocalEvents.RepeatNames[Math.Max(0, Math.Min(4, repeat))], () => repeat = (repeat + 1) % 5, a);
            Line(g, left, y + 40 * s, w, a);
            Choice(g, area, left, y + 40 * s, w, "Alert", LocalEvents.AlertNames[Math.Max(0, Array.IndexOf(LocalEvents.Alerts, alert))], () => alert = LocalEvents.Alerts[(Array.IndexOf(LocalEvents.Alerts, alert) + 1) % LocalEvents.Alerts.Length], a);
            y += 90 * s;

            // calendar colour
            Group(g, left, y, w, 40 * s, a);
            S.Say(g, "Calendar colour", S.Row, S.White(a), new RectangleF(left + 14, y, 140 * s, 40 * s));
            for (int i = 0; i < LocalEvents.Colours.Length; i++)
            {
                int pick = i;
                float cx = left + w - 20 * s - (LocalEvents.Colours.Length - 1 - i) * 28 * s, cy = y + 20 * s;
                S.Dot(g, IslandSheet.A(LocalEvents.Colours[i], a), cx, cy, 16 * s);
                if (i == colour) using (var pen = new Pen(S.White(a), 2f * s)) g.DrawEllipse(pen, cx - 11 * s, cy - 11 * s, 22 * s, 22 * s);
                Hit(area, new RectangleF(cx - 14 * s, y, 28 * s, 40 * s), () => { colour = pick; S.Changed(); });
            }
            y += 50 * s;

            // notes
            Group(g, left, y, w, 80 * s, a);
            Input(g, area, new RectangleF(left, y, w, 80 * s), 2, notes, "Notes", a);
            y += 90 * s;

            if (!isNew)
            {
                var del = new RectangleF(left, y, w, 40 * s);
                Group(g, left, y, w, 40 * s, a);
                S.Say(g, confirmDelete ? (repeat > 0 ? "Tap again to delete every repeat" : "Tap again to delete") : "Delete Event", S.Row, IslandSheet.A(Tint, a), del, StringAlignment.Center);
                Hit(area, del, () => { if (!confirmDelete) { confirmDelete = true; S.Changed(); return; } LocalEvents.Remove(source.Id); S.Show(calendar); });
                y += 50 * s;
            }
            S.ScrollLimit(y - top - area.Height);
            g.Restore(state);
        }

        void Hit(RectangleF area, RectangleF r, Action click)
        {
            RectangleF seen = RectangleF.Intersect(r, area);
            if (seen.Height > 2 && seen.Width > 2) S.AddHit(Rectangle.Round(seen), click);
        }

        void Group(Graphics g, float x, float y, float w, float h, int a) { S.Round(g, new RectangleF(x, y, w, h), 12 * S.Ds, S.Fill(a)); }
        void Line(Graphics g, float x, float y, float w, int a) { using (var pen = new Pen(IslandSheet.A(Color.FromArgb(34, 255, 255, 255), a), 1f)) g.DrawLine(pen, x + 14, y, x + w, y); }

        void Input(Graphics g, RectangleF area, RectangleF r, int which, string value, string hint, int a)
        {
            float s = S.Ds;
            var line = new RectangleF(r.Left + 14, r.Top, r.Width - 28, Math.Min(r.Height, 40 * s));
            inputs[which].Sync(value);
            inputs[which].Draw(g, line, S.Row, S.White(a), IslandSheet.A(Tint, a), S.Faint(a), hint, focus == which);
            Hit(area, r, () => { focus = which; inputs[which].Click(S.Pointer.X); S.Changed(); });
        }
        // The iOS switch: green track, white knob that slides.
        void Switch(Graphics g, RectangleF area, RectangleF r, int a)
        {
            double to = allDay ? 1 : 0;
            if (IslandTime.Now - toggledAt < 0.5) toggle.Step(to, 24, 0.85, 1.0 / 60); else toggle.Snap(to);
            float k = (float)Math.Max(0, Math.Min(1, toggle.Value));
            Color off = Color.FromArgb(78, 78, 84), on = Color.FromArgb(48, 209, 88);
            Color track = Color.FromArgb((int)(off.R + (on.R - off.R) * k), (int)(off.G + (on.G - off.G) * k), (int)(off.B + (on.B - off.B) * k));
            S.Round(g, r, r.Height / 2, IslandSheet.A(track, a));
            float d = r.Height - 4;
            S.Dot(g, S.White(a), r.Left + 2 + d / 2 + k * (r.Width - 4 - d), r.Top + r.Height / 2, d);
            Hit(area, RectangleF.Inflate(r, 10, 8), () => { allDay = !allDay; toggledAt = IslandTime.Now; S.Changed(); });
        }

        void Choice(Graphics g, RectangleF area, float x, float y, float w, string name, string value, Action next, int a)
        {
            var r = new RectangleF(x, y, w, 40 * S.Ds);
            S.Say(g, name, S.Row, S.White(a), new RectangleF(x + 14, y, w / 3, r.Height));
            S.Say(g, value + "  ⌄", S.Caption, S.Gray(a), new RectangleF(x, y, w - 14, r.Height), StringAlignment.Far);
            Hit(area, r, () => { next(); S.Changed(); });
        }

        // A date row; tapping it opens an inline month grid and time steppers under it.
        float DateRow(Graphics g, RectangleF area, float x, float y, float w, string name, int which, DateTime value, int a, bool white)
        {
            float s = S.Ds;
            var r = new RectangleF(x, y, w, 40 * s);
            S.Say(g, name, S.Row, S.White(a), new RectangleF(x + 14, y, 100 * s, r.Height));
            var chip = new RectangleF(x + w - 14 - 190 * s, y + 7 * s, 190 * s, 26 * s);
            S.Round(g, chip, 7 * s, S.Fill(a));
            S.Say(g, value.ToString(allDay ? "ddd, d MMM yyyy" : "d MMM yyyy,  h:mm tt"), S.Caption, picker == which || !white ? IslandSheet.A(Tint, a) : S.White(a), chip, StringAlignment.Center);
            Hit(area, r, () => { picker = picker == which ? 0 : which; pickerMonth = new DateTime(value.Year, value.Month, 1); S.Changed(); });
            y += r.Height;
            if (picker != which) return y;
            Action<DateTime> set = which == 1 ? (Action<DateTime>)SetStart : SetEnd;

            S.Say(g, pickerMonth.ToString("MMMM yyyy"), S.Row, S.White(a), new RectangleF(x + 14, y, 160 * s, 26 * s));
            for (int dir = -1; dir <= 1; dir += 2)
            {
                int d = dir;
                var b = new RectangleF(x + w - (dir < 0 ? 76 : 40) * s, y, 28 * s, 26 * s);
                S.Say(g, dir < 0 ? "‹" : "›", S.TitleFont, IslandSheet.A(Tint, a), b, StringAlignment.Center);
                Hit(area, b, () => { pickerMonth = pickerMonth.AddMonths(d); S.Changed(); });
            }
            y += 28 * s;
            int firstDay = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            int lead = ((int)pickerMonth.DayOfWeek - firstDay + 7) % 7, days = DateTime.DaysInMonth(pickerMonth.Year, pickerMonth.Month);
            float cw = (w - 20) / 7, rh = 26 * s;
            for (int i = 0; i < days; i++)
            {
                DateTime day = pickerMonth.AddDays(i);
                int at = lead + i;
                var cell = new RectangleF(x + 10 + at % 7 * cw, y + at / 7 * rh, cw, rh);
                if (day == value.Date) S.Dot(g, IslandSheet.A(Tint, a), cell.Left + cw / 2, cell.Top + rh / 2, 24 * s);
                S.Say(g, (i + 1).ToString(), S.Caption, day == DateTime.Today && day != value.Date ? IslandSheet.A(Tint, a) : S.White(a), cell, StringAlignment.Center);
                Hit(area, cell, () => set(day + value.TimeOfDay));
            }
            y += 6 * rh;
            if (!allDay)
            {
                float half = (w - 38) / 2;
                Stepper(g, area, new RectangleF(x + 14, y + 4 * s, half, 28 * s), "Hour  " + value.ToString("h tt"), () => set(value.Date.AddHours((value.Hour + 23) % 24).AddMinutes(value.Minute)), () => set(value.Date.AddHours((value.Hour + 1) % 24).AddMinutes(value.Minute)), a);
                Stepper(g, area, new RectangleF(x + 24 + half, y + 4 * s, half, 28 * s), "Minute  " + value.Minute.ToString("00"), () => set(value.Date.AddHours(value.Hour).AddMinutes((value.Minute / 5 * 5 + 55) % 60)), () => set(value.Date.AddHours(value.Hour).AddMinutes((value.Minute / 5 * 5 + 5) % 60)), a);
                y += 36 * s;
            }
            return y + 6 * s;
        }

        void Stepper(Graphics g, RectangleF area, RectangleF r, string label, Action less, Action more, int a)
        {
            S.Round(g, r, r.Height / 2, S.Fill(a));
            S.Say(g, label, S.Caption, S.White(a), r, StringAlignment.Center);
            var l = new RectangleF(r.Left, r.Top, 36 * S.Ds, r.Height);
            var m = new RectangleF(r.Right - 36 * S.Ds, r.Top, 36 * S.Ds, r.Height);
            S.Say(g, "−", S.Row, S.Gray(a), l, StringAlignment.Center);
            S.Say(g, "+", S.Row, S.Gray(a), m, StringAlignment.Center);
            Hit(area, l, less); Hit(area, m, more);
        }
    }
}
