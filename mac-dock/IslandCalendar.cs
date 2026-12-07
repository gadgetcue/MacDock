// Calendar next-up: the next meeting with a countdown and a Join button. Sources, all optional: an .ics link or file
// set in Settings (island-ics), calendar.ics next to MacDock's settings, and classic Outlook when it is already
// running. With no source the section is simply not shown.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace MacDock
{
    sealed class CalEvent
    {
        public string Title, JoinUrl;
        public DateTime Start, End; // local time
        public bool AllDay;
        public string LocalId;       // set on events added in the island
        public int Colour;
        public int Source;           // 0 calendar link or file from Settings, 1 calendar.ics, 2 Outlook
    }

    static class CalendarFeed
    {
        static volatile List<CalEvent> events = new List<CalEvent>();
        public static volatile bool HasSource, Failed;
        static readonly AutoResetEvent wake = new AutoResetEvent(false);
        public static volatile bool Offline; // a web link is set but internet features are off
        public static void Poke() { wake.Set(); }
        static bool started;
        static string seenSource;
        static volatile List<KeyValuePair<string, int>> texts = new List<KeyValuePair<string, int>>(); // last loaded .ics contents, by source

        // Everything between two local times, all-day events included, from what is already loaded (nothing is fetched).
        public static List<CalEvent> Range(DateTime from, DateTime to)
        {
            var all = new List<CalEvent>();
            foreach (var t in texts)
                try { foreach (CalEvent e in Ics.Between(t.Key, from.ToUniversalTime(), to.ToUniversalTime(), true)) { e.Source = t.Value; all.Add(e); } }
                catch (Exception ex) { Program.Log(ex); }
            try { Outlook(all, from, to, true, 400); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            all.AddRange(LocalEvents.Range(from, to, true));
            all.Sort((a, b) => a.AllDay != b.AllDay && a.Start.Date == b.Start.Date ? (a.AllDay ? -1 : 1) : a.Start.CompareTo(b.Start));
            return all;
        }

        public static CalEvent Next
        {
            get
            {
                DateTime now = DateTime.Now;
                foreach (CalEvent e in events) if (e.End > now && e.Start < now.AddHours(48)) return e;
                return null;
            }
        }

        public static void Reload() { wake.Set(); }

        public static void Ensure()
        {
            string src = SetCfg.Get("island-ics") ?? "";
            if (!started)
            {
                started = true; seenSource = src;
                new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
            }
            else if (src != seenSource) { seenSource = src; wake.Set(); }
        }

        static void Loop()
        {
            while (true)
            {
                try { Refresh(); }
                catch (Exception ex) { Program.Log(ex); }
                wake.WaitOne(TimeSpan.FromMinutes(5));
            }
        }

        static void Refresh()
        {
            var all = new List<CalEvent>();
            var loaded = new List<KeyValuePair<string, int>>();
            bool source = false, failed = false;
            var paths = new List<string>();
            string set = (SetCfg.Get("island-ics") ?? "").Trim().Trim('"');
            if (set.Length > 0) paths.Add(set);
            string local = Path.Combine(AppPaths.DataDir, "calendar.ics");
            if (File.Exists(local)) paths.Add(local);
            Offline = false;
            foreach (string p in paths)
            {
                source = true;
                bool web = p.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) || p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || p.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                if (web && !NetCfg.Calendar) { Offline = true; continue; }
                try
                {
                    string ics = Load(p);
                    loaded.Add(new KeyValuePair<string, int>(ics, p == local ? 1 : 0));
                    all.AddRange(Ics.Upcoming(ics, DateTime.Now));
                }
                catch (Exception ex) { failed = true; Program.Log(ex); }
            }
            texts = loaded;
            try { if (Outlook(all, DateTime.Now, DateTime.Now.AddDays(2), false, 40)) source = true; }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            if (LocalEvents.Any) { source = true; all.AddRange(LocalEvents.Range(DateTime.Now, DateTime.Now.AddDays(14), false)); }
            all.Sort((a, b) => a.Start.CompareTo(b.Start));
            events = all; HasSource = source; Failed = failed;
        }

        static string Load(string src)
        {
            if (src.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) src = "https://" + src.Substring(9);
            if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                var req = (HttpWebRequest)WebRequest.Create(src);
                req.Timeout = 20000; req.UserAgent = "MacDock";
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                using (var res = req.GetResponse())
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    var buf = new char[8 * 1024 * 1024];
                    int n = r.ReadBlock(buf, 0, buf.Length);
                    return new string(buf, 0, n);
                }
            }
            return File.ReadAllText(src, Encoding.UTF8);
        }

        static object Invoke(object o, string name, BindingFlags kind, params object[] args)
        {
            return o.GetType().InvokeMember(name, kind, null, o, args);
        }
        static object Prop(object o, string name) { return Invoke(o, name, BindingFlags.GetProperty); }

        // Only attaches to an Outlook that is already open: it is never started just for this.
        // Every COM object taken from Outlook is released when the poll ends: held references keep Outlook running after
        // the person closes it.
        static bool Outlook(List<CalEvent> into, DateTime from, DateTime to, bool allDay, int most)
        {
            System.Diagnostics.Process[] running = System.Diagnostics.Process.GetProcessesByName("OUTLOOK");
            bool open = running.Length > 0;
            foreach (var p in running) p.Dispose();
            if (!open) return false;
            var held = new List<object>();
            Func<object, object> keep = o => { if (o != null && Marshal.IsComObject(o)) held.Add(o); return o; };
            try
            {
                object app = keep(Marshal.GetActiveObject("Outlook.Application"));
                object ns = keep(Invoke(app, "GetNamespace", BindingFlags.InvokeMethod, "MAPI"));
                object folder = keep(Invoke(ns, "GetDefaultFolder", BindingFlags.InvokeMethod, 9)); // olFolderCalendar
                object items = keep(Prop(folder, "Items"));
                Invoke(items, "Sort", BindingFlags.InvokeMethod, "[Start]");
                Invoke(items, "IncludeRecurrences", BindingFlags.SetProperty, true);
                string filter = "[End] > '" + from.ToString("g") + "' AND [Start] < '" + to.ToString("g") + "'";
                object found = keep(Invoke(items, "Restrict", BindingFlags.InvokeMethod, filter));
                object item = keep(Invoke(found, "GetFirst", BindingFlags.InvokeMethod));
                for (int i = 0; item != null && i < most; i++)
                {
                    bool whole = (bool)Prop(item, "AllDayEvent");
                    if (allDay || !whole)
                    {
                        // The body is read only when the location has no meeting link: it is the large, sensitive part.
                        string where = Prop(item, "Location") as string ?? "";
                        string join = Ics.JoinLink(where) ?? Ics.JoinLink(Prop(item, "Body") as string);
                        into.Add(new CalEvent { AllDay = whole, Source = 2, Title = Prop(item, "Subject") as string ?? "Meeting", Start = (DateTime)Prop(item, "Start"), End = (DateTime)Prop(item, "End"), JoinUrl = join });
                    }
                    item = keep(Invoke(found, "GetNext", BindingFlags.InvokeMethod));
                }
                return true;
            }
            finally
            {
                for (int i = held.Count - 1; i >= 0; i--) try { Marshal.ReleaseComObject(held[i]); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }
    }

    // A small iCalendar reader: events, daily/weekly/monthly/yearly repeats, exceptions and moved instances.
    static class Ics
    {
        sealed class Raw
        {
            public string Uid = "", Title = "Meeting", Rule, Text = "";
            public DateTime Start, End; // in Zone
            public TimeZoneInfo Zone = TimeZoneInfo.Local;
            public bool AllDay, Cancelled;
            public DateTime? RecurrenceUtc;
            public List<DateTime> ExUtc = new List<DateTime>();
        }

        static readonly Regex joinRe = new Regex(@"https://(?:[\w.-]*\.)?(?:teams\.microsoft\.com|teams\.live\.com|zoom\.us|meet\.google\.com|webex\.com|whereby\.com|gotomeeting\.com|meet\.jit\.si)/[^\s<>""\\]+", RegexOptions.IgnoreCase);

        public static string JoinLink(string text)
        {
            Match m = joinRe.Match(text ?? "");
            return m.Success ? m.Value.TrimEnd('.', ',', ';', ')', ']') : null;
        }

        static readonly string[][] iana =
        {
            new[] { "Asia/Kolkata", "India Standard Time" }, new[] { "Asia/Calcutta", "India Standard Time" },
            new[] { "Europe/London", "GMT Standard Time" }, new[] { "Europe/Paris", "Romance Standard Time" }, new[] { "Europe/Berlin", "W. Europe Standard Time" },
            new[] { "America/New_York", "Eastern Standard Time" }, new[] { "America/Chicago", "Central Standard Time" }, new[] { "America/Denver", "Mountain Standard Time" },
            new[] { "America/Los_Angeles", "Pacific Standard Time" }, new[] { "Asia/Tokyo", "Tokyo Standard Time" }, new[] { "Asia/Shanghai", "China Standard Time" },
            new[] { "Asia/Hong_Kong", "China Standard Time" }, new[] { "Asia/Singapore", "Singapore Standard Time" }, new[] { "Asia/Dubai", "Arabian Standard Time" },
            new[] { "Australia/Sydney", "AUS Eastern Standard Time" }, new[] { "Etc/UTC", "UTC" }, new[] { "UTC", "UTC" },
        };

        static TimeZoneInfo Zone(string id)
        {
            if (string.IsNullOrEmpty(id)) return TimeZoneInfo.Local;
            id = id.Trim('"');
            foreach (string[] p in iana) if (string.Equals(p[0], id, StringComparison.OrdinalIgnoreCase)) { id = p[1]; break; }
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { return TimeZoneInfo.Local; }
        }

        static bool Time(string value, TimeZoneInfo zone, out DateTime t, out TimeZoneInfo used, out bool allDay)
        {
            used = zone; allDay = value.Length == 8;
            if (value.EndsWith("Z")) { used = TimeZoneInfo.Utc; value = value.TrimEnd('Z'); }
            return DateTime.TryParseExact(value, allDay ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
        }

        static DateTime Utc(DateTime t, TimeZoneInfo z)
        {
            t = DateTime.SpecifyKind(t, DateTimeKind.Unspecified);
            if (z.IsInvalidTime(t)) t = t.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(t, z);
        }

        static string Unescape(string s) { return s.Replace("\\n", " ").Replace("\\N", " ").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\"); }

        // Timed events of the next two weeks.
        public static List<CalEvent> Upcoming(string ics, DateTime nowLocal)
        {
            DateTime now = nowLocal.ToUniversalTime();
            return Between(ics, now, now.AddDays(14), false);
        }

        public static List<CalEvent> Between(string ics, DateTime from, DateTime to, bool allDay)
        {
            ics = ics.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "");
            var raws = new List<Raw>();
            Raw e = null;
            int nested = 0;
            bool hasEnd = false;
            foreach (string line in ics.Split('\n'))
            {
                if (line == "BEGIN:VEVENT") { e = new Raw(); nested = 0; hasEnd = false; continue; }
                if (e == null) continue;
                if (line == "END:VEVENT") { if (e.Start != DateTime.MinValue) { if (!hasEnd) e.End = e.Start.AddHours(e.AllDay ? 24 : 0.5); raws.Add(e); } e = null; continue; }
                if (line.StartsWith("BEGIN:")) { nested++; continue; }
                if (line.StartsWith("END:")) { nested--; continue; }
                if (nested > 0) continue; // alarms have their own SUMMARY and DESCRIPTION
                int colon = -1; bool quoted = false;
                for (int i = 0; i < line.Length; i++) { if (line[i] == '"') quoted = !quoted; else if (line[i] == ':' && !quoted) { colon = i; break; } }
                if (colon < 0) continue;
                string head = line.Substring(0, colon), value = line.Substring(colon + 1).Trim();
                string[] parts = head.Split(';');
                string name = parts[0].ToUpperInvariant(), tzid = null;
                foreach (string p in parts) if (p.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase)) tzid = p.Substring(5);
                DateTime t; TimeZoneInfo z; bool day;
                switch (name)
                {
                    case "UID": e.Uid = value; break;
                    case "SUMMARY": e.Title = Unescape(value); break;
                    case "RRULE": e.Rule = value; break;
                    case "STATUS": e.Cancelled = value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase); break;
                    case "DTSTART": if (Time(value, Zone(tzid), out t, out z, out day)) { e.Start = t; e.Zone = z; e.AllDay = day; } break;
                    case "DTEND": if (Time(value, Zone(tzid), out t, out z, out day)) { e.End = TimeZoneInfo.ConvertTimeFromUtc(Utc(t, z), e.Zone); hasEnd = true; } break;
                    case "DURATION":
                        try { e.End = e.Start + System.Xml.XmlConvert.ToTimeSpan(value); hasEnd = true; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        break;
                    case "RECURRENCE-ID": if (Time(value, Zone(tzid), out t, out z, out day)) e.RecurrenceUtc = Utc(t, z); break;
                    case "EXDATE":
                        foreach (string v in value.Split(',')) if (Time(v, Zone(tzid), out t, out z, out day)) e.ExUtc.Add(Utc(t, z));
                        break;
                    case "LOCATION": case "DESCRIPTION": case "URL": case "X-GOOGLE-CONFERENCE": case "X-MICROSOFT-SKYPETEAMSMEETINGURL":
                        // Dedicated conference fields go first so they win over links quoted in the description.
                        e.Text = name.StartsWith("X-") ? Unescape(value) + " " + e.Text : e.Text + " " + Unescape(value);
                        break;
                }
            }

            var moved = new HashSet<string>();
            foreach (Raw r in raws) if (r.RecurrenceUtc.HasValue) moved.Add(r.Uid + "|" + r.RecurrenceUtc.Value.Ticks);
            var list = new List<CalEvent>();
            foreach (Raw r in raws)
            {
                if ((r.AllDay && !allDay) || r.Cancelled) continue;
                TimeSpan len = r.End - r.Start;
                foreach (DateTime s in r.Rule == null || r.RecurrenceUtc.HasValue ? new[] { r.Start } : (IEnumerable<DateTime>)Expand(r.Start, r.Rule, r.Zone, from - len, to))
                {
                    DateTime u = Utc(s, r.Zone);
                    if (u + len <= from || u > to) continue;
                    if (r.Rule != null && !r.RecurrenceUtc.HasValue && (moved.Contains(r.Uid + "|" + u.Ticks) || r.ExUtc.Contains(u))) continue;
                    list.Add(new CalEvent { AllDay = r.AllDay, Title = r.Title, Start = u.ToLocalTime(), End = (u + len).ToLocalTime(), JoinUrl = JoinLink(r.Text) });
                }
            }
            return list;
        }

        // Start times (in the event's zone) of a repeating event that fall before 'toUtc' and after 'fromUtc'.
        static List<DateTime> Expand(DateTime start, string rule, TimeZoneInfo zone, DateTime fromUtc, DateTime toUtc)
        {
            var f = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in rule.Split(';')) { int eq = p.IndexOf('='); if (eq > 0) f[p.Substring(0, eq)] = p.Substring(eq + 1); }
            string freq, v;
            f.TryGetValue("FREQ", out freq);
            int interval = 1, count = int.MaxValue;
            if (f.TryGetValue("INTERVAL", out v)) int.TryParse(v, out interval);
            interval = Math.Max(1, interval);
            if (f.TryGetValue("COUNT", out v)) int.TryParse(v, out count);
            DateTime until = DateTime.MaxValue;
            if (f.TryGetValue("UNTIL", out v)) { DateTime t; TimeZoneInfo z; bool day; if (Time(v, zone, out t, out z, out day)) until = Utc(day ? t.AddDays(1).AddSeconds(-1) : t, z); }
            string[] byDay = f.TryGetValue("BYDAY", out v) ? v.Split(',') : new string[0];
            var days = new[] { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

            var result = new List<DateTime>();
            int made = 0;
            for (int period = 0; period < 6000 && made < count; period++)
            {
                var batch = new List<DateTime>();
                if (freq == "DAILY")
                {
                    DateTime d = start.AddDays(period * (double)interval);
                    if (byDay.Length == 0 || Array.IndexOf(byDay, days[(int)d.DayOfWeek]) >= 0) batch.Add(d);
                }
                else if (freq == "WEEKLY")
                {
                    DateTime week = start.AddDays(-(((int)start.DayOfWeek + 6) % 7) + 7.0 * period * interval); // Monday
                    if (byDay.Length == 0) batch.Add(start.AddDays(7.0 * period * interval));
                    else for (int i = 0; i < 7; i++) { DateTime d = week.AddDays(i); if (d >= start && Array.IndexOf(byDay, days[(int)d.DayOfWeek]) >= 0) batch.Add(d); }
                }
                else if (freq == "MONTHLY")
                {
                    DateTime month = new DateTime(start.Year, start.Month, 1).AddMonths(period * interval);
                    int n = DateTime.DaysInMonth(month.Year, month.Month);
                    if (byDay.Length > 0)
                    {
                        foreach (string b in byDay)
                        {
                            if (b.Length < 2) continue;
                            int dow = Array.IndexOf(days, b.Substring(b.Length - 2)), nth = 0;
                            int.TryParse(b.Substring(0, b.Length - 2), out nth);
                            if (nth == 0 && f.TryGetValue("BYSETPOS", out v)) int.TryParse(v, out nth);
                            var hits = new List<int>();
                            for (int d = 1; d <= n; d++) if ((int)month.AddDays(d - 1).DayOfWeek == dow) hits.Add(d);
                            if (nth > 0 && nth <= hits.Count) batch.Add(month.AddDays(hits[nth - 1] - 1) + start.TimeOfDay);
                            else if (nth < 0 && -nth <= hits.Count) batch.Add(month.AddDays(hits[hits.Count + nth] - 1) + start.TimeOfDay);
                            else if (nth == 0) foreach (int d in hits) batch.Add(month.AddDays(d - 1) + start.TimeOfDay);
                        }
                        batch.Sort();
                    }
                    else
                    {
                        int md = start.Day;
                        if (f.TryGetValue("BYMONTHDAY", out v)) int.TryParse(v.Split(',')[0], out md);
                        if (md < 0) md = n + md + 1;
                        if (md >= 1 && md <= n) batch.Add(month.AddDays(md - 1) + start.TimeOfDay);
                    }
                }
                else if (freq == "YEARLY") batch.Add(start.AddYears(period * interval));
                else { result.Add(start); break; }

                foreach (DateTime d in batch)
                {
                    if (d < start) continue;
                    DateTime u = Utc(d, zone);
                    if (u > until || u > toUtc || ++made > count) return result;
                    if (u >= fromUtc) result.Add(d);
                }
            }
            return result;
        }
    }

    sealed partial class IslandForm
    {
        int CalRowH { get { return (int)(44 * Ds); } }

        bool MeetingSoon
        {
            get
            {
                CalEvent e = CalendarFeed.Next;
                DateTime now = DateTime.Now;
                return e != null && e.Start - now < TimeSpan.FromMinutes(10) && now - e.Start < TimeSpan.FromMinutes(5);
            }
        }

        static string ShortCountdown(CalEvent e)
        {
            double m = (e.Start - DateTime.Now).TotalMinutes;
            return m <= 0 ? "Now" : (int)Math.Ceiling(m) + " min";
        }

        static string Countdown(CalEvent e)
        {
            DateTime now = DateTime.Now;
            if (e.Start <= now) return "Now · " + (int)Math.Ceiling((e.End - now).TotalMinutes) + " min left";
            TimeSpan d = e.Start - now;
            string when = e.Start.ToString("h:mm tt") + (e.Start.Date != now.Date ? " " + e.Start.ToString("ddd") : "");
            if (d.TotalMinutes < 60) return "in " + (int)Math.Ceiling(d.TotalMinutes) + " min · " + when;
            if (d.TotalHours < 12) return "in " + (int)d.TotalHours + " h " + d.Minutes + " min · " + when;
            return when;
        }

        // No calendar source: no row at all.
        int CalendarHeight() { return CalendarFeed.HasSource ? CalRowH : 0; }

        void DrawCalendar(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            if (!CalendarFeed.HasSource) return;
            var card = new RectangleF(pill.Left + 12, pill.Top + y + 2, pill.Width - 24, CalRowH - 4);
            DrawCard(g, card, alpha);
            float cy = card.Top + card.Height / 2f, tx = card.Left + 38;
            IslandGlyphs.DrawSharp(g, "calendar", card.Left + 20, cy, 0.85f * Ds, A(Color.FromArgb(255, 105, 97), alpha));
            var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            CalEvent e = CalendarFeed.Next;
            if (e == null)
            {
                g.DrawStringAA(CalendarFeed.Offline ? NetCfg.Blocked : CalendarFeed.Failed ? "Calendar could not be loaded" : "No upcoming meetings", bodyFont, gray, new RectangleF(tx, card.Top, card.Right - tx - 8, card.Height), fmt);
                return;
            }
            float jw = e.JoinUrl != null ? 66 * Ds : 0, tw = card.Right - tx - jw - 14, half = card.Height / 2f;
            string title = Typography.Safe(e.Title);
            DrawRich(g, title, Typography.FontFor(bodyFont, title), white, new RectangleF(tx, card.Top + 1, tw, half), fmt);
            g.DrawStringAA(Countdown(e), nameFont, gray, new RectangleF(tx, card.Top + half - 1, tw, half), fmt);
            if (e.JoinUrl == null) return;
            string url = e.JoinUrl;
            var r = new Rectangle((int)(card.Right - 8 - jw), (int)(cy - 12 * Ds), (int)jw, (int)(24 * Ds));
            hits.Add(new Hit { Rect = r, Click = () => Join(url) });
            using (var path = Layered.RoundedRect(r, r.Height / 2f))
            using (var b = new SolidBrush(A(Color.FromArgb(48, 209, 88), alpha))) g.FillPath(b, path);
            IslandGlyphs.DrawSharp(g, "video", r.Left + 17 * Ds, cy, 0.6f * Ds, A(Color.White, alpha));
            g.DrawStringAA("Join", boldFont, white, new RectangleF(r.Left + 27 * Ds, r.Top, r.Width - 29 * Ds, r.Height), fmt);
        }

        void Join(string url)
        {
            Uri link;
            if (!Pwa.IsSafeLink(url, out link)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); mode = Mode.Idle; }
            catch (Exception ex) { Program.Log(ex); }
        }
    }
}
