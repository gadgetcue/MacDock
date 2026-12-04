// What each desktop widget shows, in 96-dpi units (small 164x164, medium 344x164, large 344x344), using the data
// MacDock already collects. Nothing here goes online except the weather, and only when weather is turned on.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace MacDock
{
    sealed partial class IslandForm
    {
        // A reminder ticked on a desktop widget: the island card redraws too.
        public static void DeskRemindersChanged() { if (live != null && !live.IsDisposed) live.RemindersRepaint(); }
    }

    static partial class DeskArt
    {

        // id, name, description
        public static readonly string[][] Types =
        {
            new[] { "clock", "Clock", "An analog clock." },
            new[] { "digital", "Digital Clock", "The time in large digits." },
            new[] { "calendar", "Calendar", "This month at a glance." },
            new[] { "agenda", "Up Next", "Your coming events." },
            new[] { "weather", "Weather", "Conditions and forecast for your place." },
            new[] { "reminders", "Reminders", "Your list; click a circle to tick one off." },
            new[] { "notes", "Notes", "Your Quick Note; click to open it." },
            new[] { "battery", "Battery", "This PC and its Bluetooth devices." },
            new[] { "music", "Music", "What is playing, with controls." },
            new[] { "system", "System", "Processor, memory and network." },
            new[] { "sensors", "Sensors", "Temperatures, load and a graph; choose what it shows." },
            new[] { "worldclock", "World Clock", "The time in your cities." },
            new[] { "calculator", "Calculator", "Click the keys; open it to type." },
            new[] { "screentime", "Screen Time", "How long apps were in front, counted on this PC." },
            new[] { "shortcuts", "Shortcuts", "Your pinned apps, one click away." },
            new[] { "activity", "Activity", "Rings: screen time, active hours, reminders." },
            new[] { "photos", "Photos", "A slideshow of a folder." },
            new[] { "stickies", "Stickies", "A coloured note on the desktop." },
            new[] { "timer", "Timer", "Timer and stopwatch." },
            new[] { "netdisk", "Network, Disk", "Speeds and free space." },
            new[] { "pcmanager", "PC Manager", "Memory, storage and cleanup." },
            new[] { "activitymon", "Activity Monitor", "CPU, memory, network and disk." },
            new[] { "quicklook", "Quick Look", "Click a recent file to preview it." },
            new[] { "switches", "Quick Switches", "Wi-Fi, Bluetooth and Focus." },
            new[] { "actions", "Quick Actions", "Note, screenshot, recording, Siri, timers and reminders." },
            new[] { "islandcard", "Island Card", "Any Dynamic Island card, drawn by the Island itself." },
            new[] { "podcasts", "Podcasts", "What is playing, with skip back and ahead." },
            new[] { "news", "News", "Headlines for your region. Off until you turn it on." },
            new[] { "browser", "Favourites", "Your Edge or Chrome bookmarks." },
            new[] { "tips", "Tips", "A new tip for MacDock and Windows." },
            new[] { "journal", "Journal", "One note a day." },
            new[] { "contacts", "Contacts", "Your favourites, with call and mail." },
            new[] { "maps", "Maps", "Saved places and searches." },
            new[] { "books", "Books", "Your epub and pdf folder, with progress." },
            new[] { "tv", "TV", "A watchlist." },
            new[] { "findmy", "Find My", "This PC and its battery." },
            new[] { "home", "Home", "Links to smart-home pages." },
            new[] { "mail", "Mail", "Opens your mail app." },
            new[] { "phone", "Phone", "Opens Phone Link for calls and messages." },
            new[] { "games", "Game Center", "Opens Xbox or Steam." },
            new[] { "applemusic", "Apple Music", "Album art, progress and controls for what is playing." },
            new[] { "stocks", "Stocks", "Prices from the internet. Off until you turn it on." },
            new[] { "gold", "Gold Rate", "24K and 22K per 10 g. Off until you turn it on." },
            new[] { "cricket", "Cricket", "Live and recent scores. Off until you turn it on." },
            new[] { "funds", "Mutual Funds", "Your funds and totals; live NAV is off until asked." },
        };

        public static bool Known(string type) { return Array.Exists(Types, t => t[0] == type); }

        static readonly Color Red = Color.FromArgb(255, 69, 58), Orange = Color.FromArgb(255, 159, 10), Green = Color.FromArgb(48, 209, 88),
            Blue = Color.FromArgb(10, 132, 255), Yellow = Color.FromArgb(255, 214, 10), Purple = Color.FromArgb(191, 90, 242);

        static int batteryAt = -100000;

        // Once a second: keeps the data of the widgets that are on the desktop current.
        public static void Feed(List<DeskWindow> windows, int second)
        {
            bool system = false, battery = false;
            foreach (DeskWindow w in windows)
            {
                string t = w.Item.Face().Type;
                if (t == "weather") WeatherFeed.Ensure();
                else if (t == "agenda") CalendarFeed.Ensure();
                else if (t == "system") system = true;
                else if (t == "battery") battery = true;
                else if (t == "sensors") Sensors.Ensure(string.IsNullOrEmpty(w.Item.Face().Data) ? Sensors.Defaults : w.Item.Face().Data);
            }
            foreach (DeskWindow w in windows) FeedMore(w.Item.Face().Type, second);
            if (system && second % 2 == 0) { SystemInfo.UpdateFast(); SystemInfo.UpdateExtra(SystemInfo.DiskPct == 0 || second % 60 == 0, true, false); }
            if (battery && second % 5 == 0) SystemInfo.UpdateFast();
            if (battery && unchecked(Environment.TickCount - batteryAt) > 60000)
            {
                batteryAt = Environment.TickCount;
                ThreadPool.QueueUserWorkItem(o => { try { BatteryWatch.Poll(); } catch (Exception e) { Program.Log(e); } });
            }
        }

        // Changes when the widget has to be drawn again.
        public static string Signature(DeskItem i)
        {
            if (CardsFor(i) != null) return "look" + i.Data + (DateTime.Now.Ticks / (2 * TimeSpan.TicksPerSecond));
            DateTime now = DateTime.Now;
            string minute = now.ToString("yyyyMMddHHmm");
            switch (i.Type)
            {
                case "clock": return now.ToString("HHmmss");
                case "weather": WxData d = WeatherFeed.NetOn ? WeatherFeed.Data : null; return minute + (d == null ? WeatherFeed.Status : d.Fetched.Ticks + d.Place) + WeatherFeed.Fahrenheit;
                case "reminders":
                    var b = new System.Text.StringBuilder(minute);
                    foreach (IslandNote n in IslandNotes.Listed()) b.Append(n.Text).Append(n.Done).Append(n.Due.Ticks);
                    return b.ToString();
                case "notes": return DateTime.Today.Day + string.Join("|", QuickNotes.All.ConvertAll(n => n.Id + n.Modified.Ticks).ToArray());
                case "battery":
                    var s = new System.Text.StringBuilder().Append(SystemInfo.BatteryPercent).Append(SystemInfo.OnAc).Append(SystemInfo.Saver);
                    foreach (DeviceBattery v in BatteryWatch.Devices) s.Append(v.Name).Append(v.Percent);
                    return s.ToString();
                case "music": MediaInfo m = MacDock.Feed.Media; return m == null ? "" : m.Title + m.Artist + m.Playing + (m.Art == null ? 0 : m.Art.GetHashCode());
                case "sensors": return SensorSignature(i);
                case "system": return "" + SystemInfo.Cpu + " " + SystemInfo.Ram + " " + SystemInfo.NetDownBps + " " + SystemInfo.NetUpBps + " " + SystemInfo.DiskPct;
                case "agenda": var a = new System.Text.StringBuilder(minute); foreach (CalEvent e in Coming()) a.Append(e.Title).Append(e.Start.Ticks); return a.ToString();
                default: return SignatureMore(i, minute);
            }
        }

        public static void Draw(Graphics g, DeskItem item, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            onTile = true;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            bool sky = item.Type == "weather" && WeatherFeed.NetOn && WeatherFeed.Data != null;
            using (GraphicsPath p = Layered.RoundedRect(r, Radius))
            {
                Glass(g, p, r);
                if (sky && !(Styles.ClearWidgets && LiveBlur.On)) WxArt.FillSky(g, p, r, WeatherFeed.Data, LiveBlur.On ? 200 : 255);
            }
            Rim(g, r, Radius);
            int size = item.Size;
            if (IslandDrawn(g, item, r, hits)) return;
            switch (item.Type)
            {
                case "clock": Analog(g, r, size); break;
                case "digital": Digital(g, r, size); break;
                case "calendar": Month(g, r, size); break;
                case "agenda": Agenda(g, r, size); break;
                case "weather": Weather(g, r, size); break;
                case "reminders": Reminders(g, r, size, hits); break;
                case "notes": Notes(g, r, size, hits); break;
                case "battery": Battery(g, r, size); break;
                case "music": Music(g, r, size, hits); break;
                case "system": SystemStats(g, r, size); break;
                case "sensors": SensorTile(g, item, r, size); break;
                default: DrawMore(g, item, r, hits); break;
            }
        }

        static void T(Graphics g, string t, float px, bool bold, Color c, float x, float y, float w, float h, StringAlignment align = StringAlignment.Near)
        {
            WxArt.Text(g, t, px, bold, c, x, y, w, h, align);
        }

        static void Fill(Graphics g, Color c, RectangleF r, float radius)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, radius))
            using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        static void Dot(Graphics g, Color c, float cx, float cy, float rad)
        {
            using (var b = new SolidBrush(c)) g.FillEllipse(b, cx - rad, cy - rad, rad * 2, rad * 2);
        }

        // ---------- clocks ----------

        static void Face(Graphics g, float cx, float cy, float rad, bool numbers)
        {
            DateTime now = DateTime.Now;
            Dot(g, Color.FromArgb(40, 255, 255, 255), cx, cy, rad);
            for (int i = 0; i < 60; i++)
            {
                double a = i * Math.PI / 30;
                float len = i % 5 == 0 ? rad * 0.075f : rad * 0.035f;
                if (numbers && i % 5 == 0) continue;
                using (var pen = new Pen(i % 5 == 0 ? Ink : Dim, i % 5 == 0 ? 1.8f : 0.8f))
                    g.DrawLine(pen, cx + (float)Math.Sin(a) * (rad - 4), cy - (float)Math.Cos(a) * (rad - 4), cx + (float)Math.Sin(a) * (rad - 4 - len), cy - (float)Math.Cos(a) * (rad - 4 - len));
            }
            if (numbers)
                for (int n = 1; n <= 12; n++)
                {
                    double a = n * Math.PI / 6;
                    T(g, n.ToString(), rad * 0.17f, true, Ink, cx + (float)Math.Sin(a) * rad * 0.77f - rad * 0.16f, cy - (float)Math.Cos(a) * rad * 0.77f - rad * 0.12f, rad * 0.32f, rad * 0.24f, StringAlignment.Center);
                }
            Hand(g, cx, cy, (now.Hour % 12 + now.Minute / 60.0) * Math.PI / 6, rad * 0.5f, rad * 0.065f, Ink);
            Hand(g, cx, cy, (now.Minute + now.Second / 60.0) * Math.PI / 30, rad * 0.78f, rad * 0.045f, Ink);
            Hand(g, cx, cy, now.Second * Math.PI / 30, rad * 0.84f, Math.Max(1, rad * 0.018f), Orange);
            Dot(g, Orange, cx, cy, rad * 0.04f);
        }

        static void Hand(Graphics g, float cx, float cy, double a, float len, float width, Color c)
        {
            using (var pen = new Pen(c, width) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(pen, cx - (float)Math.Sin(a) * len * 0.1f, cy + (float)Math.Cos(a) * len * 0.1f, cx + (float)Math.Sin(a) * len, cy - (float)Math.Cos(a) * len);
        }

        static void Analog(Graphics g, RectangleF r, int size)
        {
            DateTime now = DateTime.Now;
            if (size == 1)
            {
                Face(g, 82, 82, 68, true);
                T(g, now.ToString("dddd"), 15, true, Orange, 172, 46, 156, 20);
                T(g, now.ToString("d MMMM"), 24, true, Ink, 172, 68, 160, 30);
                T(g, TimeZoneInfo.Local.IsDaylightSavingTime(now) ? "Local, summer time" : "Local time", 12, false, Dim, 172, 100, 156, 18);
            }
            else Face(g, r.Width / 2, r.Height / 2, r.Width / 2 - 14, true);
        }

        static void Digital(Graphics g, RectangleF r, int size)
        {
            DateTime now = DateTime.Now;
            bool h24 = WeatherFeed.Hours24;
            string time = now.ToString(h24 ? "HH:mm" : "h:mm", CultureInfo.InvariantCulture), half = h24 ? "" : now.ToString("tt", CultureInfo.InvariantCulture);
            float mid = r.Height / 2, px = size == 0 ? 46 : size == 1 ? 78 : 96;
            T(g, now.ToString(size == 0 ? "ddd d MMM" : "dddd, d MMMM"), size == 0 ? 13 : 16, true, Orange, 8, mid - px * 0.62f - 22, r.Width - 16, 22, StringAlignment.Center);
            T(g, time, px, true, Ink, 0, mid - px * 0.62f + 2, r.Width, px * 1.2f, StringAlignment.Center);
            T(g, half, size == 0 ? 13 : 16, true, Dim, 8, mid + px * 0.6f + 4, r.Width - 16, 20, StringAlignment.Center);
        }

        // ---------- calendar ----------

        static void Grid(Graphics g, float x, float y, float w, float h)
        {
            DateTime today = DateTime.Today, first = new DateTime(today.Year, today.Month, 1);
            DayOfWeek start = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            int lead = ((int)first.DayOfWeek - (int)start + 7) % 7, days = DateTime.DaysInMonth(today.Year, today.Month);
            int rows = (lead + days + 6) / 7;
            float cw = w / 7, rh = h / (rows + 1), px = Math.Min(14, Math.Min(rh * 0.68f, cw * 0.5f));
            for (int i = 0; i < 7; i++)
                T(g, CultureInfo.CurrentCulture.DateTimeFormat.ShortestDayNames[((int)start + i) % 7].Substring(0, 1), px * 0.92f, true, Dim, x + i * cw - 3, y, cw + 6, rh, StringAlignment.Center);
            for (int d = 1; d <= days; d++)
            {
                int k = lead + d - 1;
                float cx = x + (k % 7) * cw, cy = y + (k / 7 + 1) * rh;
                if (d == today.Day) Dot(g, Red, cx + cw / 2, cy + rh / 2, Math.Min(cw, rh) / 2 + 1);
                bool weekend = new DateTime(today.Year, today.Month, d).DayOfWeek == DayOfWeek.Saturday || new DateTime(today.Year, today.Month, d).DayOfWeek == DayOfWeek.Sunday;
                T(g, d.ToString(), px, d == today.Day, d == today.Day ? Color.White : weekend ? Dim : Ink, cx - 4, cy, cw + 8, rh, StringAlignment.Center);
            }
        }

        static void Month(Graphics g, RectangleF r, int size)
        {
            DateTime today = DateTime.Today;
            if (size == 1)
            {
                T(g, today.ToString("dddd").ToUpper(), 13, true, Red, 18, 26, 130, 18);
                T(g, today.Day.ToString(), 58, false, Ink, 14, 46, 130, 70);
                T(g, today.ToString("MMMM yyyy"), 13, false, Dim, 18, 120, 130, 18);
                Grid(g, 164, 14, 166, 136);
                return;
            }
            float pad = size == 0 ? 12 : 20;
            T(g, today.ToString(size == 0 ? "MMMM" : "MMMM yyyy").ToUpper(), size == 0 ? 12 : 18, true, Red, pad + 2, pad - 2, r.Width - pad * 2, size == 0 ? 18 : 26);
            float top = pad + (size == 0 ? 20 : 40);
            Grid(g, pad, top, r.Width - pad * 2, r.Height - top - pad + 4);
        }

        static List<CalEvent> Coming()
        {
            DateTime now = DateTime.Now, to = DateTime.Today.AddDays(14);
            var l = new List<CalEvent>(CalendarFeed.Range(now, to));
            foreach (CalEvent e in LocalEvents.Range(now, to, true))
                if (!l.Exists(x => x.LocalId == e.LocalId && x.Start == e.Start)) l.Add(e);
            l.RemoveAll(e => e.End <= now);
            l.Sort((a, b) => a.Start.CompareTo(b.Start));
            return l;
        }

        static string Day(DateTime d)
        {
            return d.Date <= DateTime.Today ? "Today" : d.Date == DateTime.Today.AddDays(1) ? "Tomorrow" : d.ToString("ddd d MMM");
        }

        static void Agenda(Graphics g, RectangleF r, int size)
        {
            DateTime today = DateTime.Today;
            List<CalEvent> l = Coming();
            Header(g, today.ToString(size == 0 ? "ddd d" : "dddd d MMMM").ToUpper(), Red, r.Width);
            if (l.Count == 0) { Empty(g, r, "No coming events"); return; }
            float y = 36;
            int fit = (int)((r.Height - y - 6) / 38), most = Math.Min(fit, l.Count);
            for (int i = 0; i < most; i++, y += 38)
            {
                CalEvent e = l[i];
                Fill(g, LocalEvents.Colours[Math.Max(0, e.Colour) % LocalEvents.Colours.Length], new RectangleF(16, y + 3, 4, 29), 2);
                T(g, e.Title, 13, true, Ink, 26, y, r.Width - 40, 18);
                T(g, Day(e.Start) + (e.AllDay ? "" : ", " + WeatherFeed.Clock(e.Start)), 11.5f, false, Dim, 26, y + 18, r.Width - 40, 16);
            }
        }

        // ---------- weather ----------

        static string Deg(double c) { return WeatherFeed.Deg(c) + "°"; }

        static void Weather(Graphics g, RectangleF r, int size)
        {
            WxData d = WeatherFeed.NetOn ? WeatherFeed.Data : null;
            if (d == null || d.DMax.Length == 0)
            {
                WxArt.Icon(g, 2, true, r.Width / 2, r.Height / 2 - 26, 1.6f, 255);
                T(g, "Weather", 15, true, Ink, 8, r.Height / 2 + 4, r.Width - 16, 20, StringAlignment.Center);
                T(g, WeatherFeed.Status, 11.5f, false, Dim, 8, r.Height / 2 + 26, r.Width - 16, 18, StringAlignment.Center);
                return;
            }
            Color white = Color.White, soft = Color.FromArgb(200, 255, 255, 255);
            string range = "H:" + Deg(d.DMax[0]) + "  L:" + Deg(d.DMin[0]);
            if (size == 0)
            {
                T(g, d.Place, 14, true, white, 16, 12, 132, 20);
                T(g, Deg(d.Temp), 44, false, white, 14, 32, 134, 52);
                WxArt.Icon(g, d.Code, d.Day, 28, 101, 0.9f, 255);
                T(g, WxArt.Condition(d.Code), 12, true, white, 16, 114, 136, 17);
                T(g, range, 12, false, soft, 16, 132, 136, 17);
                return;
            }
            T(g, d.Place, 15, true, white, 18, 12, 190, 20);
            T(g, Deg(d.Temp), 40, false, white, 16, 31, 130, 46);
            WxArt.Icon(g, d.Code, d.Day, r.Width - 34, 28, 1.0f, 255);
            T(g, WxArt.Condition(d.Code), 12, true, white, 150, 42, r.Width - 168, 17, StringAlignment.Far);
            T(g, range, 12, false, soft, 150, 60, r.Width - 168, 17, StringAlignment.Far);
            DateTime now = DateTime.UtcNow.AddSeconds(d.Offset);
            int first = 0;
            while (first + 1 < d.HTime.Length && WeatherFeed.At(d.HTime[first + 1]) <= now) first++;
            int n = Math.Min(6, d.HTime.Length - first);
            float w = (r.Width - 24) / 6;
            for (int i = 0; i < n; i++)
            {
                int k = first + i;
                float x = 12 + i * w;
                T(g, i == 0 ? "Now" : WeatherFeed.Hour(WeatherFeed.At(d.HTime[k])), 11, true, soft, x - 4, 88, w + 8, 15, StringAlignment.Center);
                WxArt.Icon(g, d.HCode[k], d.HDay[k] > 0, x + w / 2, 118, 0.85f, 255);
                T(g, Deg(d.HTemp[k]), 13, true, white, x, 134, w, 18, StringAlignment.Center);
            }
            if (size != 2) return;
            using (var pen = new Pen(Color.FromArgb(60, 255, 255, 255))) g.DrawLine(pen, 18, 164, r.Width - 18, 164);
            int days = Math.Min(5, Math.Min(d.DTime.Length, d.DMax.Length));
            for (int i = 0; i < days; i++)
            {
                float y = 172 + i * 32;
                T(g, i == 0 ? "Today" : WeatherFeed.At(d.DTime[i]).ToString("ddd"), 13, true, white, 18, y, 70, 30);
                WxArt.Icon(g, d.DCode[i], true, 116, y + 15, 0.85f, 255);
                T(g, Deg(d.DMin[i]), 13, false, soft, 170, y, 52, 30, StringAlignment.Far);
                Fill(g, Color.FromArgb(70, 255, 255, 255), new RectangleF(232, y + 13, 48, 4), 2);
                double lo = double.MaxValue, hi = double.MinValue;
                for (int k = 0; k < days; k++) { lo = Math.Min(lo, d.DMin[k]); hi = Math.Max(hi, d.DMax[k]); }
                double span = Math.Max(1, hi - lo);
                Fill(g, Orange, new RectangleF(232 + (float)((d.DMin[i] - lo) / span * 48), y + 13, Math.Max(4, (float)((d.DMax[i] - d.DMin[i]) / span * 48)), 4), 2);
                T(g, Deg(d.DMax[i]), 13, true, white, 284, y, 42, 30, StringAlignment.Far);
            }
        }

        // ---------- battery ----------

        static void Ring(Graphics g, float cx, float cy, float rad, int percent, Color c, string center)
        {
            HubArt.Ring(g, new RectangleF(cx - rad, cy - rad, rad * 2, rad * 2), rad * 0.2f, c, Math.Max(0, percent) / 100.0, 255);
            T(g, center, rad * 0.48f, true, Ink, cx - rad, cy - rad * 0.4f, rad * 2, rad * 0.8f, StringAlignment.Center);
        }

        static Color Level(int p) { return p <= 20 ? Red : Green; }

        // ---------- music ----------

        static void Music(Graphics g, RectangleF r, int size, List<KeyValuePair<RectangleF, Action>> hits)
        {
            MediaInfo m = MacDock.Feed.Media;
            RectangleF art = size == 0 ? new RectangleF(14, 14, 68, 68) : size == 1 ? new RectangleF(16, 16, 132, 132) : new RectangleF(72, 18, 200, 200);
            bool drawn = false;
            if (m != null && m.Art != null)
                try
                {
                    using (GraphicsPath p = Layered.RoundedRect(art, 12))
                    using (var brush = new TextureBrush(m.Art, WrapMode.TileFlipXY, new RectangleF(0, 0, m.Art.Width, m.Art.Height)))
                    {
                        brush.TranslateTransform(art.X, art.Y);
                        brush.ScaleTransform(art.Width / m.Art.Width, art.Height / m.Art.Height);
                        g.FillPath(brush, p);
                        drawn = true;
                    }
                }
                catch { } // the picture can be replaced while it is read
            if (!drawn)
            {
                Fill(g, Faint, art, 12);
                float cx = art.X + art.Width / 2, cy = art.Y + art.Height / 2, k = art.Width / 68f;
                Dot(g, Dim, cx - 9 * k, cy + 11 * k, 6 * k);
                using (var pen = new Pen(Dim, 3 * k)) { g.DrawLine(pen, cx - 4.5f * k, cy + 11 * k, cx - 4.5f * k, cy - 15 * k); g.DrawLine(pen, cx - 4.5f * k, cy - 15 * k, cx + 12 * k, cy - 11 * k); }
            }
            string title = m == null ? "Not playing" : m.Title, artist = m == null ? "" : m.Artist;
            if (m != null && !DeskExpand.Enabled) OpenOn(hits, art, size == 0 ? new RectangleF(14, 88, 138, 33) : size == 1 ? new RectangleF(162, 24, 170, 42) : new RectangleF(18, 230, 308, 41)); // nothing to expand into
            bool playing = m != null && m.Playing;
            if (size == 0)
            {
                T(g, title, 13, true, Ink, 14, 88, 138, 18);
                T(g, artist, 11.5f, false, Dim, 14, 105, 138, 16);
                Transport(g, 82, 141, 0.8f, 42, playing, hits);
            }
            else if (size == 1)
            {
                T(g, title, 15, true, Ink, 162, 24, 170, 22);
                T(g, artist, 12.5f, false, Dim, 162, 48, 170, 18);
                Transport(g, 245, 114, 1, 52, playing, hits);
            }
            else
            {
                T(g, title, 16, true, Ink, 18, 230, 308, 22, StringAlignment.Center);
                T(g, artist, 13, false, Dim, 18, 253, 308, 18, StringAlignment.Center);
                Transport(g, 172, 306, 1.15f, 72, playing, hits);
            }
        }

        // Cover and title bring up the playing app: large view, or the tile when expanding is off.
        static void OpenOn(List<KeyValuePair<RectangleF, Action>> hits, RectangleF art, RectangleF title)
        {
            hits.Add(new KeyValuePair<RectangleF, Action>(art, MediaFeed.OpenPlaying));
            hits.Add(new KeyValuePair<RectangleF, Action>(title, MediaFeed.OpenPlaying));
        }

        static void Transport(Graphics g, float cx, float cy, float k, float apart, bool playing, List<KeyValuePair<RectangleF, Action>> hits)
        {
            using (var b = new SolidBrush(Ink))
            {
                if (playing) { g.FillRectangle(b, cx - 7 * k, cy - 9 * k, 5 * k, 18 * k); g.FillRectangle(b, cx + 2 * k, cy - 9 * k, 5 * k, 18 * k); }
                else g.FillPolygon(b, new[] { new PointF(cx - 6 * k, cy - 10 * k), new PointF(cx + 10 * k, cy), new PointF(cx - 6 * k, cy + 10 * k) });
                foreach (int dir in new[] { -1, 1 })
                {
                    float x = cx + dir * apart;
                    for (int i = 0; i < 2; i++)
                    {
                        float at = x + dir * (i * 8 - 8) * k;
                        g.FillPolygon(b, new[] { new PointF(at, cy - 6.5f * k), new PointF(at + dir * 8 * k, cy), new PointF(at, cy + 6.5f * k) });
                    }
                }
            }
            Action[] act = { () => MediaFeed.Previous(), () => MediaFeed.TogglePlayPause(), () => MediaFeed.Next() };
            for (int i = 0; i < 3; i++)
            {
                Action a = act[i];
                hits.Add(new KeyValuePair<RectangleF, Action>(new RectangleF(cx + (i - 1) * apart - 19, cy - 17, 38, 34), () => Task.Run(a)));
            }
        }

        // ---------- system ----------

        static void SystemStats(Graphics g, RectangleF r, int size)
        {
            string down = SystemInfo.Speed(SystemInfo.NetDownBps), up = SystemInfo.Speed(SystemInfo.NetUpBps);
            if (size == 0)
            {
                Ring(g, 45, 52, 28, SystemInfo.Cpu, Blue, SystemInfo.Cpu + "%");
                Ring(g, 119, 52, 28, SystemInfo.Ram, Purple, SystemInfo.Ram + "%");
                T(g, "CPU", 11, true, Dim, 15, 88, 60, 16, StringAlignment.Center);
                T(g, "Memory", 11, true, Dim, 89, 88, 60, 16, StringAlignment.Center);
                T(g, "↓ " + down, 12, false, Ink, 14, 114, 140, 17, StringAlignment.Center);
                T(g, "↑ " + up, 12, false, Dim, 14, 134, 140, 17, StringAlignment.Center);
                return;
            }
            Ring(g, 64, 66, 40, SystemInfo.Cpu, Blue, SystemInfo.Cpu + "%");
            Ring(g, 172, 66, 40, SystemInfo.Ram, Purple, SystemInfo.Ram + "%");
            Ring(g, 280, 66, 40, SystemInfo.DiskPct, Green, SystemInfo.DiskPct + "%");
            string[] names = { "CPU", "Memory", "Disk" };
            for (int i = 0; i < 3; i++) T(g, names[i], 12, true, Dim, 24 + i * 108, 114, 80, 18, StringAlignment.Center);
            if (size == 1) { T(g, "↓ " + down + "     ↑ " + up, 11.5f, false, Ink, 14, 136, 316, 17, StringAlignment.Center); return; }
            string[] rows = { "Download", "Upload", "Running for" };
            TimeSpan up2 = TimeSpan.FromMilliseconds((uint)Environment.TickCount);
            string[] values = { down, up, (up2.Days > 0 ? up2.Days + " d " : "") + up2.Hours + " h " + up2.Minutes + " min" };
            for (int i = 0; i < rows.Length; i++)
            {
                float y = 166 + i * 52;
                Fill(g, Faint, new RectangleF(18, y, 308, 42), 12);
                T(g, rows[i], 13, false, Dim, 32, y, 130, 42);
                T(g, values[i], 15, true, Ink, 150, y, 162, 42, StringAlignment.Far);
            }
        }
    }
}
