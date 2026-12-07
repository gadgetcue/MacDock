// Reminders, styled like iOS Reminders: the island card, its expanded list and the due pop-up. A time phrase
// ("in 10 min", "at 5pm", "tomorrow 9am") gives a reminder its due time. Saved on this PC (reminders.json);
// the older island-notes.txt is read once and left in place. Setting (dock.txt): island-notes, hotkey-island-note.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    sealed class IslandNote
    {
        public DateTime Due = DateTime.MinValue; // MinValue: no due time
        public DateTime Completed = DateTime.MinValue;
        public bool Alerted;
        public string Text = "";
        public bool Flagged;            // the Reminders app's flag and list ("" is the default list)
        public string List = "";
        public string Notes = "";
        public int Priority;            // 0 none, 1 low, 2 medium, 3 high
        public bool Sub;                // indented under the reminder above it
        public int Repeat;              // 0 never, 1 daily, 2 weekly, 3 monthly, 4 yearly
        public bool Done { get { return Completed != DateTime.MinValue; } }
        // Just ticked: stays on screen, filled, for a moment (a second tap takes the tick back).
        public bool Lingering { get { return Done && (DateTime.Now - Completed).TotalSeconds < IslandNotes.Linger; } }
        public bool Overdue { get { return !Done && Due != DateTime.MinValue && Due <= DateTime.Now; } }
        public string When
        {
            get
            {
                if (Due == DateTime.MinValue) return "";
                string day = Due.Date == DateTime.Today ? "Today" : Due.Date == DateTime.Today.AddDays(1) ? "Tomorrow" :
                    Due.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : Due.ToString("d MMM");
                return day + ", " + Due.ToString("h:mm tt");
            }
        }
    }

    static class IslandNotes
    {
        public const double Linger = 1.4;
        const int KeepDone = 50;
        const string Stamp = "yyyy-MM-dd'T'HH:mm:ss";

        public sealed class Saved { public string Text, Due, Completed, List, Notes; public bool Alerted, Flagged, Sub; public int Priority, Repeat; }

        public static bool On { get { return SetCfg.GetBool("island-notes", true); } }
        static string FilePath { get { return Path.Combine(AppPaths.DataDir, "reminders.json"); } }
        static string OldPath { get { return Path.Combine(AppPaths.DataDir, "island-notes.txt"); } }
        static List<IslandNote> all, open;

        public static List<IslandNote> All { get { if (all == null) Load(); return all; } }
        // Not yet completed, newest first.
        public static List<IslandNote> Items { get { if (open == null) open = All.FindAll(n => !n.Done); return open; } }
        public static int Count { get { return Items.Count; } }
        public static int DoneCount { get { return All.Count - Count; } }

        static string Write(DateTime t) { return t == DateTime.MinValue ? "" : t.ToString(Stamp, CultureInfo.InvariantCulture); }
        static DateTime Read(string s)
        {
            DateTime t;
            return DateTime.TryParseExact(s ?? "", Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : DateTime.MinValue;
        }

        static void Load()
        {
            all = new List<IslandNote>(); open = null;
            try
            {
                if (File.Exists(FilePath))
                {
                    var saved = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<Saved>>(File.ReadAllText(FilePath, Encoding.UTF8));
                    if (saved != null)
                        foreach (Saved s in saved)
                            if (s != null && !string.IsNullOrEmpty(s.Text))
                                all.Add(new IslandNote { Text = s.Text, Due = Read(s.Due), Completed = Read(s.Completed), Alerted = s.Alerted, Flagged = s.Flagged, List = s.List ?? "", Notes = s.Notes ?? "", Priority = s.Priority, Repeat = s.Repeat, Sub = s.Sub });
                    return;
                }
                if (!File.Exists(OldPath)) return;
                foreach (string line in File.ReadAllLines(OldPath, Encoding.UTF8))
                {
                    string[] p = line.Split(new[] { '|' }, 3);
                    long t;
                    if (p.Length != 3 || !long.TryParse(p[0], out t) || t < 0 || t > DateTime.MaxValue.Ticks) continue;
                    all.Add(new IslandNote { Due = new DateTime(t), Alerted = p[1] == "1", Text = p[2] });
                }
                Save();
            }
            catch (Exception e)
            {
                // A damaged file is kept aside rather than overwritten by the next save.
                Program.Log("Reminders: " + e.Message);
                try { if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".damaged", true); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        public static void Save()
        {
            open = null;
            try
            {
                var saved = new List<Saved>();
                foreach (IslandNote n in All) saved.Add(new Saved { Text = n.Text, Due = Write(n.Due), Completed = Write(n.Completed), Alerted = n.Alerted, Flagged = n.Flagged, List = n.List, Notes = n.Notes, Priority = n.Priority, Repeat = n.Repeat, Sub = n.Sub });
                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(FilePath + ".tmp", new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(saved), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Replace(FilePath + ".tmp", FilePath, null);
                else File.Move(FilePath + ".tmp", FilePath);
            }
            catch (Exception e) { Program.Log("Reminders: " + e.Message); }
        }

        public static IslandNote Add(string input) { return Add(Parse(input, DateTime.Now)); }

        public static IslandNote Add(IslandNote n)
        {
            if (n == null) return null;
            All.Insert(0, n);
            Save();
            return n;
        }

        public static void Remove(IslandNote n) { if (All.Remove(n)) Save(); }

        public static void Toggle(IslandNote n)
        {
            n.Completed = n.Done ? DateTime.MinValue : DateTime.Now;
            // completing a repeating reminder leaves the next one in the list
            if (n.Done && n.Repeat > 0 && n.Due != DateTime.MinValue)
            {
                DateTime next = n.Due;
                do next = n.Repeat == 1 ? next.AddDays(1) : n.Repeat == 2 ? next.AddDays(7) : n.Repeat == 3 ? next.AddMonths(1) : next.AddYears(1);
                while (next <= DateTime.Now);
                All.Insert(0, new IslandNote { Text = n.Text, Due = next, Flagged = n.Flagged, List = n.List, Notes = n.Notes, Priority = n.Priority, Repeat = n.Repeat });
                n.Repeat = 0; // the ticked one is history now; unticking it must not add another
            }
            var done = All.FindAll(x => x.Done);
            done.Sort((a, b) => b.Completed.CompareTo(a.Completed));
            for (int i = KeepDone; i < done.Count; i++) All.Remove(done[i]);
            Save();
        }

        // What the lists show: due ones by time, then those with no time (newest first).
        public static List<IslandNote> Listed()
        {
            var l = All.FindAll(n => !n.Done || n.Lingering);
            var timed = l.FindAll(n => n.Due != DateTime.MinValue);
            timed.Sort((a, b) => a.Due.CompareTo(b.Due));
            timed.AddRange(l.FindAll(n => n.Due == DateTime.MinValue));
            return timed;
        }

        const string Clk = @"(\d{1,2})(?::(\d{2}))?\s*(am|pm|a\.m\.|p\.m\.)?";
        static readonly Regex InRx = new Regex(@"\bin\s+(\d{1,4})\s*(seconds?|secs?|minutes?|mins?|m|hours?|hrs?|h|days?|d)\b", RegexOptions.IgnoreCase);
        static readonly Regex TomorrowRx = new Regex(@"\btomorrow\b(?:\s+(?:at\s+)?" + Clk + @"(?![\w:]))?", RegexOptions.IgnoreCase);
        static readonly Regex AtRx = new Regex(@"\bat\s+" + Clk + @"(?![\w:])", RegexOptions.IgnoreCase);
        static readonly Regex BareRx = new Regex(@"(?<![\w:])(\d{1,2})(?::(\d{2}))?\s*(am|pm)\b", RegexOptions.IgnoreCase);

        // Null when there is nothing to keep.
        public static IslandNote Parse(string input, DateTime now)
        {
            string text = (input ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (text.Length == 0) return null;
            var n = new IslandNote();
            Match m = InRx.Match(text);
            if (m.Success)
            {
                int v = int.Parse(m.Groups[1].Value);
                char u = char.ToLowerInvariant(m.Groups[2].Value[0]);
                n.Due = u == 's' ? now.AddSeconds(v) : u == 'm' ? now.AddMinutes(v) : u == 'h' ? now.AddHours(v) : now.AddDays(v);
            }
            else if ((m = TomorrowRx.Match(text)).Success)
            {
                TimeSpan t;
                if (!m.Groups[1].Success) t = new TimeSpan(9, 0, 0);
                else if (!Time(m, out t)) m = Match.Empty;
                if (m.Success) n.Due = now.Date.AddDays(1) + t;
            }
            else
            {
                m = AtRx.Match(text);
                if (!m.Success) m = BareRx.Match(text);
                TimeSpan t;
                if (m.Success && Time(m, out t))
                {
                    DateTime due = now.Date + t;
                    // "at 5" with no am/pm means the next 5 o'clock.
                    if (!m.Groups[3].Success && t.Hours < 12 && due <= now && due.AddHours(12) > now) due = due.AddHours(12);
                    if (due <= now) due = due.AddDays(1);
                    n.Due = due;
                }
                else m = Match.Empty;
            }
            if (m.Success) text = (text.Substring(0, m.Index) + " " + text.Substring(m.Index + m.Length)).Trim();
            text = Regex.Replace(text, @"^remind me( to)?\b", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\s+", " ").Trim(' ', ',', '-', ':');
            if (text.Length == 0) { if (n.Due == DateTime.MinValue) return null; text = "Reminder"; }
            n.Text = char.ToUpper(text[0], CultureInfo.CurrentCulture) + text.Substring(1);
            return n;
        }

        static bool Time(Match m, out TimeSpan t)
        {
            t = TimeSpan.Zero;
            int h = int.Parse(m.Groups[1].Value), min = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
            string ap = m.Groups[3].Success ? m.Groups[3].Value.ToLowerInvariant().Replace(".", "") : "";
            if (min > 59 || h > 23 || (ap.Length > 0 && (h < 1 || h > 12))) return false;
            if (ap == "pm" && h < 12) h += 12;
            if (ap == "am" && h == 12) h = 0;
            t = new TimeSpan(h, min, 0);
            return true;
        }
    }

    sealed partial class IslandForm
    {
        // A due reminder waits while the panel or a notification is up, then peeks once with a sound.
        void CheckReminders()
        {
            if (!IslandNotes.On || mode == Mode.Panel || mode == Mode.Notif || mode == Mode.Toast || IslandEntry.IsOpen || IslandSheet.IsOpen || !Visible) return;
            DateTime now = DateTime.Now;
            foreach (IslandNote n in IslandNotes.Items)
            {
                if (n.Alerted || n.Due == DateTime.MinValue || n.Due > now) continue;
                n.Alerted = true;
                IslandNotes.Save();
                AlertSounds.Reminder();
                string t = n.Text.Length > 22 ? n.Text.Substring(0, 21) + "…" : n.Text;
                ShowToast(t, n.Due.ToString("h:mm tt"), SysBlue, 5, -1, 6, null, () => ExpandCard("reminders"));
                break;
            }
        }

        static int RemindersH { get { return (int)(92 * Ds); } }
        static Font reminderCount;
        System.Windows.Forms.Timer lingerTimer;

        void ReminderToggle(IslandNote n)
        {
            IslandNotes.Toggle(n);
            if (lingerTimer == null)
            {
                lingerTimer = new System.Windows.Forms.Timer { Interval = (int)(IslandNotes.Linger * 1000) + 60 };
                lingerTimer.Tick += (s, e) => { lingerTimer.Stop(); RemindersRepaint(); };
            }
            lingerTimer.Stop(); lingerTimer.Start();
            RemindersRepaint();
        }

        void RemindersRepaint()
        {
            Surface old;
            if (slides.TryGetValue("reminders", out old)) { old.Dispose(); slides.Remove("reminders"); }
            Wake();
        }

        // The tick circle: a hollow ring, or a ring with a filled centre once completed.
        static void TickCircle(Graphics g, RectangleF c, Color ring, Color fill, bool done, bool hot)
        {
            using (var p = new Pen(done ? fill : ring, c.Width * 0.09f)) g.DrawEllipse(p, c);
            if (!done && !hot) return;
            using (var b = new SolidBrush(done ? fill : Color.FromArgb(fill.A * 2 / 5, fill))) g.FillEllipse(b, RectangleF.Inflate(c, -c.Width * 0.18f, -c.Height * 0.18f));
        }

        // Like the iOS medium widget: add button, count and list name on the left, the next three reminders beside them.
        void DrawReminders(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            Graphics g = c.G;
            if (reminderCount == null) reminderCount = Typography.Text(17f, Weight.Semibold);
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float left = r.Left + 18, side = 72 * s;
            var plus = new RectangleF(left, r.Top + 8 * s, 28 * s, 28 * s);
            c.AddHit(Rectangle.Round(RectangleF.Inflate(plus, 5 * s, 5 * s)), () => ExpandCard("reminders"));
            using (var b = new SolidBrush(c.Fade(Color.FromArgb(!PressFx.On && plus.Contains(c.Cursor) ? 255 : 220, SysBlue)))) g.FillEllipse(b, plus);
            using (var p = new Pen(c.Fade(Color.White), 2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                float mx = plus.Left + plus.Width / 2, my = plus.Top + plus.Height / 2, k = 5.5f * s;
                g.DrawLine(p, mx - k, my, mx + k, my);
                g.DrawLine(p, mx, my - k, mx, my + k);
            }
            CardText(c, IslandNotes.Count.ToString(), reminderCount, Color.White, plus.Right, r.Top + 6 * s, left + side - plus.Right, 32 * s, StringAlignment.Center);
            CardText(c, "Reminders", nameFont, SysBlue, left - 2, r.Bottom - 30 * s, side + 4, 22 * s);

            List<IslandNote> list = IslandNotes.Listed();
            float x0 = left + side + 8 * s, right = r.Right - 14, row = 27 * s, y = r.Top + (r.Height - 3 * row) / 2;
            if (list.Count == 0) CardText(c, "No reminders", bodyFont, Secondary, x0, y + row, right - x0, row, StringAlignment.Center);
            for (int i = 0; i < Math.Min(3, list.Count); i++, y += row)
            {
                IslandNote n = list[i];
                bool over = new RectangleF(x0, y, right - x0, row).Contains(c.Cursor);
                var circle = new RectangleF(x0 + 2 * s, y + (row - 17 * s) / 2, 17 * s, 17 * s);
                var tick = RectangleF.Inflate(circle, 6 * s, (row - circle.Height) / 2);
                c.AddHit(Rectangle.Round(tick), () => ReminderToggle(n));
                TickCircle(g, circle, c.Fade(Color.FromArgb(120, 255, 255, 255)), c.Fade(SysBlue), n.Done, tick.Contains(c.Cursor));
                float x = circle.Right + 9 * s, end = right - 4 * s;
                if (over)
                {
                    var del = new RectangleF(end - 16 * s, y + (row - 16 * s) / 2, 16 * s, 16 * s);
                    c.AddHit(Rectangle.Round(RectangleF.Inflate(del, 5 * s, (row - del.Height) / 2)), () => { IslandNotes.Remove(n); RemindersRepaint(); });
                    using (var p = new Pen(c.Fade(Color.FromArgb(del.Contains(c.Cursor) ? 255 : 130, 255, 255, 255)), 1.5f * s))
                    {
                        g.DrawLine(p, del.Left + 4 * s, del.Top + 4 * s, del.Right - 4 * s, del.Bottom - 4 * s);
                        g.DrawLine(p, del.Right - 4 * s, del.Top + 4 * s, del.Left + 4 * s, del.Bottom - 4 * s);
                    }
                    end = del.Left - 6 * s;
                }
                if (n.Due != DateTime.MinValue)
                {
                    // today shows the time, other days the day
                    string when = n.Due.Date == DateTime.Today ? n.Due.ToString("h:mm tt") : n.When.Substring(0, n.When.IndexOf(','));
                    float tw = g.MeasureString(when, nameFont).Width + 4;
                    CardText(c, when, nameFont, n.Overdue ? SysRed : Secondary, end - tw, y, tw, row, StringAlignment.Far);
                    end -= tw + 6 * s;
                }
                string text = Typography.Safe(n.Text);
                CardText(c, text, Typography.FontFor(bodyFont, text), n.Done ? Secondary : Color.White, x, y, end - x, row);
            }
            g.Restore(state);
        }

        // The expanded list: add with an optional due time, then Today, Scheduled and the rest.
        internal sealed class RemindersView : SheetView
        {
            static readonly string[] Quick = { "", "in 1 hour", "at 8pm", "tomorrow 9am" };
            static readonly string[] QuickNames = { "No time", "In 1 hour", "8 PM", "Tomorrow" };
            readonly LineInput input = new LineInput(200);
            int quick;
            bool showDone;
            double tickedAt = -10;
            public override string Title { get { return "Reminders"; } }
            public override string Symbol { get { return "note"; } }
            public override Color Tint { get { return SysBlue; } }
            public override int RefreshMs { get { return IslandTime.Now - tickedAt < IslandNotes.Linger + 0.8 ? 100 : 530; } }

            public override void Typed(char c) { input.Type(c); S.Changed(); }

            public override bool Key(Keys key)
            {
                if (key == Keys.Return) { Add(); return true; }
                if (!input.Key(key)) return false;
                S.Changed(); return true;
            }

            void Add()
            {
                IslandNote n = IslandNotes.Parse(input.Text, DateTime.Now);
                if (n == null) return;
                // A time typed into the text wins over the chosen chip.
                if (n.Due == DateTime.MinValue && quick > 0) n.Due = IslandNotes.Parse("x " + Quick[quick], DateTime.Now).Due;
                IslandNotes.Add(n);
                input.Clear(); quick = 0; S.ScrollTop(); S.Changed();
            }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                float s = S.Ds, left = p.Left + 18, w = p.Width - 36, y = p.Top + 4 * s;
                var field = new RectangleF(left, y, w - 64 * s, 34 * s);
                S.Round(g, field, 10 * s, S.Fill(a));
                input.Draw(g, new RectangleF(field.Left + 10, field.Top, field.Width - 20, field.Height), S.Row, S.White(a), IslandSheet.A(SysBlue, a), S.Faint(a), "New reminder, e.g. call Sam at 5pm", true);
                S.AddHit(Rectangle.Round(field), () => { input.Click(S.Pointer.X); S.Changed(); });
                S.Button(g, new RectangleF(field.Right + 8, y, w - field.Width - 8, field.Height), "Add", SysBlue, a, Add);
                y += 40 * s;
                float chip = (w - 18) / 4f;
                for (int i = 0; i < Quick.Length; i++)
                {
                    int k = i;
                    S.Button(g, new RectangleF(left + i * (chip + 6), y, chip, 26 * s), QuickNames[i], quick == i ? SysBlue : Color.White, a, () => { quick = k; S.Changed(); });
                }
                y += 34 * s;

                var open = IslandNotes.Listed();
                var today = open.FindAll(n => n.Due != DateTime.MinValue && n.Due.Date <= DateTime.Today);
                var later = open.FindAll(n => n.Due.Date > DateTime.Today);
                var any = open.FindAll(n => n.Due == DateTime.MinValue);
                var done = showDone ? IslandNotes.All.FindAll(n => n.Done && !n.Lingering) : new List<IslandNote>();

                var area = new RectangleF(left, y, w, p.Bottom - 40 * s - y);
                var state = g.Save();
                g.SetClip(area, CombineMode.Intersect);
                float at = y - S.Scroll, begin = at;
                at = Section(g, area, at, "Today", today, a);
                at = Section(g, area, at, "Scheduled", later, a);
                at = Section(g, area, at, "Reminders", any, a);
                at = Section(g, area, at, "Completed", done, a);
                if (at == begin) S.Say(g, "No reminders", S.Caption, S.Faint(a), new RectangleF(left, y + 20 * s, w, 24 * s), StringAlignment.Center);
                S.ScrollLimit(at - begin - area.Height);
                g.Restore(state);

                float foot = p.Bottom - 32 * s;
                S.Say(g, IslandNotes.Count + (IslandNotes.Count == 1 ? " reminder" : " reminders"), S.Caption, S.Gray(a), new RectangleF(left, foot, w / 2, 24 * s));
                if (IslandNotes.DoneCount > 0)
                    S.Button(g, new RectangleF(left + w - 160 * s, foot - s, 160 * s, 26 * s), (showDone ? "Hide" : "Show") + " completed (" + IslandNotes.DoneCount + ")", SysBlue, a, () => { showDone = !showDone; S.ScrollTop(); S.Changed(); });
            }

            float Section(Graphics g, RectangleF area, float at, string name, List<IslandNote> list, int a)
            {
                if (list.Count == 0) return at;
                float s = S.Ds;
                S.Say(g, name, S.Caption, IslandSheet.A(SysBlue, a), new RectangleF(area.Left + 2, at, area.Width - 4, 20 * s));
                at += 22 * s;
                foreach (IslandNote each in list)
                {
                    IslandNote n = each;
                    var r = new RectangleF(area.Left, at, area.Width, 40 * s);
                    at += 44 * s;
                    if (r.Bottom < area.Top || r.Top > area.Bottom) continue;
                    S.Round(g, r, 10 * s, S.Fill(a));
                    var circle = new RectangleF(r.Left + 10, r.Top + 10 * s, 20 * s, 20 * s);
                    var tick = RectangleF.Inflate(circle, 8 * s, 9 * s);
                    TickCircle(g, circle, IslandSheet.A(Color.FromArgb(130, 255, 255, 255), a), IslandSheet.A(SysBlue, a), n.Done, tick.Contains(S.Pointer));
                    S.AddHit(Rectangle.Round(RectangleF.Intersect(tick, area)), () => { IslandNotes.Toggle(n); tickedAt = IslandTime.Now; S.Changed(); });
                    bool timed = n.Due != DateTime.MinValue;
                    float x = circle.Right + 12, tw = r.Right - 34 * s - x;
                    S.Say(g, n.Text, S.Row, n.Done ? S.Gray(a) : S.White(a), new RectangleF(x, r.Top + (timed ? 3 * s : 0), tw, timed ? 19 * s : r.Height));
                    if (timed) S.Say(g, n.When, S.Caption, n.Overdue ? IslandSheet.A(SysRed, a) : S.Gray(a), new RectangleF(x, r.Top + 21 * s, tw, 16 * s));
                    var del = new RectangleF(r.Right - 26 * s, r.Top + 12 * s, 16 * s, 16 * s);
                    using (var pen = new Pen(IslandSheet.A(Color.FromArgb(del.Contains(S.Pointer) ? 255 : 90, 255, 255, 255), a), 1.5f * s))
                    {
                        g.DrawLine(pen, del.Left + 4 * s, del.Top + 4 * s, del.Right - 4 * s, del.Bottom - 4 * s);
                        g.DrawLine(pen, del.Right - 4 * s, del.Top + 4 * s, del.Left + 4 * s, del.Bottom - 4 * s);
                    }
                    S.AddHit(Rectangle.Round(RectangleF.Intersect(RectangleF.Inflate(del, 8 * s, 10 * s), area)), () => { IslandNotes.Remove(n); S.Changed(); });
                }
                return at + 4 * s;
            }
        }
    }
}
