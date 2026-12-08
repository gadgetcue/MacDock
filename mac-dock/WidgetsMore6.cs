// Dock widgets, batch 6: Alarms, Stopwatch and Timer, Countdown, Speed Test, Window Layouts, Eye Break.
// Network: Speed Test only, and only after Start is pressed. No hooks, no child processes. Written for C# 5.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    // A widget that can ring: chimes every 3 s for up to a minute while its tile pulses and its panel offers Stop.
    abstract class RingWidget : GlyphWidget
    {
        protected string ringing; DateTime ringFrom, chimedAt;
        protected void Ring(string what) { ringing = what; ringFrom = DateTime.UtcNow; chimedAt = ringFrom; AlertSounds.Timer(); Show(); }
        protected void RingTick()
        {
            if (ringing == null) return;
            if ((DateTime.UtcNow - ringFrom).TotalSeconds > 60) { ringing = null; return; }
            if ((DateTime.UtcNow - chimedAt).TotalSeconds >= 3) { AlertSounds.Timer(); chimedAt = DateTime.UtcNow; }
        }
        void Show()
        {
            try
            {
                Rectangle a = Screen.PrimaryScreen.WorkingArea;
                Widgets.OpenPanel(this, new Point(a.Left + a.Width / 2, a.Bottom - 96));
            }
            catch (Exception e) { Program.Log(e); }
        }
        public override bool Animating { get { return ringing != null; } }
        protected void Pulse(Graphics g)
        {
            if (ringing == null) return;
            double k = Motion.Reduced ? 1 : 0.5 + 0.5 * Math.Sin(Environment.TickCount / 160.0);
            using (var p = RR(new RectangleF(4, 4, 56, 56), 12)) using (var pen = new Pen(Color.FromArgb((int)(60 + 195 * k), 255, 255, 255), 2.5f + (float)k * 1.5f)) g.DrawPath(pen, p);
        }
    }

    // ===================================================================== Alarms
    sealed class AlarmWidget : RingWidget
    {
        public override string Id { get { return "alarms"; } }
        public override string Name { get { return "Alarms"; } }
        public override string Desc { get { return "Alarms with repeat days and a soft chime, saved on this PC. They ring while the widget is in the dock and the PC is awake."; } }
        public override string Category { get { return "Productivity"; } }

        sealed class Alarm { public bool On; public int Minute, Days; public string Text; } // Days: bit 0 = Sunday; 0 = once
        List<Alarm> list; bool deleting; DateTime checkedTo = DateTime.MinValue, snoozeAt = DateTime.MinValue; string snoozeText;

        List<Alarm> All
        {
            get
            {
                if (list != null) return list;
                var l = new List<Alarm>();
                string[] lines = ReadData("widget-alarms.txt");
                foreach (string line in lines ?? new string[0])
                {
                    string[] p = line.Split(new[] { '|' }, 4); int m, d;
                    if (p.Length == 4 && int.TryParse(p[1], out m) && int.TryParse(p[2], out d)) l.Add(new Alarm { On = p[0] == "1", Minute = m, Days = d, Text = p[3] });
                }
                if (lines != null) list = l;
                return l;
            }
        }
        void Save() { if (list != null) WriteData("widget-alarms.txt", list.Select(a => (a.On ? "1" : "0") + "|" + a.Minute + "|" + a.Days + "|" + a.Text).ToArray()); }

        static DateTime? Next(Alarm a, DateTime after)
        {
            if (!a.On) return null;
            for (int i = 0; i < 8; i++)
            {
                DateTime t = after.Date.AddDays(i).AddMinutes(a.Minute);
                if (t > after && (a.Days == 0 || (a.Days & (1 << (int)t.DayOfWeek)) != 0)) return t;
            }
            return null;
        }
        static string Time(int minute) { return DateTime.Today.AddMinutes(minute).ToString("t", CultureInfo.CurrentCulture); }
        static string DaysText(int d)
        {
            if (d == 0) return "Once"; if (d == 127) return "Daily"; if (d == 62) return "Weekdays"; if (d == 65) return "Weekends";
            return string.Join(" ", Enumerable.Range(0, 7).Where(i => (d & (1 << i)) != 0).Select(i => CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedDayNames[i]).ToArray());
        }

        public override void Tick()
        {
            DateTime now = DateTime.Now;
            // anything due since the last look, but not older than two minutes (a PC that slept through it stays quiet)
            DateTime from = checkedTo == DateTime.MinValue || (now - checkedTo).TotalMinutes > 2 || checkedTo > now ? now.AddSeconds(-2) : checkedTo;
            checkedTo = now;
            foreach (Alarm a in All)
            {
                DateTime? t = Next(a, from);
                if (t == null || t.Value > now) continue;
                if (a.Days == 0) { a.On = false; Save(); }
                Ring(Time(a.Minute) + (a.Text.Length > 0 ? "  " + a.Text : ""));
            }
            if (snoozeAt != DateTime.MinValue && now >= snoozeAt) { snoozeAt = DateTime.MinValue; Ring(snoozeText); }
            RingTick();
        }

        string NextText
        {
            get
            {
                DateTime now = DateTime.Now;
                DateTime? t = All.Select(a => Next(a, now)).Where(x => x != null).OrderBy(x => x).FirstOrDefault();
                if (snoozeAt != DateTime.MinValue && (t == null || snoozeAt < t)) t = snoozeAt;
                return t == null ? "" : t.Value.ToString("t", CultureInfo.CurrentCulture);
            }
        }
        public override string Sig() { return NextText + "|" + (ringing != null); }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0xFF6A5E), Rgb(0xE0302A));
            Dot(g, Color.White, 32, 30, 16);
            Stroke(g, Rgb(0xE0302A), 3, P(32, 20), P(32, 31), P(39, 35));
            Stroke(g, Color.White, 4, P(14, 17), P(21, 11)); Stroke(g, Color.White, 4, P(50, 17), P(43, 11));
            string n = NextText;
            Label(g, n.Length > 0 ? n : "Off", 8, Color.White, 55);
            Pulse(g);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Alarms") };
            if (ringing != null)
            {
                string what = ringing;
                l.Add(WidgetRow.Big("Alarm", Cut(Clean(what), 34)));
                l.Add(WidgetRow.Buttons(B("Stop", () => ringing = null), B("Snooze 9 min", () => { snoozeText = what; snoozeAt = DateTime.Now.AddMinutes(9); ringing = null; })));
                return l;
            }
            if (All.Count == 0) l.Add(WidgetRow.Line("No alarms", ""));
            foreach (Alarm each in All.OrderBy(a => a.Minute).Take(8))
            {
                Alarm a = each;
                var r = WidgetRow.Entry(null, Time(a.Minute) + "  " + Cut(Clean(a.Text), 12), DaysText(a.Days).Length > 10 ? "Custom" : DaysText(a.Days),
                    () => { if (deleting) All.Remove(a); else a.On = !a.On; Save(); });
                r.Side = deleting ? "Delete" : a.On ? "On" : "Off";
                l.Add(r);
            }
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Add", () => Dialog(Add)), B(deleting ? "Done" : "Remove...", () => deleting = !deleting)));
            return l;
        }

        // "07:30 weekdays Wake up": time, then optional days (daily, weekdays, weekends, mon,wed), then a label.
        void Add()
        {
            string t = RenameBox.Show("07:30 daily ", "New alarm: time, days (daily / weekdays / mon,fri), label");
            if (t == null) return;
            string[] p = t.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            DateTime time; int next = 1, days = 0;
            if (p.Length == 0) return;
            string first = p[0];
            if (p.Length > 1 && (p[1].Equals("am", StringComparison.OrdinalIgnoreCase) || p[1].Equals("pm", StringComparison.OrdinalIgnoreCase))) { first += " " + p[1]; next = 2; }
            if (!DateTime.TryParse(first, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out time)) { MacBox.Show("Enter a time such as 07:30 or 7:30 pm.", "MacDock"); return; }
            if (p.Length > next)
            {
                int d = ParseDays(p[next]);
                if (d >= 0) { days = d; next++; }
            }
            All.Add(new Alarm { On = true, Minute = (int)time.TimeOfDay.TotalMinutes, Days = days, Text = string.Join(" ", p.Skip(next).ToArray()) });
            Save();
        }

        static int ParseDays(string s)
        {
            s = s.ToLowerInvariant();
            if (s == "once") return 0; if (s == "daily") return 127; if (s == "weekdays") return 62; if (s == "weekends") return 65;
            int mask = 0;
            string[] names = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };
            foreach (string part in s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int i = Array.IndexOf(names, part.Length > 3 ? part.Substring(0, 3) : part);
                if (i < 0) return -1;
                mask |= 1 << i;
            }
            return mask == 0 ? -1 : mask;
        }
    }

    // ===================================================================== Stopwatch and timer
    sealed class StopwatchWidget : RingWidget
    {
        public override string Id { get { return "stopwatch"; } }
        public override string Name { get { return "Stopwatch and Timer"; } }
        public override string Desc { get { return "Stopwatch with laps and quick countdowns that keep running when the panel is closed."; } }
        public override string Category { get { return "Productivity"; } }

        // The same timer and stopwatch as the desktop widgets and the Island.
        static DeskArt.TimerState Tm { get { return DeskArt.SharedTimer; } }
        static DeskArt.TimerState Sw { get { return DeskArt.SharedWatch; } }
        bool mine; // the running timer was started here: this widget rings until stopped

        static bool Counting { get { return Tm.Active; } }
        static TimeSpan Left { get { return Counting ? TimeSpan.FromSeconds(Math.Max(0, Tm.Length - Tm.Elapsed)) : TimeSpan.Zero; } }
        static TimeSpan Run { get { return TimeSpan.FromSeconds(Sw.Elapsed); } }
        public override bool Live { get { return Sw.Running || Tm.Running; } }
        public override void Removed() { mine = false; ringing = null; }

        public override void Tick()
        {
            DeskArt.TimerCheck();
            IslandForm.CheckExtraTimers();
            if (mine && !Tm.Active) { mine = false; if (Tm.Done) Ring("Timer finished"); }
            RingTick();
        }

        static string Clock(TimeSpan t, bool tenths)
        {
            string s = (t.TotalHours >= 1 ? (int)t.TotalHours + ":" : "") + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
            return tenths ? s + "." + (t.Milliseconds / 10).ToString("00") : s;
        }
        static TimeSpan Up(TimeSpan t) { return TimeSpan.FromSeconds(Math.Ceiling(t.TotalSeconds)); }
        string Face_ { get { return Counting ? Clock(Up(Left), false) : Clock(Run, false); } }
        public override string Sig() { return Face_ + "|" + (ringing != null); }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x2C2F38), Rgb(0x14161B));
            using (var pen = new Pen(Rgb(0x5A5F6C), 3)) g.DrawEllipse(pen, 13, 15, 38, 38);
            Box(g, Rgb(0xFF9F0A), 28, 8, 8, 5, 2);
            double a = (Counting ? Left.TotalSeconds : Run.TotalSeconds) % 60 * Math.PI / 30;
            Stroke(g, Rgb(0xFF9F0A), 3, P(32, 34), P(32 + (float)Math.Sin(a) * 12, 34 - (float)Math.Cos(a) * 12));
            Box(g, Color.FromArgb(215, 12, 13, 17), 15, 39, 34, 12, 5);
            Label(g, Face_, 8, Color.White, 45);
            Pulse(g);
        }

        void Countdown(int minutes) { ringing = null; Tm.Reset(); Tm.Length = minutes * 60; Tm.Toggle(); mine = true; Widgets.Refresh(); }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow>();
            if (ringing != null)
            {
                l.Add(WidgetRow.Big("00:00", ringing));
                l.Add(WidgetRow.Buttons(B("Stop", () => ringing = null)));
                return l;
            }
            l.Add(WidgetRow.Title("Stopwatch"));
            l.Add(WidgetRow.Big(Clock(Run, true), Sw.Running ? "Running" : Sw.Active ? "Paused" : "Ready"));
            l.Add(WidgetRow.Buttons(B(Sw.Running ? "Pause" : "Start", Sw.Toggle),
                B(Sw.Running ? "Lap" : "Reset", () => { if (Sw.Running) Sw.Laps.Add(Sw.Elapsed); else Sw.Reset(); })));
            for (int i = Sw.Laps.Count - 1; i >= Math.Max(0, Sw.Laps.Count - 4); i--) l.Add(WidgetRow.Line("Lap " + (i + 1), Clock(TimeSpan.FromSeconds(Sw.Laps[i]), true)));
            l.Add(WidgetRow.Title("Timer"));
            if (Counting)
            {
                l.Add(WidgetRow.Line("Time left", Clock(Up(Left), false)));
                l.Add(WidgetRow.Buttons(B(Tm.Running ? "Pause" : "Resume", Tm.Toggle), B("Cancel timer", () => { mine = false; Tm.Reset(); })));
            }
            else l.Add(WidgetRow.Buttons(B("1 min", () => Countdown(1)), B("5 min", () => Countdown(5)), B("10 min", () => Countdown(10)), B("Other", () => Dialog(Custom))));
            foreach (IslandForm.ExtraTimer each in IslandForm.extraTimers.ToArray())
            {
                IslandForm.ExtraTimer extra = each;
                var row = WidgetRow.Entry(null, extra.Minutes + " min timer", Clock(Up(TimeSpan.FromSeconds(Math.Max(0, (extra.End - DateTime.Now).TotalSeconds))), false),
                    () => IslandForm.extraTimers.Remove(extra));
                row.Side = "Cancel";
                l.Add(row);
            }
            return l;
        }

        void Custom()
        {
            string t = RenameBox.Show("15", "Timer length in minutes");
            int m; if (t != null && int.TryParse(t.Trim(), out m) && m > 0 && m <= 1440) Countdown(m);
        }
    }

    // ===================================================================== Countdown to a date
    sealed class CountdownWidget : GlyphWidget
    {
        public override string Id { get { return "datecount"; } }
        public override string Name { get { return "Countdown"; } }
        public override string Desc { get { return "Days left to a date you pick: a trip, an exam, a launch. Several dates, one shown on the tile."; } }
        public override string Category { get { return "Productivity"; } }

        sealed class Day { public DateTime Date; public string Text; public bool Pin; }
        List<Day> list; bool deleting;

        List<Day> All
        {
            get
            {
                if (list != null) return list;
                var l = new List<Day>();
                string[] lines = ReadData("widget-dates.txt");
                foreach (string line in lines ?? new string[0])
                {
                    string[] p = line.Split(new[] { '|' }, 3); DateTime d;
                    if (p.Length == 3 && DateTime.TryParseExact(p[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) l.Add(new Day { Pin = p[0] == "1", Date = d, Text = p[2] });
                }
                if (lines != null) list = l;
                return l;
            }
        }
        void Save() { if (list != null) WriteData("widget-dates.txt", list.Select(x => (x.Pin ? "1" : "0") + "|" + x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "|" + x.Text).ToArray()); }

        static int In(Day d) { return (d.Date - DateTime.Today).Days; }
        Day Shown { get { return All.FirstOrDefault(x => x.Pin) ?? All.Where(x => In(x) >= 0).OrderBy(x => x.Date).FirstOrDefault(); } }
        public override string Sig() { Day d = Shown; return d == null ? "" : In(d) + "|" + d.Text; }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x34C8A0), Rgb(0x139B78));
            Color ink = Rgb(0x0F7F62);
            Box(g, Color.White, 11, 12, 42, 42, 8);
            using (var p = RR(new RectangleF(11, 12, 42, 42), 8))
            {
                var save = g.Save(); g.SetClip(p);
                using (var b = new SolidBrush(ink)) g.FillRectangle(b, 11, 12, 42, 13);
                g.Restore(save);
            }
            Day d = Shown;
            Label(g, d == null ? "DATE" : In(d) < 0 ? "DAYS AGO" : In(d) == 1 ? "DAY LEFT" : "DAYS LEFT", 6.5f, Color.White, 18.5f);
            string n = d == null ? "+" : Math.Abs(In(d)).ToString();
            Label(g, n, n.Length > 3 ? 13 : 20, ink, 39);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Countdown") };
            Day shown = Shown;
            if (shown != null) l.Add(WidgetRow.Big(Math.Abs(In(shown)) + (Math.Abs(In(shown)) == 1 ? " day" : " days"), Cut(Clean(shown.Text), 22) + (In(shown) < 0 ? " was " : " on ") + shown.Date.ToString("d MMM yyyy", CultureInfo.CurrentCulture)));
            else l.Add(WidgetRow.Line("No dates yet", ""));
            foreach (Day each in All.OrderBy(x => x.Date).Take(8))
            {
                Day d = each;
                var r = WidgetRow.Entry(null, Cut(Clean(d.Text), 20), In(d) + " d", () =>
                {
                    if (deleting) All.Remove(d); else { bool want = !d.Pin; foreach (Day x in All) x.Pin = false; d.Pin = want; }
                    Save();
                });
                r.Side = deleting ? "Delete" : d.Pin ? "Pinned" : "Pin";
                l.Add(r);
            }
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Add", () => Dialog(Add)), B(deleting ? "Done" : "Remove...", () => deleting = !deleting)));
            return l;
        }

        void Add()
        {
            string t = RenameBox.Show(DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " Trip", "New countdown: date (yyyy-mm-dd) and name");
            if (t == null) return;
            string[] p = t.Trim().Split(new[] { ' ' }, 2); DateTime d;
            if (p.Length == 0 || !(DateTime.TryParseExact(p[0], "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) || DateTime.TryParse(p[0], CultureInfo.CurrentCulture, DateTimeStyles.None, out d)))
            { MacBox.Show("Start with a date such as 2027-01-15, then a name.", "MacDock"); return; }
            All.Add(new Day { Date = d.Date, Text = p.Length > 1 ? p[1].Trim() : "Event" });
            Save();
        }
    }

    // ===================================================================== Speed test (network only after Start)
    sealed class SpeedWidget : GlyphWidget
    {
        public override string Id { get { return "speedtest"; } }
        public override string Name { get { return "Speed Test"; } }
        public override string Desc { get { return "Download speed and latency, with the last ten results. Connects to speed.cloudflare.com only when you press Start."; } }
        public override string Category { get { return "Information"; } }

        const string Url = "https://speed.cloudflare.com/__down?bytes=";
        volatile bool running; volatile string error; double mbps, ms; List<string> past; // past: "when|mbps|ms"
        public override bool Live { get { return running; } }

        List<string> Past
        {
            get
            {
                if (past != null) return past;
                string[] lines = ReadData("widget-speed.txt");
                var l = (lines ?? new string[0]).Where(x => x.Split('|').Length == 3).Take(10).ToList();
                if (lines != null) past = l;
                return l;
            }
        }
        string LastMbps { get { return Past.Count == 0 ? "" : Past[0].Split('|')[1]; } }
        public override string Sig() { return running ? "run" + (int)mbps : LastMbps; }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x14B8C6), Rgb(0x0A7F9E));
            using (var pen = Round(Color.FromArgb(85, 255, 255, 255), 5)) g.DrawArc(pen, 12, 18, 40, 40, 180, 180);
            double shown; double.TryParse(LastMbps, NumberStyles.Float, CultureInfo.InvariantCulture, out shown);
            if (running) shown = mbps;
            float f = (float)Math.Min(1, Math.Log10(1 + shown) / 3); // 0..1000 Mbps
            if (f > 0.01f) using (var pen = Round(Color.White, 5)) g.DrawArc(pen, 12, 18, 40, 40, 180, 180 * f);
            double a = Math.PI * f;
            Stroke(g, Color.White, 3.5f, P(32, 38), P(32 - (float)Math.Cos(a) * 14, 38 - (float)Math.Sin(a) * 14));
            Label(g, running ? (int)mbps + " Mbps" : LastMbps.Length > 0 ? LastMbps + " Mbps" : "Speed", 9, Color.White, 51);
        }

        static HttpWebRequest Request(int bytes)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(Url + bytes);
            q.UserAgent = "Mozilla/5.0"; q.Timeout = 8000; q.ReadWriteTimeout = 8000;
            q.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            return q;
        }

        void Start()
        {
            if (running) return;
            running = true; error = null; mbps = 0; ms = 0; var history = Past;
            Task.Run(() =>
            {
                try
                {
                    double best = double.MaxValue; var buf = new byte[65536];
                    for (int i = 0; i < 5; i++)
                    {
                        var sw = Stopwatch.StartNew();
                        using (var r = Request(0).GetResponse()) using (var st = r.GetResponseStream()) while (st.Read(buf, 0, buf.Length) > 0) { }
                        best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                    }
                    ms = best;
                    long total = 0; var run = new Stopwatch(); var all = Stopwatch.StartNew();
                    // several transfers until about 8 s have passed (at most 200 MB), so fast lines are measured too
                    for (int i = 0; i < 8 && all.Elapsed.TotalSeconds < 8; i++)
                        using (var r = Request(25000000).GetResponse()) using (var st = r.GetResponseStream())
                        {
                            run.Start();
                            int got;
                            while ((got = st.Read(buf, 0, buf.Length)) > 0 && all.Elapsed.TotalSeconds < 8)
                            {
                                total += got;
                                if (run.Elapsed.TotalSeconds > 0.15) mbps = total * 8 / 1e6 / run.Elapsed.TotalSeconds;
                            }
                            run.Stop();
                        }
                    if (total == 0) throw new IOException("no data");
                    mbps = total * 8 / 1e6 / Math.Max(0.01, run.Elapsed.TotalSeconds);
                    string line = DateTime.Now.ToString("d MMM HH:mm", CultureInfo.InvariantCulture) + "|" + mbps.ToString(mbps < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + "|" + ms.ToString("0", CultureInfo.InvariantCulture);
                    lock (history) { history.Insert(0, line); if (history.Count > 10) history.RemoveRange(10, history.Count - 10); WriteData("widget-speed.txt", history.ToArray()); }
                }
                catch (Exception e) { error = "Test failed. Check the connection."; Program.Log("speed test: " + e.Message); }
                running = false;
            });
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Speed Test") };
            string[] last;
            lock (Past) last = Past.Count == 0 ? null : Past[0].Split('|');
            if (running) l.Add(WidgetRow.Big(mbps.ToString("0.0") + " Mbps", ms > 0 ? "Latency " + ms.ToString("0") + " ms - downloading" : "Measuring latency..."));
            else if (last != null) l.Add(WidgetRow.Big(last[1] + " Mbps", "Latency " + last[2] + " ms - " + last[0]));
            else l.Add(WidgetRow.Line("Not tested yet", ""));
            if (error != null) l.Add(WidgetRow.Line(error, ""));
            l.Add(Lit(WidgetRow.Buttons(B(running ? "Testing..." : "Start", Start)), running));
            lock (Past) foreach (string line in Past.Skip(1).Take(running ? 0 : 6)) { string[] p = line.Split('|'); l.Add(WidgetRow.Line(p[0], p[1] + " Mbps, " + p[2] + " ms")); }
            return l;
        }
    }

    // ===================================================================== Window layouts
    sealed class LayoutWidget : GlyphWidget
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Win32.RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);

        public override string Id { get { return "layouts"; } }
        public override string Name { get { return "Window Layouts"; } }
        public override string Desc { get { return "Snap the front window to halves, thirds or quarters, and save the arrangement of your open windows."; } }
        public override string Category { get { return "Utilities"; } }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0xA78BFA), Rgb(0x6D4BD6));
            using (var p = RR(new RectangleF(11, 14, 42, 36), 4)) using (var pen = new Pen(Color.White, 2.5f)) g.DrawPath(pen, p);
            Box(g, Color.White, 15, 18, 16, 28, 2);
            Color soft = Color.FromArgb(160, 255, 255, 255);
            Box(g, soft, 34, 18, 15, 12.5f, 2); Box(g, soft, 34, 33.5f, 15, 12.5f, 2);
        }

        // A normal app window: visible, not minimized, titled, not a tool window, not cloaked, not MacDock's own.
        static bool IsApp(IntPtr h)
        {
            if (h == IntPtr.Zero || !Native.IsWindowVisible(h) || Native.IsIconic(h) || GetWindowTextLength(h) == 0) return false;
            if ((GetWindowLong(h, -20) & (0x80 | 0x08000000)) != 0) return false;
            int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
            uint pid; Native.GetWindowThreadProcessId(h, out pid);
            return pid != (uint)Process.GetCurrentProcess().Id;
        }
        static List<IntPtr> Windows_() { var l = new List<IntPtr>(); EnumWindows((h, p) => { if (IsApp(h)) l.Add(h); return true; }, IntPtr.Zero); return l; }
        static IntPtr Front() { IntPtr f = Native.GetForegroundWindow(); return IsApp(f) ? f : Windows_().FirstOrDefault(); }

        static Rectangle R(Win32.RECT r) { return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom); }

        // Puts the window's visible frame (without the invisible resize borders) at the target.
        static void Place(IntPtr h, Rectangle t)
        {
            if (Native.IsZoomed(h) || Native.IsIconic(h)) Native.ShowWindow(h, 9);
            Win32.RECT outer, seen; int l = 0, top = 0, r = 0, b = 0;
            if (Native.GetWindowRect(h, out outer) && DwmGetWindowAttribute(h, 9, out seen, Marshal.SizeOf(typeof(Win32.RECT))) == 0)
            { Rectangle o = R(outer), v = R(seen); l = v.Left - o.Left; top = v.Top - o.Top; r = o.Right - v.Right; b = o.Bottom - v.Bottom; }
            const uint flags = 0x0004 | 0x0010 | 0x4000; // no z-order change, no activate, async
            Native.SetWindowPos(h, IntPtr.Zero, t.Left - l, t.Top - top, t.Width + l + r, t.Height + top + b, flags);
        }

        // Fractions of the work area: x, y, width, height.
        static readonly float[][] Cells =
        {
            new[] { 0f, 0, .5f, 1 }, new[] { .5f, 0, .5f, 1 }, new[] { 0f, 0, 1, .5f }, new[] { 0f, .5f, 1, .5f },
            new[] { 0f, 0, 1 / 3f, 1 }, new[] { 1 / 3f, 0, 1 / 3f, 1 }, new[] { 2 / 3f, 0, 1 / 3f, 1 }, new[] { 0f, 0, 2 / 3f, 1 },
            new[] { 0f, 0, .5f, .5f }, new[] { .5f, 0, .5f, .5f }, new[] { 0f, .5f, .5f, .5f }, new[] { .5f, .5f, .5f, .5f }
        };
        static Bitmap[] glyphs;
        static Bitmap Glyph(float[] c)
        {
            var bmp = new Bitmap(64, 64, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = RR(new RectangleF(3, 9, 58, 46), 8)) using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 4)) g.DrawPath(pen, p);
                Box(g, Color.White, 8 + c[0] * 48, 14 + c[1] * 36, c[2] * 48, c[3] * 36, 3);
            }
            return bmp;
        }

        void Snap(float[] c)
        {
            IntPtr h = Front();
            if (h == IntPtr.Zero) return;
            Rectangle a = Screen.FromHandle(h).WorkingArea;
            int x = a.Left + (int)Math.Round(c[0] * a.Width), y = a.Top + (int)Math.Round(c[1] * a.Height);
            Place(h, Rectangle.FromLTRB(x, y, a.Left + (int)Math.Round((c[0] + c[2]) * a.Width), a.Top + (int)Math.Round((c[1] + c[3]) * a.Height)));
        }

        WidgetRow Snaps(int from, int count)
        {
            if (glyphs == null) glyphs = Cells.Select(Glyph).ToArray();
            var r = WidgetRow.Buttons(Enumerable.Range(from, count).Select(i => B("", () => Snap(Cells[i]))).ToArray());
            r.Imgs = glyphs.Skip(from).Take(count).ToList();
            return r;
        }

        static string Exe(IntPtr h)
        {
            try { uint pid; Native.GetWindowThreadProcessId(h, out pid); using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; }
            catch { return null; }
        }

        // widget-layouts.txt: name|exe,x,y,w,h|exe,x,y,w,h
        void SaveLayout()
        {
            var windows = Windows_(); // taken before the name box opens
            var parts = new List<string>();
            foreach (IntPtr h in windows)
            {
                string exe = Exe(h); Win32.RECT v;
                if (exe == null || DwmGetWindowAttribute(h, 9, out v, Marshal.SizeOf(typeof(Win32.RECT))) != 0) continue;
                Rectangle r = R(v);
                parts.Add(exe.Replace(",", "").Replace("|", "") + "," + r.X + "," + r.Y + "," + r.Width + "," + r.Height);
            }
            if (parts.Count == 0) return;
            Dialog(() =>
            {
                string name = RenameBox.Show("My layout", "Save layout (" + parts.Count + " windows)");
                if (name == null || name.Trim().Length == 0) return;
                name = name.Trim().Replace("|", "");
                string[] old = ReadData("widget-layouts.txt");
                if (old == null) return;
                WriteData("widget-layouts.txt", new[] { name + "|" + string.Join("|", parts.ToArray()) }.Concat(old.Where(x => !x.StartsWith(name + "|"))).Take(6).ToArray());
            });
        }

        static void Apply(string line)
        {
            var open = Windows_();
            foreach (string part in line.Split('|').Skip(1))
            {
                string[] p = part.Split(','); int x, y, w, h;
                if (p.Length != 5 || !int.TryParse(p[1], out x) || !int.TryParse(p[2], out y) || !int.TryParse(p[3], out w) || !int.TryParse(p[4], out h)) continue;
                IntPtr win = open.FirstOrDefault(o => string.Equals(Exe(o), p[0], StringComparison.OrdinalIgnoreCase));
                var target = new Rectangle(x, y, w, h);
                if (win == IntPtr.Zero || !Screen.AllScreens.Any(s => s.Bounds.IntersectsWith(target))) continue;
                open.Remove(win); Place(win, target);
            }
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Snap the front window"), Snaps(0, 4), Snaps(4, 4), Snaps(8, 4) };
            l.Add(WidgetRow.Title("Saved layouts"));
            foreach (string each in (ReadData("widget-layouts.txt") ?? new string[0]).Take(6))
            {
                string line = each;
                int n = line.Split('|').Length - 1;
                var r = WidgetRow.Entry(null, Cut(Clean(line.Split('|')[0]), 22), n + " win", () => Apply(line));
                r.Side = "Apply";
                l.Add(r);
            }
            l.Add(WidgetRow.Buttons(B("Save current windows", SaveLayout)));
            return l;
        }
    }

    // ===================================================================== Eye break (20-20-20)
    sealed class EyeWidget : GlyphWidget
    {
        [StructLayout(LayoutKind.Sequential)] struct LastInput { public uint Size, Time; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput i);

        public override string Id { get { return "eyebreak"; } }
        public override string Name { get { return "Eye Break"; } }
        public override string Desc { get { return "20-20-20 reminder: every 20 minutes the tile pulses and counts down 20 seconds. Look at something 20 feet away."; } }
        public override string Category { get { return "Productivity"; } }

        const int Pulsing = 8, Resting = 20;
        int every = 20; bool paused;
        DateTime next = DateTime.MinValue, breakFrom = DateTime.MinValue;

        bool InBreak { get { return breakFrom != DateTime.MinValue; } }
        double Since { get { return (DateTime.UtcNow - breakFrom).TotalSeconds; } }
        int Countdown { get { return Math.Max(0, (int)Math.Ceiling(Pulsing + Resting - Since)); } }
        int Minutes { get { return Math.Max(0, (int)Math.Ceiling((next - DateTime.UtcNow).TotalMinutes)); } }
        public override bool Animating { get { return InBreak; } }
        public override void Removed() { next = breakFrom = DateTime.MinValue; paused = false; }

        static double IdleSeconds()
        {
            var i = new LastInput { Size = 8 };
            return GetLastInputInfo(ref i) ? unchecked((uint)Environment.TickCount - i.Time) / 1000.0 : 0;
        }

        void Reset()
        {
            int saved; if (int.TryParse(SetCfg.Get("widget-eyebreak-minutes"), out saved) && saved >= 1 && saved <= 120) every = saved;
            breakFrom = DateTime.MinValue; next = DateTime.UtcNow.AddMinutes(every);
        }

        public override void Tick()
        {
            if (next == DateTime.MinValue) Reset();
            if (InBreak) { if (Since >= Pulsing + Resting) { AlertSounds.Reminder(); Reset(); } return; }
            if (paused) return;
            if (IdleSeconds() > 180) { Reset(); return; } // away from the PC: that was a break
            if (DateTime.UtcNow >= next) breakFrom = DateTime.UtcNow;
        }

        public override string Sig() { return paused + "|" + (InBreak ? "b" + Countdown : Minutes.ToString()); }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x5EE0B0), Rgb(0x1FB184));
            if (InBreak && Since < Pulsing && !Motion.Reduced)
            {
                float k = (float)((Environment.TickCount % 1600) / 1600.0);
                using (var pen = new Pen(Color.FromArgb((int)(200 * (1 - k)), 255, 255, 255), 3)) g.DrawEllipse(pen, 32 - 10 - 22 * k, 28 - 10 - 22 * k, 20 + 44 * k, 20 + 44 * k);
            }
            using (var eye = new GraphicsPath())
            {
                eye.AddBezier(9, 28, 19, 13, 45, 13, 55, 28); eye.AddBezier(55, 28, 45, 43, 19, 43, 9, 28); eye.CloseFigure();
                using (var b = new SolidBrush(Color.White)) g.FillPath(b, eye);
            }
            Dot(g, Rgb(0x1FB184), 32, 28, 8); Dot(g, Rgb(0x0B5E45), 32, 28, 3.6f);
            Label(g, InBreak ? Math.Min(Resting, Countdown) + " s" : paused ? "Paused" : next == DateTime.MinValue ? every + " min" : Minutes + " min", 8.5f, Color.White, 52);
        }

        public override List<WidgetRow> Rows()
        {
            if (next == DateTime.MinValue) Reset();
            var l = new List<WidgetRow> { WidgetRow.Title("Eye Break") };
            if (InBreak)
            {
                l.Add(WidgetRow.Big(Math.Min(Resting, Countdown) + " s", "Look at something 20 feet away"));
                l.Add(WidgetRow.Buttons(B("Skip", () => { Reset(); Widgets.Refresh(); })));
                return l;
            }
            l.Add(WidgetRow.Line("Next break", paused ? "Paused" : "in " + Minutes + " min"));
            l.Add(WidgetRow.Buttons(B(paused ? "Resume" : "Pause", () => { paused = !paused; if (!paused) Reset(); }),
                B("Break now", () => { paused = false; breakFrom = DateTime.UtcNow; Widgets.Refresh(); })));
            var r = WidgetRow.Buttons(new[] { 20, 30, 45 }.Select(m => B("Every " + m, () => { every = m; SetCfg.Set("widget-eyebreak-minutes", m.ToString(), false); Reset(); })).ToArray());
            r.BtnOn = new List<bool> { every == 20, every == 30, every == 45 };
            l.Add(r);
            return l;
        }
    }
}
