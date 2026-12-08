// Dock widgets, stage 2 batch 4. Only Air Quality, Crypto and News go online (keyless, cached, on a worker, only while
// switched on). Written for C# 5.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

namespace MacDock
{
    // A cached web answer: fetched on a worker, kept for "minutes", retried after 2 minutes when it fails.
    sealed class WebCache<T> where T : class
    {
        public volatile T Value;
        public volatile bool Failed, Busy;
        string key; DateTime next = DateTime.MinValue;

        public void Want(string wantKey, int minutes, Func<T> fetch)
        {
            if (Busy || !NetCfg.Allowed) return;
            if (wantKey != key) { key = wantKey; next = DateTime.MinValue; Value = null; Failed = false; }
            if (DateTime.UtcNow < next) return;
            Busy = true; next = DateTime.UtcNow.AddMinutes(minutes);
            ThreadPool.QueueUserWorkItem(o =>
            {
                try { Value = fetch(); Failed = false; }
                catch (Exception e) { Program.Log(e); Failed = true; next = DateTime.UtcNow.AddMinutes(2); }
                Busy = false;
            });
        }
    }

    static class Web
    {
        public static byte[] Get(string url)
        {
            return Http.GetBytes(url, HttpWhy.Background, 15000, 3 * 1024 * 1024);
        }

        public static Dictionary<string, object> Json(string url)
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Get(url)));
        }

        public static void Open(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https")) return;
            Widgets.ClosePopover();
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch (Exception e) { Program.Log(e); }
        }
    }

    // The place the Island weather already looked up.
    static class Place
    {
        public static Weather Current { get { return WeatherFeed.Location; } }
    }

    // ===================================================================== Sun and Moon (computed here)
    sealed class SunWidget : TextWidget
    {
        public override string Id { get { return "sunmoon"; } }
        public override string Name { get { return "Sun and Moon"; } }
        public override string Desc { get { return "Sunrise, sunset, day length and moon phase for the Island weather's city."; } }
        public override string Category { get { return "Information"; } }

        public override void Tick() { if (SetCfg.GetBool("island-weather", true)) WeatherFeed.Ensure(); }

        // Sunrise equation. False when the sun does not rise or set that day.
        static bool Sun(DateTime day, double lat, double lon, out DateTime rise, out DateTime set)
        {
            rise = set = day;
            const double Rad = Math.PI / 180;
            double n = Math.Round((new DateTime(day.Year, day.Month, day.Day, 12, 0, 0, DateTimeKind.Utc) - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays);
            double j = n - lon / 360;
            double m = (357.5291 + 0.98560028 * j) % 360;
            double c = 1.9148 * Math.Sin(m * Rad) + 0.02 * Math.Sin(2 * m * Rad) + 0.0003 * Math.Sin(3 * m * Rad);
            double l = (m + c + 282.9372) % 360;
            double noon = j + 0.0053 * Math.Sin(m * Rad) - 0.0069 * Math.Sin(2 * l * Rad);
            double dec = Math.Asin(Math.Sin(l * Rad) * Math.Sin(23.4397 * Rad));
            double cos = (Math.Sin(-0.833 * Rad) - Math.Sin(lat * Rad) * Math.Sin(dec)) / (Math.Cos(lat * Rad) * Math.Cos(dec));
            if (cos < -1 || cos > 1) return false;
            double h = Math.Acos(cos) / Rad / 360;
            var epoch = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            rise = epoch.AddDays(noon - h).ToLocalTime(); set = epoch.AddDays(noon + h).ToLocalTime();
            return true;
        }

        static double MoonAge { get { double d = (DateTime.UtcNow - new DateTime(2000, 1, 6, 18, 14, 0, DateTimeKind.Utc)).TotalDays % 29.530588853; return d / 29.530588853; } }
        static string MoonName(double p)
        {
            string[] n = { "New moon", "Waxing crescent", "First quarter", "Waxing gibbous", "Full moon", "Waning gibbous", "Last quarter", "Waning crescent" };
            return n[(int)Math.Floor(p * 8 + 0.5) % 8];
        }

        public override string Sig() { return ((int)(MoonAge * 60)).ToString(); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(40, 46, 90), Color.FromArgb(14, 16, 40));
            double p = MoonAge;
            float r = s * 0.28f, c = s / 2f;
            using (var b = new SolidBrush(Color.FromArgb(70, 74, 100))) g.FillEllipse(b, c - r, c - r, 2 * r, 2 * r);
            // lit part, drawn one scan line at a time (northern hemisphere view: waxing is lit on the right)
            using (var b = new SolidBrush(Color.FromArgb(245, 240, 215)))
                for (float y = -r; y <= r; y += 1)
                {
                    float x = (float)Math.Sqrt(Math.Max(0, r * r - y * y)), t = x * (float)Math.Cos(2 * Math.PI * p);
                    float a = p < 0.5 ? t : -x, z = p < 0.5 ? x : -t;
                    if (z > a) g.FillRectangle(b, c + a, c + y, z - a, 1.4f);
                }
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Sun and Moon") };
            Weather w = Place.Current;
            if (w == null)
            {
                l.Add(WidgetRow.Line("No location yet", ""));
                if (!NetCfg.Allowed) l.Add(WidgetRow.Line(NetCfg.Blocked, ""));
                else
                {
                    l.Add(WidgetRow.Line("Turn on Island weather", ""));
                    l.Add(WidgetRow.Line("or the Weather widget once.", ""));
                }
            }
            else
            {
                l.Add(WidgetRow.Line("Place", Clean(w.City)));
                DateTime rise, set;
                if (Sun(DateTime.Today, w.Lat, w.Lon, out rise, out set))
                {
                    TimeSpan len = set - rise;
                    l.Add(WidgetRow.Line("Sunrise", rise.ToString("t", CultureInfo.CurrentCulture)));
                    l.Add(WidgetRow.Line("Sunset", set.ToString("t", CultureInfo.CurrentCulture)));
                    l.Add(WidgetRow.Line("Day length", (int)len.TotalHours + " h " + len.Minutes + " min"));
                    l.Add(WidgetRow.Line("Times are in this PC's time zone", ""));
                }
                else l.Add(WidgetRow.Line("No sunrise or sunset today", ""));
            }
            double p = MoonAge;
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Line(MoonName(p), (int)Math.Round((1 - Math.Cos(2 * Math.PI * p)) * 50) + "% lit"));
            return l;
        }
    }

    // ===================================================================== Air quality and UV
    sealed class AirWidget : TextWidget
    {
        public override string Id { get { return "air"; } }
        public override string Name { get { return "Air Quality and UV"; } }
        public override string Desc { get { return "US air quality index and UV index for the weather city (Open-Meteo, every 30 minutes)."; } }
        public override string Category { get { return "Information"; } }

        sealed class Air { public double Aqi, Uv, Pm; }
        readonly WebCache<Air> air = new WebCache<Air>();

        public override void Tick()
        {
            WeatherFeed.Ensure();
            Weather w = Place.Current;
            if (w == null) return;
            string at = "latitude=" + w.Lat.ToString(CultureInfo.InvariantCulture) + "&longitude=" + w.Lon.ToString(CultureInfo.InvariantCulture);
            air.Want(at, 30, () =>
            {
                var c = (Dictionary<string, object>)Web.Json("https://air-quality-api.open-meteo.com/v1/air-quality?current=us_aqi,uv_index,pm2_5&timezone=auto&" + at)["current"];
                return new Air { Aqi = Convert.ToDouble(c["us_aqi"], CultureInfo.InvariantCulture), Uv = Convert.ToDouble(c["uv_index"], CultureInfo.InvariantCulture), Pm = Convert.ToDouble(c["pm2_5"], CultureInfo.InvariantCulture) };
            });
        }

        static string Level(double a) { return a <= 50 ? "Good" : a <= 100 ? "Moderate" : a <= 150 ? "Unhealthy for some" : a <= 200 ? "Unhealthy" : a <= 300 ? "Very unhealthy" : "Hazardous"; }
        static Color Shade(double a) { return a <= 50 ? Color.FromArgb(40, 170, 80) : a <= 100 ? Color.FromArgb(210, 160, 0) : a <= 150 ? Color.FromArgb(230, 110, 20) : Color.FromArgb(200, 50, 60); }
        public override string Sig() { Air a = NetCfg.Allowed ? air.Value : null; return a == null ? "" : ((int)a.Aqi).ToString(); }

        public override void DrawTile(Graphics g, int s)
        {
            Air a = NetCfg.Allowed ? air.Value : null;
            Color c = a == null ? Color.FromArgb(80, 90, 100) : Shade(a.Aqi);
            Plate(g, s, c, ControlPaint.Dark(c, 0.1f));
            D(g, a == null ? "--" : ((int)a.Aqi).ToString(), s * 0.34f, FontStyle.Bold, Color.White, new RectangleF(0, s * 0.14f, s, s * 0.5f), StringAlignment.Center, false);
            D(g, "AQI", s * 0.15f, FontStyle.Bold, Soft, new RectangleF(0, s * 0.62f, s, s * 0.24f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Air Quality and UV") };
            Weather w = Place.Current; Air a = air.Value;
            if (!NetCfg.Allowed) l.Add(WidgetRow.Line(NetCfg.Blocked, ""));
            else if (w == null) l.Add(WidgetRow.Line("Waiting for the weather location", ""));
            else if (a == null) l.Add(WidgetRow.Line(air.Failed ? "Could not reach Open-Meteo" : "Loading...", ""));
            else
            {
                l.Add(WidgetRow.Line("Place", Clean(w.City)));
                l.Add(WidgetRow.Big(((int)a.Aqi).ToString(), Level(a.Aqi) + " (US AQI)"));
                l.Add(WidgetRow.Bar("UV index", a.Uv.ToString("0.#"), (float)(a.Uv / 11), a.Uv < 3 ? Green : a.Uv < 6 ? Color.FromArgb(255, 159, 10) : Red));
                l.Add(WidgetRow.Line("PM2.5", a.Pm.ToString("0.#") + " ug/m3"));
            }
            return l;
        }
    }

    // ===================================================================== Crypto ticker
    sealed class CryptoWidget : TextWidget
    {
        public override string Id { get { return "crypto"; } }
        public override string Name { get { return "Crypto Ticker"; } }
        public override string Desc { get { return "Bitcoin, Ether and two coins of your choice from CoinGecko, delayed by a few minutes."; } }
        public override string Category { get { return "Information"; } }

        sealed class Coin { public string Id; public double Price, Change; }
        readonly WebCache<Coin[]> prices = new WebCache<Coin[]>();

        static string Slot(int n)
        {
            string v = (SetCfg.Get("widget-coin-" + n) ?? "").Trim().ToLowerInvariant();
            return Regex.IsMatch(v, "^[a-z0-9-]{1,60}$") ? v : n == 3 ? "solana" : "dogecoin";
        }

        public override void Tick()
        {
            string[] ids = { "bitcoin", "ethereum", Slot(3), Slot(4) };
            string key = string.Join(",", ids);
            prices.Want(key, 5, () =>
            {
                var data = Web.Json("https://api.coingecko.com/api/v3/simple/price?vs_currencies=usd&include_24hr_change=true&ids=" + key);
                return ids.Select(id =>
                {
                    var c = new Coin { Id = id, Price = -1 };
                    object o, v;
                    if (data.TryGetValue(id, out o))
                    {
                        var d = (Dictionary<string, object>)o;
                        if (d.TryGetValue("usd", out v) && v != null) c.Price = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                        if (d.TryGetValue("usd_24h_change", out v) && v != null) c.Change = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                    }
                    return c;
                }).ToArray();
            });
        }

        static string Money(double p) { return p < 0 ? "?" : "$" + p.ToString(p >= 1000 ? "#,##0" : p >= 1 ? "0.00" : "0.0000", CultureInfo.InvariantCulture); }
        public override string Sig() { Coin[] c = NetCfg.Allowed ? prices.Value : null; return c == null ? "" : Money(c[0].Price) + (c[0].Change >= 0); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            Coin[] c = NetCfg.Allowed ? prices.Value : null;
            D(g, "BTC", s * 0.17f, FontStyle.Bold, Color.FromArgb(255, 159, 10), new RectangleF(0, s * 0.18f, s, s * 0.26f), StringAlignment.Center, false);
            string t = c == null || c[0].Price < 0 ? "--" : c[0].Price >= 1000 ? (c[0].Price / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "k" : c[0].Price.ToString("0", CultureInfo.InvariantCulture);
            D(g, t, s * 0.25f, FontStyle.Bold, c == null ? Color.White : c[0].Change >= 0 ? Green : Red, new RectangleF(0, s * 0.46f, s, s * 0.36f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Crypto - delayed prices") };
            Coin[] c = prices.Value;
            if (!NetCfg.Allowed) l.Add(WidgetRow.Line(NetCfg.Blocked, ""));
            else if (c == null) l.Add(WidgetRow.Line(prices.Failed ? "Could not reach CoinGecko" : "Loading...", ""));
            else foreach (Coin x in c)
                l.Add(WidgetRow.Line(Cut(x.Id, 18), x.Price < 0 ? "Unknown coin" : Money(x.Price) + "  " + x.Change.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + "%"));
            l.Add(WidgetRow.Line("CoinGecko, updated every 5 min", ""));
            l.Add(WidgetRow.Buttons(B("Edit coin 3", () => Dialog(() => Edit(3))), B("Edit coin 4", () => Dialog(() => Edit(4)))));
            return l;
        }

        static void Edit(int n)
        {
            string t = RenameBox.Show(Slot(n), "CoinGecko coin id (e.g. cardano)");
            if (t != null && Regex.IsMatch(t.Trim().ToLowerInvariant(), "^[a-z0-9-]{1,60}$")) SetCfg.Set("widget-coin-" + n, t.Trim().ToLowerInvariant(), true);
        }
    }

    // ===================================================================== News (RSS / Atom)
    sealed class NewsWidget : TextWidget
    {
        public override string Id { get { return "news"; } }
        public override string Name { get { return "News"; } }
        public override string Desc { get { return "Six headlines from an RSS feed you choose (BBC World by default), every 15 minutes."; } }
        public override string Category { get { return "Information"; } }

        sealed class Story { public string Title = "", Link = ""; }
        readonly WebCache<Story[]> news = new WebCache<Story[]>();
        static string Url { get { string u = SetCfg.Get("widget-news-url"); return string.IsNullOrEmpty(u) ? "https://feeds.bbci.co.uk/news/world/rss.xml" : u; } }

        public override void Tick() { string u = Url; news.Want(u, 15, () => Read(Web.Get(u))); }

        static Story[] Read(byte[] data)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };
            var list = new List<Story>();
            Story cur = null;
            using (var x = XmlReader.Create(new MemoryStream(data), settings))
            {
                x.Read();
                while (!x.EOF && list.Count < 6)
                {
                    if (x.NodeType == XmlNodeType.Element)
                    {
                        string n = x.LocalName;
                        if (n == "item" || n == "entry") cur = new Story();
                        else if (cur != null && x.Prefix.Length == 0 && n == "title") { cur.Title = x.ReadElementContentAsString().Trim(); continue; }
                        else if (cur != null && x.Prefix.Length == 0 && n == "link")
                        {
                            string href = x.GetAttribute("href"), rel = x.GetAttribute("rel");
                            if (href != null) { if (rel == null || rel == "alternate") cur.Link = href; }
                            else { cur.Link = x.ReadElementContentAsString().Trim(); continue; }
                        }
                    }
                    else if (x.NodeType == XmlNodeType.EndElement && cur != null && (x.LocalName == "item" || x.LocalName == "entry"))
                    {
                        if (cur.Title.Length > 0) list.Add(cur);
                        cur = null;
                    }
                    x.Read();
                }
            }
            return list.ToArray();
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(254, 254, 255), Color.FromArgb(232, 232, 238));
            D(g, "NEWS", s * 0.2f, FontStyle.Bold, Red, new RectangleF(0, s * 0.14f, s, s * 0.28f), StringAlignment.Center, false);
            using (var pen = new Pen(Color.FromArgb(150, 150, 158), s * 0.045f))
                for (int i = 0; i < 3; i++) g.DrawLine(pen, s * 0.2f, s * (0.52f + 0.12f * i), s * (i == 2 ? 0.6f : 0.8f), s * (0.52f + 0.12f * i));
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Headlines - click to open") };
            Story[] list = news.Value;
            if (!NetCfg.Allowed) l.Add(WidgetRow.Line(NetCfg.Blocked, ""));
            else if (list == null) l.Add(WidgetRow.Line(news.Failed ? "Could not read that feed" : "Loading...", ""));
            else if (list.Length == 0) l.Add(WidgetRow.Line("No headlines in that feed", ""));
            else foreach (Story each in list)
            {
                Story st = each;
                List<string> lines = Wrap(Clean(st.Title), 38);
                for (int i = 0; i < Math.Min(2, lines.Count); i++)
                    l.Add(WidgetRow.Entry(null, lines[i] + (i == 1 && lines.Count > 2 ? "..." : ""), "", () => Web.Open(st.Link)));
                l.Add(WidgetRow.Gap());
            }
            l.Add(WidgetRow.Buttons(B("Change feed", () => Dialog(Edit))));
            return l;
        }

        static void Edit()
        {
            string t = RenameBox.Show(Url, "RSS feed address (https://...)");
            if (t == null) return;
            t = t.Trim();
            if (t.Length == 0) SetCfg.Set("widget-news-url", null, true);
            else if (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) SetCfg.Set("widget-news-url", t, true);
        }
    }

    // ===================================================================== Screen ruler
    sealed class RulerForm : Form
    {
        static RulerForm current;
        const int Grip = 18;
        Point down; Size start; int drag; // 1 move, 2 resize

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } } // takes the keyboard only once clicked (for Esc and arrows)

        public static void Open()
        {
            if (current != null) { current.Close(); return; }
            current = new RulerForm(); current.Show();
        }

        RulerForm()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true;
            BackColor = Color.FromArgb(255, 214, 60); Opacity = 0.75; DoubleBuffered = true; KeyPreview = true; ResizeRedraw = true;
            Rectangle a = Screen.FromPoint(Cursor.Position).WorkingArea;
            Bounds = new Rectangle(a.X + a.Width / 2 - 300, a.Y + a.Height / 2 - 60, 600, 120);
        }

        Rectangle CloseBox { get { return new Rectangle(Width - 34, Height / 2 - 12, 24, 24); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; // layered (see-through) window: default text comes out jagged
            using (var pen = new Pen(Color.FromArgb(40, 30, 0), 1))
            using (var font = Typography.Pixel(10, FontStyle.Regular, null))
            using (var big = Typography.Pixel(18, FontStyle.Bold, null))
            using (var ink = new SolidBrush(pen.Color))
            {
                for (int x = 0; x < Width; x += 10)
                {
                    g.DrawLine(pen, x, 0, x, x % 100 == 0 ? 18 : x % 50 == 0 ? 13 : 7);
                    if (x % 100 == 0) g.DrawStringAA(x.ToString(), font, ink, x, 19);
                }
                for (int y = 10; y < Height; y += 10)
                {
                    g.DrawLine(pen, 0, y, y % 100 == 0 ? 18 : y % 50 == 0 ? 13 : 7, y);
                    if (y % 50 == 0) g.DrawStringAA(y.ToString(), font, ink, 20, y - 7);
                }
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawStringAA(Width + " x " + Height + " px", big, ink, new RectangleF(0, 0, Width, Height), sf);
                    g.DrawStringAA("X", big, ink, CloseBox, sf);
                }
                for (int i = 5; i < Grip; i += 5) g.DrawLine(pen, Width - i, Height - 2, Width - 2, Height - i);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Activate();
            if (CloseBox.Contains(e.Location)) { Close(); return; }
            drag = e.X > Width - Grip && e.Y > Height - Grip ? 2 : 1;
            down = Cursor.Position; start = Size; if (drag == 1) start = new Size(Left, Top);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = e.X > Width - Grip && e.Y > Height - Grip ? Cursors.SizeNWSE : Cursors.SizeAll;
            if (drag == 0) return;
            int dx = Cursor.Position.X - down.X, dy = Cursor.Position.Y - down.Y;
            if (drag == 1) Location = new Point(start.Width + dx, start.Height + dy);
            else Size = new Size(Math.Max(80, start.Width + dx), Math.Max(40, start.Height + dy));
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); drag = 0; }

        // arrows nudge by 1 px; with Shift they resize
        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            Keys k = key & Keys.KeyCode;
            if (k == Keys.Escape) { Close(); return true; }
            int dx = k == Keys.Left ? -1 : k == Keys.Right ? 1 : 0, dy = k == Keys.Up ? -1 : k == Keys.Down ? 1 : 0;
            if (dx == 0 && dy == 0) return base.ProcessCmdKey(ref msg, key);
            if ((key & Keys.Shift) != 0) Size = new Size(Math.Max(80, Width + dx), Math.Max(40, Height + dy)); else Location = new Point(Left + dx, Top + dy);
            return true;
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { if (current == this) current = null; base.OnFormClosed(e); }
    }

    sealed class RulerWidget : TextWidget
    {
        public override string Id { get { return "ruler"; } }
        public override string Name { get { return "Screen Ruler"; } }
        public override string Desc { get { return "A see-through ruler: drag to move, pull the corner to resize, Esc or X to close."; } }
        public override bool Click() { RulerForm.Open(); return true; }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(255, 220, 80), Color.FromArgb(240, 180, 20));
            using (var pen = new Pen(Color.FromArgb(70, 50, 0), s * 0.03f))
                for (int i = 0; i <= 8; i++) g.DrawLine(pen, s * (0.14f + 0.09f * i), s * 0.36f, s * (0.14f + 0.09f * i), s * (i % 4 == 0 ? 0.66f : 0.52f));
        }

        public override List<WidgetRow> Rows()
        {
            return new List<WidgetRow> { WidgetRow.Title("Screen Ruler"), WidgetRow.Buttons(B("Show or hide ruler", () => { Widgets.ClosePopover(); RulerForm.Open(); })) };
        }
    }

    // ===================================================================== QR code generator
    // Byte mode, error correction M, versions 1-10 (up to 213 bytes).
    static class Qr
    {
        static readonly int[] Total = { 26, 44, 70, 100, 134, 172, 196, 242, 292, 346 };
        static readonly int[] EccPer = { 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
        static readonly int[] Blocks = { 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
        static readonly int[][] Align = {
            new int[0], new[] { 6, 18 }, new[] { 6, 22 }, new[] { 6, 26 }, new[] { 6, 30 }, new[] { 6, 34 },
            new[] { 6, 22, 38 }, new[] { 6, 24, 42 }, new[] { 6, 26, 46 }, new[] { 6, 28, 50 } };

        static int Mul(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >> 7) * 0x11D); z ^= ((y >> i) & 1) * x; }
            return z & 0xFF;
        }

        static byte[] Ecc(byte[] data, int degree)
        {
            var div = new int[degree]; div[degree - 1] = 1; int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++) { div[j] = Mul(div[j], root); if (j + 1 < degree) div[j] ^= div[j + 1]; }
                root = Mul(root, 2);
            }
            var rem = new byte[degree];
            foreach (byte b in data)
            {
                int factor = b ^ rem[0];
                Array.Copy(rem, 1, rem, 0, degree - 1); rem[degree - 1] = 0;
                for (int i = 0; i < degree; i++) rem[i] ^= (byte)Mul(div[i], factor);
            }
            return rem;
        }

        // The module grid [x, y] (true = dark), or null when the text is too long.
        public static bool[,] Make(string text)
        {
            byte[] msg = Encoding.UTF8.GetBytes(text ?? "");
            if (msg.Length == 0) return null;
            int v = 0, cap = 0;
            for (int i = 1; i <= 10 && v == 0; i++)
            {
                cap = Total[i - 1] - EccPer[i - 1] * Blocks[i - 1];
                if (4 + (i < 10 ? 8 : 16) + 8 * msg.Length <= 8 * cap) v = i;
            }
            if (v == 0) return null;

            var bits = new List<bool>();
            Action<int, int> put = (val, n) => { for (int i = n - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0); };
            put(4, 4); put(msg.Length, v < 10 ? 8 : 16);
            foreach (byte b in msg) put(b, 8);
            put(0, Math.Min(4, 8 * cap - bits.Count));
            put(0, (8 - bits.Count % 8) % 8);
            for (int pad = 0xEC; bits.Count < 8 * cap; pad ^= 0xEC ^ 0x11) put(pad, 8);
            var data = new byte[cap];
            for (int i = 0; i < bits.Count; i++) if (bits[i]) data[i >> 3] |= (byte)(0x80 >> (i & 7));

            int blocks = Blocks[v - 1], ecc = EccPer[v - 1], shortCount = blocks - Total[v - 1] % blocks, shortData = Total[v - 1] / blocks - ecc;
            var dat = new byte[blocks][]; var chk = new byte[blocks][];
            for (int i = 0, k = 0; i < blocks; i++)
            {
                int n = shortData + (i < shortCount ? 0 : 1);
                dat[i] = data.Skip(k).Take(n).ToArray(); k += n;
                chk[i] = Ecc(dat[i], ecc);
            }
            var all = new List<byte>();
            for (int i = 0; i <= shortData; i++) for (int j = 0; j < blocks; j++) if (i < dat[j].Length) all.Add(dat[j][i]);
            for (int i = 0; i < ecc; i++) for (int j = 0; j < blocks; j++) all.Add(chk[j][i]);

            int size = 17 + 4 * v;
            var m = new bool[size, size]; var fixedAt = new bool[size, size];
            Action<int, int, bool> set = (x, y, d) => { m[x, y] = d; fixedAt[x, y] = true; };
            for (int i = 0; i < size; i++) { set(6, i, i % 2 == 0); set(i, 6, i % 2 == 0); }
            foreach (var c in new[] { new Point(3, 3), new Point(size - 4, 3), new Point(3, size - 4) })
                for (int dy = -4; dy <= 4; dy++)
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int dist = Math.Max(Math.Abs(dx), Math.Abs(dy)), x = c.X + dx, y = c.Y + dy;
                        if (x >= 0 && x < size && y >= 0 && y < size) set(x, y, dist != 2 && dist != 4);
                    }
            int[] al = Align[v - 1];
            for (int i = 0; i < al.Length; i++)
                for (int j = 0; j < al.Length; j++)
                {
                    int last = al.Length - 1;
                    if ((i == 0 && j == 0) || (i == 0 && j == last) || (i == last && j == 0)) continue;
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++) set(al[i] + dx, al[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            Action<int> format = mask =>
            {
                int rem = mask; // level M's two format bits are 00
                for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
                int f = ((mask << 10) | rem) ^ 0x5412;
                Func<int, bool> bit = i => ((f >> i) & 1) != 0;
                for (int i = 0; i <= 5; i++) set(8, i, bit(i));
                set(8, 7, bit(6)); set(8, 8, bit(7)); set(7, 8, bit(8));
                for (int i = 9; i < 15; i++) set(14 - i, 8, bit(i));
                for (int i = 0; i < 8; i++) set(size - 1 - i, 8, bit(i));
                for (int i = 8; i < 15; i++) set(8, size - 15 + i, bit(i));
                set(8, size - 8, true);
            };
            format(0);
            if (v >= 7)
            {
                int rem = v;
                for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
                int vb = (v << 12) | rem;
                for (int i = 0; i < 18; i++) { bool d = ((vb >> i) & 1) != 0; int a = size - 11 + i % 3, b = i / 3; set(a, b, d); set(b, a, d); }
            }
            int at = 0;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < size; vert++)
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j, y = ((right + 1) & 2) == 0 ? size - 1 - vert : vert;
                        if (fixedAt[x, y] || at >= all.Count * 8) continue;
                        m[x, y] = ((all[at >> 3] >> (7 - (at & 7))) & 1) != 0; at++;
                    }
            }
            Action<int> flip = mask =>
            {
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        if (fixedAt[x, y]) continue;
                        bool f = mask == 0 ? (x + y) % 2 == 0 : mask == 1 ? y % 2 == 0 : mask == 2 ? x % 3 == 0 : mask == 3 ? (x + y) % 3 == 0
                            : mask == 4 ? (x / 3 + y / 2) % 2 == 0 : mask == 5 ? x * y % 2 + x * y % 3 == 0 : mask == 6 ? (x * y % 2 + x * y % 3) % 2 == 0 : ((x + y) % 2 + x * y % 3) % 2 == 0;
                        if (f) m[x, y] = !m[x, y];
                    }
            };
            int best = 0, bestScore = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                flip(mask); format(mask);
                int score = Penalty(m, size);
                if (score < bestScore) { best = mask; bestScore = score; }
                flip(mask);
            }
            flip(best); format(best);
            return m;
        }

        static int Penalty(bool[,] m, int size)
        {
            int p = 0, dark = 0;
            for (int pass = 0; pass < 2; pass++)
                for (int a = 0; a < size; a++)
                {
                    var line = new StringBuilder("0000");
                    for (int b = 0; b < size; b++) line.Append((pass == 0 ? m[b, a] : m[a, b]) ? '1' : '0');
                    line.Append("0000");
                    string s = line.ToString();
                    for (int i = 4, run = 1; i < 4 + size; i++)
                    {
                        if (i > 4 && s[i] == s[i - 1]) { run++; if (run == 5) p += 3; else if (run > 5) p++; } else run = 1;
                    }
                    for (int i = 0; i + 11 <= s.Length; i++)
                        if (string.CompareOrdinal(s, i, "10111010000", 0, 11) == 0 || string.CompareOrdinal(s, i, "00001011101", 0, 11) == 0) p += 40;
                }
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    if (m[x, y]) dark++;
                    if (x + 1 < size && y + 1 < size && m[x, y] == m[x + 1, y] && m[x, y] == m[x, y + 1] && m[x, y] == m[x + 1, y + 1]) p += 3;
                }
            return p + Math.Abs(dark * 20 - size * size * 10) / (size * size) * 10;
        }

        public static Bitmap Draw(bool[,] m, int scale)
        {
            int size = m.GetLength(0), px = (size + 8) * scale; // 4-module quiet zone
            var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) if (m[x, y]) g.FillRectangle(Brushes.Black, (x + 4) * scale, (y + 4) * scale, scale, scale);
            }
            return bmp;
        }
    }

    sealed class QrWidget : TextWidget
    {
        public override string Id { get { return "qr"; } }
        public override string Name { get { return "QR Generator"; } }
        public override string Desc { get { return "Turns typed or copied text (up to 213 bytes) into a QR code, made on this PC."; } }

        Bitmap code; string note = "From the clipboard, or type it";

        void Make(string text)
        {
            if (string.IsNullOrEmpty(text)) { note = "No text there"; return; }
            bool[,] m = Qr.Make(text);
            if (m == null) { note = "Too long (213 bytes at most)"; return; }
            code = Qr.Draw(m, 8); // replaced pictures are left to the collector: the panel may still be drawing them
            note = Cut(Clean(text), 34);
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(254, 254, 255), Color.FromArgb(236, 236, 240));
            using (var b = new SolidBrush(Color.FromArgb(24, 24, 28)))
            {
                float u = s * 0.09f, o = s * 0.185f;
                foreach (var c in new[] { new Point(0, 0), new Point(4, 0), new Point(0, 4) })
                {
                    using (var pen = new Pen(b.Color, u * 0.7f)) g.DrawRectangle(pen, o + c.X * u, o + c.Y * u, u * 2.4f, u * 2.4f);
                    g.FillRectangle(b, o + c.X * u + u * 0.75f, o + c.Y * u + u * 0.75f, u * 0.9f, u * 0.9f);
                }
                foreach (var c in new[] { new Point(4, 4), new Point(5, 5), new Point(6, 4), new Point(4, 6), new Point(6, 6), new Point(3, 3) }) g.FillRectangle(b, o + c.X * u, o + c.Y * u, u, u);
            }
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("QR Generator") };
            if (code != null) l.Add(WidgetRow.Picture(code));
            l.Add(WidgetRow.Line(note, ""));
            l.Add(WidgetRow.Buttons(B("From clipboard", () => { try { Make(Clipboard.ContainsText() ? Clipboard.GetText() : ""); } catch (Exception e) { Program.Log(e); } }), B("Type text", Type)));
            if (code != null) l.Add(WidgetRow.Buttons(B("Copy image", () => { try { Clipboard.SetImage(code); } catch (Exception e) { Program.Log(e); } }), B("Save PNG", () => Dialog(Save))));
            return l;
        }

        // The prompt closes the panel; it opens again in the same place to show the code.
        void Type()
        {
            Form open = Application.OpenForms.OfType<WidgetPopover>().FirstOrDefault();
            Point anchor = open == null ? Cursor.Position : new Point(open.Left + open.Width / 2, open.Bottom + 12);
            Dialog(() =>
            {
                string t = RenameBox.Show("", "Text for the QR code");
                if (t == null) return;
                Make(t);
                Widgets.OpenPanel(this, anchor);
            });
        }

        void Save()
        {
            using (var owner = new Form { TopMost = true, ShowInTaskbar = false })
            using (var d = new MacSaveDialog { Filter = "PNG image|*.png", FileName = "qr-code.png", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) })
                if (d.ShowDialog(owner) == DialogResult.OK) code.Save(d.FileName, ImageFormat.Png);
        }
    }

    // ===================================================================== Startup apps (this user's Run key)
    sealed class StartupWidget : TextWidget
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        public override string Id { get { return "startup"; } }
        public override string Name { get { return "Startup Apps"; } }
        public override string Desc { get { return "Apps that start when you sign in (your account only), with the same on/off switch Task Manager uses."; } }
        public override string Category { get { return "System"; } }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(70, 70, 78), Color.FromArgb(34, 34, 40));
            using (var pen = new Pen(Color.White, s * 0.07f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawArc(pen, s * 0.25f, s * 0.27f, s * 0.5f, s * 0.5f, -55, 290);
                g.DrawLine(pen, s * 0.5f, s * 0.18f, s * 0.5f, s * 0.45f);
            }
        }

        static bool Enabled(string name)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(ApprovedKey))
            {
                var v = k == null ? null : k.GetValue(name) as byte[];
                return v == null || v.Length == 0 || (v[0] & 1) == 0;
            }
        }

        // What Task Manager writes: 12 bytes, 02 = on, 03 + the time = off. The Run entry itself is never touched.
        static void Switch(string name, bool on)
        {
            if (name.StartsWith("MacDock", StringComparison.OrdinalIgnoreCase)) return;
            var v = new byte[12]; v[0] = (byte)(on ? 2 : 3);
            if (!on) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(v, 4);
            using (var k = Registry.CurrentUser.CreateSubKey(ApprovedKey)) k.SetValue(name, v, RegistryValueKind.Binary);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Startup apps (your account)") };
            string[] names;
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) names = k == null ? new string[0] : k.GetValueNames().Where(n => n.Length > 0).OrderBy(n => n).ToArray();
            foreach (string each in names.Take(12))
            {
                string name = each;
                bool on = Enabled(name), own = name.StartsWith("MacDock", StringComparison.OrdinalIgnoreCase);
                var row = WidgetRow.Entry(null, Cut(Clean(name), 24), on ? "On" : "Off", null);
                if (!own) { row.Side = on ? "Disable" : "Enable"; row.OnClick = () => Switch(name, !on); }
                l.Add(row);
            }
            if (names.Length == 0) l.Add(WidgetRow.Line("Nothing listed", ""));
            if (names.Length > 12) l.Add(WidgetRow.Line("+ " + (names.Length - 12) + " more in Task Manager", ""));
            return l;
        }
    }

    // ===================================================================== Printers
    sealed class PrinterWidget : TextWidget
    {
        public override string Id { get { return "printers"; } }
        public override string Name { get { return "Printers"; } }
        public override string Desc { get { return "Installed printers with the default marked, and a shortcut to printer settings."; } }
        public override string Category { get { return "System"; } }

        volatile string[] names; volatile string def = ""; volatile bool reading; DateTime readAt = DateTime.MinValue;

        void Read()
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 30) return;
            reading = true; readAt = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(o =>
            {
                try
                {
                    def = new System.Drawing.Printing.PrinterSettings().PrinterName ?? "";
                    names = System.Drawing.Printing.PrinterSettings.InstalledPrinters.Cast<string>().ToArray();
                }
                catch (Exception e) { Program.Log(e); names = new string[0]; }
                reading = false;
            });
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(150, 160, 175), Color.FromArgb(90, 100, 115));
            g.FillRectangle(Brushes.White, s * 0.32f, s * 0.2f, s * 0.36f, s * 0.22f);
            using (var p = RR(new RectangleF(s * 0.2f, s * 0.4f, s * 0.6f, s * 0.28f), s * 0.07f)) using (var b = new SolidBrush(Color.FromArgb(40, 40, 46))) g.FillPath(b, p);
            g.FillRectangle(Brushes.White, s * 0.32f, s * 0.58f, s * 0.36f, s * 0.22f);
        }

        public override List<WidgetRow> Rows()
        {
            Read();
            var l = new List<WidgetRow> { WidgetRow.Title("Printers") };
            string[] all = names;
            if (all == null) l.Add(WidgetRow.Line("Looking...", ""));
            else if (all.Length == 0) l.Add(WidgetRow.Line("No printers", ""));
            else foreach (string n in all.OrderByDescending(x => x == def).Take(10))
                l.Add(WidgetRow.Entry(null, Cut(Clean(n), 28), n == def ? "Default" : "", null));
            l.Add(WidgetRow.Buttons(B("Printer settings", () => { Widgets.ClosePopover(); try { Process.Start(new ProcessStartInfo("ms-settings:printers") { UseShellExecute = true }); } catch (Exception e) { Program.Log(e); } })));
            return l;
        }
    }

    // ===================================================================== Search launcher
    sealed class SearchWidget : TextWidget
    {
        public override string Id { get { return "search"; } }
        public override string Name { get { return "Search Launcher"; } }
        public override string Desc { get { return "One click opens MacDock's app search."; } }
        public override bool HasPanel { get { return false; } }
        public override bool Click() { MissionControl.Toggle(true); return true; } // what Spotlight.Toggle does

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(110, 110, 120), Color.FromArgb(60, 60, 70));
            using (var pen = new Pen(Color.White, s * 0.075f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawEllipse(pen, s * 0.24f, s * 0.24f, s * 0.36f, s * 0.36f);
                g.DrawLine(pen, s * 0.57f, s * 0.57f, s * 0.76f, s * 0.76f);
            }
        }
    }

    // ===================================================================== Link tile
    sealed class LinkWidget : TextWidget
    {
        public override string Id { get { return "link"; } }
        public override string Name { get { return "Link Tile"; } }
        public override string Desc { get { return "One tile that opens a web address, file or folder you choose. Right-click it to change."; } }

        static string Target { get { return (SetCfg.Get("widget-link-target") ?? "").Trim(); } }
        static string Label { get { return (SetCfg.Get("widget-link-label") ?? "").Trim(); } }
        public override string Sig() { return Label + "|" + Target; }

        public override bool Click()
        {
            if (Target.Length == 0) return false;
            Open();
            return true;
        }

        static bool IsWeb(string t) { return t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase); }

        // Web pages, folders and files only; script files are refused.
        static void Open()
        {
            Widgets.ClosePopover();
            string t = Target;
            if (IsWeb(t)) { Web.Open(t); return; }
            ThreadPool.QueueUserWorkItem(o =>
            {
                try
                {
                    string ext = Path.GetExtension(t.TrimEnd('.', ' ')).ToLowerInvariant();
                    if (new[] { ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".scr", ".reg" }.Contains(ext)) return;
                    if (Path.IsPathRooted(t) && (Directory.Exists(t) || File.Exists(t))) Process.Start(new ProcessStartInfo(t) { UseShellExecute = true });
                }
                catch (Exception e) { Program.Log(e); }
            });
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(60, 170, 250), Color.FromArgb(30, 100, 210));
            string label = Label.Length > 0 ? Clean(Label) : "Link";
            D(g, label.Substring(0, 1).ToUpperInvariant(), s * 0.4f, FontStyle.Bold, Color.White, new RectangleF(0, s * 0.08f, s, s * 0.56f), StringAlignment.Center, false);
            D(g, label, s * 0.14f, FontStyle.Regular, Color.White, new RectangleF(s * 0.07f, s * 0.64f, s * 0.86f, s * 0.24f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Link Tile") };
            l.Add(WidgetRow.Line(Label.Length > 0 ? Cut(Clean(Label), 30) : "No label", ""));
            l.Add(WidgetRow.Line(Target.Length > 0 ? Cut(Clean(Target), 38) : "No address yet", ""));
            l.Add(WidgetRow.Buttons(B("Set address", () => Dialog(() => Edit("widget-link-target", Target, "Web address, file or folder path"))), B("Set label", () => Dialog(() => Edit("widget-link-label", Label, "Tile label")))));
            if (Target.Length > 0) l.Add(WidgetRow.Buttons(B("Open", Open)));
            return l;
        }

        static void Edit(string key, string current, string title)
        {
            string t = RenameBox.Show(current, title);
            if (t == null) return;
            t = t.Trim().Trim('"');
            SetCfg.Set(key, t.Length == 0 ? null : t, true);
        }
    }
}
