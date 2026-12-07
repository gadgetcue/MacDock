// Desktop widgets with prices and scores (Stocks, Gold Rate, Cricket, Mutual Funds) and the Apple Music-style player.
// Each online one has its own switch (off by default) and refresh interval, needs "Allow internet features" too, only
// fetches while it is on the desktop, and keeps the last values for when the PC is offline. Public sources, no keys:
//   Stocks: Yahoo Finance charts. Gold: IBJA benchmark in India, else Yahoo Finance. Cricket: ESPN's score header. Funds: AMFI's daily NAV file.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace MacDock
{
    public sealed class NetRow { public string Name, Value, Sub; public double Change; }
    public sealed class NetCache { public List<NetRow> Rows = new List<NetRow>(); public DateTime Updated; public string Region; }

    sealed class NetFeed
    {
        public readonly string Id, Name, Source;
        public readonly int[] Choices; // minutes
        readonly Func<List<NetRow>> fetch;
        NetCache cache;
        DateTime tried = DateTime.MinValue;
        int busy;
        public volatile bool Failed;
        public volatile int Version;

        public NetFeed(string id, string name, string source, int[] choices, Func<List<NetRow>> fetch) { Id = id; Name = name; Source = source; Choices = choices; this.fetch = fetch; }

        string Key { get { return "desktop-widget-" + Id; } }
        public bool On { get { return SetCfg.GetBool(Key, false); } set { SetCfg.SetBool(Key, value); if (value) tried = DateTime.MinValue; } }
        public bool Online { get { return On && NetCfg.Allowed; } }
        public int Minutes
        {
            get { int m; return int.TryParse(SetCfg.Get(Key + "-minutes"), out m) && m >= Choices[0] ? m : Choices[1]; }
            set { SetCfg.Set(Key + "-minutes", value.ToString(), true); }
        }

        string FilePath { get { return Path.Combine(AppPaths.DataDir, "desktop-widget-" + Id + ".json"); } }

        public NetCache Cache
        {
            get
            {
                // prices fetched for another region are not this region's prices
                if (cache != null && cache.Region == UserRegion.Code) return cache;
                cache = null;
                try { if (File.Exists(FilePath)) cache = new JavaScriptSerializer().Deserialize<NetCache>(File.ReadAllText(FilePath, Encoding.UTF8)); }
                catch (Exception e) { Program.Log("Widget " + Id + " cache: " + e.Message); }
                if (cache != null && cache.Region != UserRegion.Code) cache = null;
                return cache ?? (cache = new NetCache { Region = UserRegion.Code });
            }
        }

        int fails;

        // Fetches when it is due (DeskNetTiming.cs). "force": the Refresh button and switching on.
        public void Want(bool force = false, bool shown = false)
        {
            if (!Online || (Id == "funds" && !UserRegion.Funds) || (!force && !NetTiming.Due(Id, Minutes, Cache.Updated, tried, fails, shown))) return;
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            tried = DateTime.Now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    List<NetRow> rows = fetch();
                    if (rows.Count == 0) throw new InvalidDataException("nothing in the answer");
                    cache = new NetCache { Rows = rows, Updated = DateTime.Now, Region = UserRegion.Code };
                    Failed = false; fails = 0;
                    Directory.CreateDirectory(AppPaths.DataDir);
                    File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(cache), Encoding.UTF8);
                    Program.Log("Widget " + Id + ": " + rows.Count + " values fetched");
                }
                catch (Exception e) { Failed = true; fails++; Program.Log("Widget " + Id + ": " + e.Message); }
                finally { Version++; busy = 0; }
            });
        }

        public string Stamp
        {
            get
            {
                DateTime t = Cache.Updated;
                string when = t == default(DateTime) ? "Never updated" : "Updated " + (t.Date == DateTime.Today ? WeatherFeed.Clock(t) : t.ToString("d MMM"));
                return !Online ? when + ", off" : Failed ? when + ", offline" : when;
            }
        }

        public string Signature { get { return "" + Online + Version + Failed + Cache.Updated.Ticks; } }

        public static string Download(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(url);
            q.Timeout = 15000; q.ReadWriteTimeout = 15000; q.UserAgent = "MacDock";
            q.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var r = q.GetResponse())
            using (var s = new StreamReader(r.GetResponseStream())) return s.ReadToEnd();
        }
    }

    public sealed class Fund
    {
        public string Name, NavDate;
        public bool Sip;
        public double Units, Nav, Invested, Live;
        public double Price { get { return DeskNet.Funds.On && Live > 0 ? Live : Nav; } }
        public double Value { get { return Units * Price; } }
    }

    static partial class DeskNet
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture, India = new CultureInfo("en-IN");

        public static readonly NetFeed Stocks = new NetFeed("stocks", "Stocks", "Yahoo Finance", new[] { 1, 2, 5 }, FetchStocks);
        public static readonly NetFeed Gold = new NetFeed("gold", "Gold Rate", "IBJA / Yahoo Finance", new[] { 15, 60, 360 }, FetchGold);
        public static readonly NetFeed Cricket = new NetFeed("cricket", "Cricket", "ESPN", new[] { 2, 5, 15 }, FetchCricket);
        public static readonly NetFeed Funds = new NetFeed("funds", "Mutual Funds", "AMFI", new[] { 180, 360, 1440 }, FetchFunds);
        public static readonly NetFeed News = new NetFeed("news", "News", "Google News", new[] { 15, 30, 120 }, FetchNews);
        public static readonly NetFeed[] All = { Stocks, Gold, Cricket, Funds, News };
        public static NetFeed Of(string type) { return Array.Find(All, f => f.Id == type); }

        public static List<string> Symbols
        {
            get
            {
                return (SetCfg.Get("desktop-widget-stock-symbols") ?? UserRegion.Now.Stocks).Split(',').Select(s => s.Trim().ToUpperInvariant())
                    .Where(s => s.Length > 0 && s.Length <= 15).Take(8).ToList();
            }
        }

        static double Chart(string symbol, out double change, out string currency)
        {
            var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(
                NetFeed.Download("https://query1.finance.yahoo.com/v8/finance/chart/" + Uri.EscapeDataString(symbol) + "?range=1d&interval=1d"));
            var chart = (Dictionary<string, object>)root["chart"];
            var meta = (Dictionary<string, object>)((Dictionary<string, object>)((object[])chart["result"])[0])["meta"];
            double price = Convert.ToDouble(meta["regularMarketPrice"], Inv);
            double prev = meta.ContainsKey("chartPreviousClose") ? Convert.ToDouble(meta["chartPreviousClose"], Inv) : price;
            change = prev > 0 ? (price - prev) / prev * 100 : 0;
            currency = meta.ContainsKey("currency") ? meta["currency"] as string : "";
            return price;
        }

        static List<NetRow> FetchStocks()
        {
            var l = new List<NetRow>();
            foreach (string s in Symbols)
                try
                {
                    double change; string cur;
                    double price = Chart(s, out change, out cur);
                    l.Add(new NetRow { Name = s, Value = price.ToString("#,##0.00", Inv), Sub = cur, Change = change });
                }
                catch (Exception e) { Program.Log("Widget stocks " + s + ": " + e.Message); }
            return l;
        }

        const string BenchmarkRate = "IBJA + GST", ApproxRate = "approximate";

        // India: the national benchmark of the India Bullion and Jewellers Association (per 10 g, published twice a day
        // on working days) plus 3% GST. City shop rates differ by a percent or two. Null when it can't be read.
        static List<NetRow> BenchmarkGold()
        {
            try
            {
                string html = NetFeed.Download("https://ibjarates.com/");
                var rows = new List<NetRow>();
                foreach (string purity in new[] { "999", "916" })
                {
                    double now = 0, before, v;
                    foreach (string session in new[] { "AM", "PM" }) // the afternoon rate, once out, replaces the morning one
                    {
                        Match m = Regex.Match(html, "id=\"lblGold" + purity + "_" + session + "\">\\s*([0-9]+)");
                        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, Inv, out v) && v > 10000) now = v;
                    }
                    if (now == 0) return null;
                    // the last earlier closing (PM) rate in the history table
                    Match p = Regex.Match(html, "data-label=\"PM\"><strong>[0-9/]+</strong></td>[\\s\\S]*?data-label=\"Gold " + purity + "\">\\s*([0-9]+)");
                    double change = p.Success && double.TryParse(p.Groups[1].Value, NumberStyles.Float, Inv, out before) && before > 0 ? (now - before) / before * 100 : 0;
                    rows.Add(new NetRow { Name = purity == "999" ? "24K" : "22K", Value = "₹" + (now * 1.03).ToString("#,##0", India), Sub = BenchmarkRate, Change = change });
                }
                return rows;
            }
            catch (Exception e) { Program.Log("Widget gold: " + e.Message); return null; }
        }

        // Elsewhere, and in India when the benchmark cannot be read: international spot (COMEX) in the region's money and unit.
        static List<NetRow> FetchGold()
        {
            RegionInfoRow region = UserRegion.Now;
            bool india = region.Code == "IN";
            if (india) { List<NetRow> benchmark = BenchmarkGold(); if (benchmark != null) return benchmark; }
            double goldChange, moneyChange = 0, money = 1; string cur;
            double ounce = Chart("GC=F", out goldChange, out cur);
            if (region.Currency != "USD") money = Chart(region.Currency + "=X", out moneyChange, out cur);
            double price = ounce / 31.1034768 * region.GoldGrams * money;
            // India's shop rate is roughly spot + 6% import duty + 3% GST + about 6% dealer premium and futures spread
            if (india) price *= 1.06 * 1.03 * 1.06;
            double change = ((1 + goldChange / 100) * (1 + moneyChange / 100) - 1) * 100;
            CultureInfo digits = india ? India : Inv;
            return new List<NetRow>
            {
                new NetRow { Name = "24K", Value = region.Symbol + price.ToString("#,##0", digits), Sub = india ? ApproxRate : "999 purity", Change = change },
                new NetRow { Name = "22K", Value = region.Symbol + (price * 22 / 24).ToString("#,##0", digits), Sub = india ? ApproxRate : "916 purity", Change = change },
            };
        }

        // The line under the prices, saying where they come from.
        public static string GoldNote(List<NetRow> rows)
        {
            string from = rows.Count > 0 ? rows[0].Sub ?? "" : "";
            if (from == BenchmarkRate) return "India benchmark (IBJA) plus 3% GST";
            if (from == ApproxRate) return "Approximate: world price plus duty and GST";
            return "International spot, before local taxes";
        }

        static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }

        // One row per match: Name = teams, Value = scores, Sub = state; live matches first, India before the rest.
        static List<NetRow> FetchCricket()
        {
            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            var root = (Dictionary<string, object>)json.DeserializeObject(NetFeed.Download("https://site.api.espn.com/apis/personalized/v2/scoreboard/header?sport=cricket"));
            var rows = new List<NetRow>();
            foreach (Dictionary<string, object> sport in (object[])root["sports"])
                foreach (Dictionary<string, object> league in (object[])sport["leagues"])
                    foreach (Dictionary<string, object> e in (object[])league["events"])
                    {
                        var sides = (Get(e, "competitors") as object[] ?? new object[0]).Cast<Dictionary<string, object>>().ToList();
                        if (sides.Count < 2) continue;
                        string state = Get(e, "status") as string;
                        var full = Get(e, "fullStatus") as Dictionary<string, object>;
                        string sum = Get(full, "longSummary") as string;
                        if (string.IsNullOrEmpty(sum)) sum = Get(e, "summary") as string ?? "";
                        string scores = string.Join("\n", sides.Take(2).Select(c => (Get(c, "abbreviation") as string ?? "?") + "  " + (Get(c, "score") as string ?? "")).ToArray());
                        string team = UserRegion.Now.Team;
                        double rank = (state == "in" ? 0 : state == "post" ? 10 : 20) + (team.Length > 0 && (Get(e, "name") as string ?? "").Contains(team) ? 0 : 1);
                        rows.Add(new NetRow { Name = Get(e, "shortName") as string ?? "", Value = scores, Sub = (state == "in" ? "Live: " : "") + sum, Change = rank });
                    }
            return rows.OrderBy(r => r.Change).Take(8).ToList();
        }

        // ---------- mutual funds ----------

        static List<Fund> funds;
        static string FundFile { get { return Path.Combine(AppPaths.DataDir, "desktop-funds.json"); } }

        public static List<Fund> FundList
        {
            get
            {
                if (funds != null) return funds;
                try { if (File.Exists(FundFile)) funds = new JavaScriptSerializer().Deserialize<List<Fund>>(File.ReadAllText(FundFile, Encoding.UTF8)); }
                catch (Exception e)
                {
                    Program.Log("Funds file: " + e.Message);
                    try { File.Copy(FundFile, FundFile + ".damaged", true); } catch (Exception x) { Program.Log(x.Message); }
                }
                return funds ?? (funds = new List<Fund>()); // empty until the person adds their own
            }
        }
        public static int FundVersion;
        public static void SaveFunds()
        {
            FundVersion++;
            try { Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteText(FundFile, new JavaScriptSerializer().Serialize(FundList), Encoding.UTF8); }
            catch (Exception e) { Program.Log("Funds save: " + e.Message); }
        }

        static string Plain(string s)
        {
            var words = new string((s ?? "").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Where(w => w != "fund" && w != "direct" && w != "plan" && w != "growth" && w != "option");
            return string.Join("", words.ToArray());
        }

        // AMFI lines: code;isin;isin;name;plan;option;nav;date. Only Direct plan, Growth option is matched.
        static List<NetRow> FetchFunds()
        {
            var want = FundList.ToArray().Select(f => new { Fund = f, Key = Plain(f.Name) }).Where(x => x.Key.Length > 0).ToList();
            var rows = new List<NetRow>();
            using (var text = new StringReader(NetFeed.Download("https://portal.amfiindia.com/spages/NAVAll.txt")))
            {
                string line;
                while ((line = text.ReadLine()) != null)
                {
                    string[] p = line.Split(';');
                    if (p.Length < 8 || p[4].IndexOf("Direct", StringComparison.OrdinalIgnoreCase) < 0 || p[5].IndexOf("Growth", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string key = Plain(p[3]); double nav;
                    foreach (var w in want)
                        if (w.Key == key && double.TryParse(p[6], NumberStyles.Float, Inv, out nav))
                        {
                            w.Fund.Live = nav; w.Fund.NavDate = p[7].Trim();
                            rows.Add(new NetRow { Name = w.Fund.Name, Value = p[6], Sub = p[7].Trim() });
                        }
                }
            }
            SaveFunds();
            return rows;
        }

        public static string Rupees(double v) { return "₹" + v.ToString("#,##0", India); }

        // Sums over the funds that have both numbers, so gain compares like with like.
        public static void Totals(out double invested, out double value, out double gain)
        {
            invested = FundList.Sum(f => f.Invested); value = FundList.Sum(f => f.Value);
            gain = FundList.Where(f => f.Invested > 0 && f.Value > 0).Sum(f => f.Value - f.Invested);
        }
    }

    static partial class DeskArt
    {
        static readonly Color MusicRed = Color.FromArgb(250, 45, 72);

        static string Percent(double c) { return (c >= 0 ? "+" : "") + c.ToString("0.00", Inv) + "%"; }

        static string SignatureNet(DeskItem i)
        {
            NetFeed f = DeskNet.Of(i.Type);
            return f.Signature + UserRegion.Code + DeskNet.FundVersion + (i.Type == "stocks" ? SetCfg.Get("desktop-widget-stock-symbols") : "");
        }

        // The off screen: what is missing, and the button that switches this one widget on.
        static bool NetOff(Graphics g, NetFeed f, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            if (f.Online || f.Cache.Rows.Count > 0) return false;
            float mid = r.Height / 2;
            T(g, !NetCfg.Allowed ? "Internet is off" : f.On ? (f.Failed ? "Offline" : "Loading...") : "Off", 18, true, Dim, 8, mid - 34, r.Width - 16, 26, StringAlignment.Center);
            T(g, !NetCfg.Allowed ? "Allow it in Settings" : "Needs the internet", 11.5f, false, Dim, 8, mid - 4, r.Width - 16, 18, StringAlignment.Center);
            if (NetCfg.Allowed && !f.On) Pill(g, hits, new RectangleF(r.Width / 2 - 50, mid + 22, 100, 30), "Turn on", true, () => { f.On = true; f.Want(true); });
            return true;
        }

        static void Quotes(Graphics g, RectangleF a, List<NetRow> rows, int most, float row)
        {
            float y = a.Y;
            foreach (NetRow q in rows.Take(most))
            {
                Color c = q.Change >= 0 ? Green : Red;
                if (a.Width < 200)
                {
                    T(g, q.Name, 11.5f, true, Ink, a.X, y, 74, 17);
                    T(g, q.Value, 11.5f, false, Ink, a.X + 52, y, a.Width - 52, 17, StringAlignment.Far);
                    T(g, Percent(q.Change), 10, true, c, a.X + 52, y + 15, a.Width - 52, 14, StringAlignment.Far);
                }
                else
                {
                    T(g, q.Name, 14, true, Ink, a.X, y, 120, row - 4);
                    T(g, q.Value, 13.5f, false, Ink, a.X + 100, y, a.Width - 186, row - 4, StringAlignment.Far);
                    Fill(g, c, new RectangleF(a.Right - 74, y + (row - 4) / 2 - 11, 74, 22), 7);
                    T(g, Percent(q.Change), 11.5f, true, Color.White, a.Right - 74, y, 74, row - 4, StringAlignment.Center);
                }
                y += row;
            }
        }

        static void DrawNet(Graphics g, DeskItem i, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            NetFeed f = DeskNet.Of(i.Type);
            int size = i.Size;
            Header(g, f.Name, i.Type == "gold" ? Orange : i.Type == "cricket" ? Green : i.Type == "funds" ? Blue : Ink, r.Width);
            if (i.Type == "funds") { if (!UserRegion.Funds) { FundsElsewhere(g, r); return; } FundTile(g, r, size); return; }
            if (NetOff(g, f, r, hits)) return;
            List<NetRow> rows = f.Cache.Rows;
            if (size > 0) T(g, f.Stamp, 10.5f, false, Dim, r.Width / 2 - 40, 13, r.Width / 2 + 24, 16, StringAlignment.Far);
            if (i.Type == "stocks")
                Quotes(g, new RectangleF(16, 36, r.Width - 32, r.Height - 44), rows, size == 0 ? 4 : size == 1 ? 4 : 8, size == 0 ? 31 : size == 1 ? 31 : 38);
            else if (i.Type == "gold") GoldBody(g, r, rows, size);
            else
            {
                if (rows.Count == 0) return;
                int most = size == 2 ? 4 : 1;
                float y = 34;
                foreach (NetRow m in rows.Take(most))
                {
                    string[] s = m.Value.Split('\n');
                    if (size == 0)
                    {
                        T(g, m.Name, 12, true, Ink, 16, 34, 134, 17);
                        for (int k = 0; k < s.Length; k++) T(g, s[k], 12.5f, false, Ink, 16, 56 + k * 20, 134, 18);
                        Para(g, m.Sub, 11, m.Change < 10 ? Red : Dim, new RectangleF(16, 102, 134, 54));
                    }
                    else
                    {
                        T(g, m.Name, 13, true, Ink, 16, y, 120, 18);
                        for (int k = 0; k < s.Length; k++) T(g, s[k], 13, false, Ink, 130, y + k * 19, 198, 18, StringAlignment.Far);
                        float under = size == 1 ? y + 46 : y + 40;
                        T(g, m.Sub, 11, false, m.Change < 10 ? Red : Dim, 16, under, 312, 16);
                        y += 76;
                    }
                }
            }
            if (size == 0 && i.Type == "gold") T(g, (rows.Count > 0 && rows[0].Sub == "approximate" ? "Approx. · " : "") + f.Stamp, 9.5f, false, Dim, 14, 144, 178, 14);
        }

        static void GoldBody(Graphics g, RectangleF r, List<NetRow> rows, int size)
        {
            for (int k = 0; k < rows.Count; k++)
            {
                NetRow q = rows[k];
                float x = size == 1 ? 16 + k * 162 : 16, y = size == 0 ? 34 + k * 52 : size == 1 ? 46 : 52 + k * 104;
                if (size == 2) Fill(g, Faint, new RectangleF(14, y - 8, r.Width - 28, 94), 16);
                T(g, q.Name + " per " + UserRegion.Now.GoldUnit, 11.5f, true, Dim, size == 2 ? x + 12 : x, y, 150, 16);
                T(g, q.Value, size == 2 ? 36 : size == 1 ? 25 : 21, false, Ink, size == 2 ? x + 10 : x - 1, y + 17, size == 1 ? 156 : r.Width - 28, size == 2 ? 44 : 30);
                if (size > 0) T(g, Percent(q.Change) + " today", 11.5f, true, q.Change >= 0 ? Green : Red, size == 2 ? x + 12 : x, y + (size == 2 ? 63 : 52), 150, 16);
            }
            if (size > 0) T(g, DeskNet.GoldNote(rows), 10.5f, false, Dim, 16, r.Height - 24, r.Width - 32, 16);
        }

        static void SipTag(Graphics g, float x, float y)
        {
            Fill(g, Color.FromArgb(60, Blue), new RectangleF(x, y, 28, 15), 5);
            T(g, "SIP", 9, true, Blue, x, y, 28, 15, StringAlignment.Center);
        }

        // Every size lists the funds; amounts join in once units and money are typed in.
        static void FundTile(Graphics g, RectangleF r, int size)
        {
            double invested, value, gain;
            DeskNet.Totals(out invested, out value, out gain);
            List<Fund> l = DeskNet.FundList;
            if (l.Count == 0) { T(g, "Click to add a fund", 13, false, Dim, 16, r.Height / 2 - 10, r.Width - 32, 20); return; }
            if (size == 2)
            {
                T(g, "Current value", 10.5f, false, Dim, 16, 34, 150, 15);
                T(g, value > 0 ? DeskNet.Rupees(value) : "-", 24, false, Ink, 15, 48, 154, 30);
                T(g, "Invested", 10.5f, false, Dim, 180, 34, 150, 15);
                T(g, invested > 0 ? DeskNet.Rupees(invested) : "-", 24, false, Ink, 179, 48, 154, 30);
                if (invested > 0 && value > 0) T(g, (gain >= 0 ? "+" : "-") + DeskNet.Rupees(Math.Abs(gain)), 13, true, gain >= 0 ? Green : Red, 16, 80, 150, 18);
                else T(g, "Click to add units and amounts", 10.5f, false, Dim, 16, 82, 310, 15);
            }
            else if (value > 0) T(g, DeskNet.Rupees(value), 11.5f, true, gain >= 0 ? Green : Red, r.Width / 2, 13, r.Width / 2 - 16, 16, StringAlignment.Far);
            float y = size == 2 ? 108 : 34, row = size == 2 ? 54 : 31;
            foreach (Fund f in l.Take(4))
            {
                string nav = f.Price > 0 ? "NAV " + f.Price.ToString("0.00", Inv) : DeskNet.Funds.On ? "NAV not set" : "Live NAV is off", worth = f.Value > 0 ? DeskNet.Rupees(f.Value) : "";
                if (size == 0)
                {
                    T(g, f.Name, 11, true, Ink, 16, y, 136, 15);
                    T(g, nav, 10, false, Dim, 16, y + 15, 80, 13);
                    T(g, worth, 10, true, Ink, 80, y + 15, 70, 13, StringAlignment.Far);
                }
                else
                {
                    T(g, f.Name, size == 1 ? 12 : 13, true, Ink, 16, y, size == 1 ? 232 : 270, 17);
                    if (f.Sip) SipTag(g, size == 1 ? 300 : 298, y + (size == 1 ? 6 : 2));
                    T(g, nav, 10.5f, false, Dim, 16, y + (size == 1 ? 15 : 20), 130, 14);
                    T(g, worth, size == 1 ? 11 : 12, true, Ink, 150, y + (size == 1 ? 15 : 20), size == 1 ? 140 : 178, 14, StringAlignment.Far);
                }
                y += row;
            }
        }

        static void FundsElsewhere(Graphics g, RectangleF r)
        {
            T(g, "India only", 18, true, Dim, 8, r.Height / 2 - 24, r.Width - 16, 26, StringAlignment.Center);
            Para(g, "Fund prices come from India's AMFI file. Change the region in Settings.", 11.5f, Dim, new RectangleF(r.Width / 2 - 70, r.Height / 2 + 8, 144, 48));
        }

        // ---------- large views ----------

        // Switch, interval, refresh and the time of the last values, along the bottom.
        static void NetBar(Graphics g, NetFeed f, List<KeyValuePair<RectangleF, Action>> hits)
        {
            T(g, f.Stamp + "  ·  " + f.Source + (NetCfg.Allowed ? "" : "  ·  allow internet in Settings"), 11.5f, false, Dim, 28, 482, 464, 18);
            Switch(g, hits, new RectangleF(28, 508, 90, 34), "Online", f.On, () => { f.On = !f.On; f.Want(true); });
            Pill(g, hits, new RectangleF(146, 508, 110, 34), "Every " + (f.Minutes < 60 ? f.Minutes + " min" : f.Minutes / 60 + " h"), false, () => f.Minutes = f.Choices[(Array.IndexOf(f.Choices, f.Minutes) + 1) % f.Choices.Length], 12);
            Pill(g, hits, new RectangleF(264, 508, 100, 34), "Refresh", false, () => f.Want(true), 12);
        }

        static void StocksView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            NetFeed f = DeskNet.Stocks;
            if (f.Cache.Rows.Count == 0) T(g, !NetCfg.Allowed ? "Allow internet features in Settings" : f.On ? (f.Failed ? "Offline" : "Loading...") : "Switch it on below", 16, false, Dim, 28, 250, 464, 24, StringAlignment.Center);
            Quotes(g, new RectangleF(28, 62, 464, 410), f.Cache.Rows, 8, 51);
            NetBar(g, f, hits);
            Pill(g, hits, new RectangleF(372, 508, 120, 34), "Symbols", false, () => After(() =>
            {
                string s = RenameBox.Show(string.Join(", ", DeskNet.Symbols.ToArray()), "Symbols, comma separated");
                if (s != null) { SetCfg.Set("desktop-widget-stock-symbols", s.Trim().Length == 0 ? null : s.Replace("=X", "").Replace("=", ""), false); f.Want(true); }
            }), 12);
        }

        static void GoldView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            NetFeed f = DeskNet.Gold;
            int k = 0;
            foreach (NetRow q in f.Cache.Rows)
            {
                float y = 70 + k++ * 170;
                Fill(g, Faint, new RectangleF(28, y, 464, 154), 22);
                T(g, q.Name + " gold per " + UserRegion.Now.GoldUnit + "  ·  " + q.Sub, 14, true, Orange, 48, y + 16, 420, 22);
                T(g, q.Value, 60, false, Ink, 44, y + 46, 440, 74);
                T(g, Percent(q.Change) + " today", 14, true, q.Change >= 0 ? Green : Red, 48, y + 122, 300, 20);
            }
            if (f.Cache.Rows.Count == 0) T(g, !NetCfg.Allowed ? "Allow internet features in Settings" : f.On ? (f.Failed ? "Offline" : "Loading...") : "Switch it on below", 16, false, Dim, 28, 250, 464, 24, StringAlignment.Center);
            Para(g, DeskNet.GoldNote(f.Cache.Rows) + ". Shop bills add making charges.", 12, Dim, new RectangleF(28, 420, 464, 42));
            NetBar(g, f, hits);
        }

        static void CricketView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            NetFeed f = DeskNet.Cricket;
            float y = 56;
            foreach (NetRow m in f.Cache.Rows.Take(5))
            {
                Fill(g, Faint, new RectangleF(24, y, 472, 78), 16);
                T(g, m.Name, 14, true, Ink, 40, y + 8, 180, 20);
                string[] s = m.Value.Split('\n');
                for (int k = 0; k < s.Length; k++) T(g, s[k], 14, false, Ink, 190, y + 8 + k * 20, 292, 20, StringAlignment.Far);
                T(g, m.Sub, 11.5f, false, m.Change < 10 ? Red : Dim, 40, y + 52, 442, 18);
                y += 84;
            }
            if (f.Cache.Rows.Count == 0) T(g, !NetCfg.Allowed ? "Allow internet features in Settings" : f.On ? (f.Failed ? "Offline" : "Loading...") : "Switch it on below", 16, false, Dim, 28, 250, 464, 24, StringAlignment.Center);
            NetBar(g, f, hits);
        }

        static void Ask(string current, string title, Action<string> done)
        {
            After(() => { string s = RenameBox.Show(current, title); if (s != null) { done(s.Trim()); DeskNet.SaveFunds(); } });
        }

        static double Number(string s) { double v; return double.TryParse(s.Replace(",", "").Replace("₹", ""), NumberStyles.Float, Inv, out v) && v >= 0 && v < 1e12 ? v : 0; }

        static void Cell(Graphics g, List<KeyValuePair<RectangleF, Action>> hits, RectangleF r, string label, string value, Action a)
        {
            Fill(g, Faint, r, 9);
            T(g, label, 9.5f, false, Dim, r.X + 8, r.Y + 2, r.Width - 12, 13);
            T(g, value, 12.5f, false, Ink, r.X + 8, r.Y + 15, r.Width - 12, 17);
            Hit(hits, r, a);
        }

        static void FundsView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            if (!UserRegion.Funds) { FundsElsewhere(g, new RectangleF(0, 0, 520, 560)); return; }
            double invested, value, gain;
            DeskNet.Totals(out invested, out value, out gain);
            T(g, "Invested " + (invested > 0 ? DeskNet.Rupees(invested) : "-") + "    Current " + (value > 0 ? DeskNet.Rupees(value) : "-"), 15, true, Ink, 28, 50, 360, 22);
            if (invested > 0 && value > 0) T(g, (gain >= 0 ? "+" : "-") + DeskNet.Rupees(Math.Abs(gain)), 15, true, gain >= 0 ? Green : Red, 372, 50, 120, 22, StringAlignment.Far);
            float y = 80;
            foreach (Fund item in DeskNet.FundList.Take(6))
            {
                Fund f = item;
                var name = new RectangleF(28, y, 372, 20);
                T(g, f.Name, 13, false, Ink, name.X, y, name.Width, 20);
                Hit(hits, name, () => Ask(f.Name, "Fund name (empty removes it)", s => { if (s.Length == 0) DeskNet.FundList.Remove(f); else { f.Name = s; f.Live = 0; } }));
                var sip = new RectangleF(440, y + 1, 52, 18);
                Fill(g, f.Sip ? Color.FromArgb(70, Blue) : Faint, sip, 6);
                T(g, "SIP", 10, true, f.Sip ? Blue : Dim, sip.X, sip.Y, sip.Width, sip.Height, StringAlignment.Center);
                Hit(hits, sip, () => { f.Sip = !f.Sip; DeskNet.SaveFunds(); });
                Cell(g, hits, new RectangleF(28, y + 23, 110, 34), "Units", f.Units > 0 ? f.Units.ToString("0.###", Inv) : "Set", () => Ask(f.Units > 0 ? f.Units.ToString(Inv) : "", "Units held", s => f.Units = Number(s)));
                bool live = DeskNet.Funds.On && f.Live > 0;
                Cell(g, hits, new RectangleF(144, y + 23, 110, 34), live ? "NAV " + f.NavDate : "NAV", f.Price > 0 ? f.Price.ToString("0.00##", Inv) : "Set", () => Ask(f.Nav > 0 ? f.Nav.ToString(Inv) : "", "NAV (typed by hand)", s => f.Nav = Number(s)));
                Cell(g, hits, new RectangleF(260, y + 23, 110, 34), "Invested", f.Invested > 0 ? DeskNet.Rupees(f.Invested) : "Set", () => Ask(f.Invested > 0 ? f.Invested.ToString(Inv) : "", "Amount invested", s => f.Invested = Number(s)));
                T(g, "Value", 9.5f, false, Dim, 376, y + 25, 116, 13, StringAlignment.Far);
                T(g, f.Value > 0 ? DeskNet.Rupees(f.Value) : "-", 13, true, Ink, 376, y + 38, 116, 17, StringAlignment.Far);
                y += 66;
            }
            NetBar(g, DeskNet.Funds, hits);
            if (DeskNet.FundList.Count < 6)
                Pill(g, hits, new RectangleF(372, 508, 120, 34), "Add fund", true, () => Ask("", "Fund name (Direct, Growth)", s => { if (s.Length > 0) DeskNet.FundList.Add(new Fund { Name = s, Sip = true }); }), 12);
        }

        // ---------- Apple Music style player ----------

        static string Clockish(double s) { return (int)(s / 60) + ":" + ((int)s % 60).ToString("00"); }

        static void Progress(Graphics g, RectangleF r, Color back, Color front, List<KeyValuePair<RectangleF, Action>> hits, bool times)
        {
            MediaTimeline t = MediaFeed.Timeline;
            double pos = t == null ? 0 : t.Now, dur = t == null ? 0 : t.Duration;
            Fill(g, back, r, r.Height / 2);
            if (dur > 0) Fill(g, front, new RectangleF(r.X, r.Y, Math.Max(r.Height, (float)(r.Width * pos / dur)), r.Height), r.Height / 2);
            if (times && dur > 0)
            {
                T(g, Clockish(pos), 10.5f, false, back.GetBrightness() > 0.9f ? Color.FromArgb(210, 255, 255, 255) : Dim, r.X, r.Bottom + 3, 60, 15);
                T(g, "-" + Clockish(dur - pos), 10.5f, false, back.GetBrightness() > 0.9f ? Color.FromArgb(210, 255, 255, 255) : Dim, r.Right - 60, r.Bottom + 3, 60, 15, StringAlignment.Far);
            }
            if (t == null || !t.CanSeek || hits == null) return;
            const int Parts = 24;
            for (int k = 0; k < Parts; k++)
            {
                double at = (k + 0.5) / Parts;
                Hit(hits, new RectangleF(r.X + r.Width * k / Parts, r.Y - 6, r.Width / Parts, r.Height + 12), () => MediaFeed.Seek(at * dur));
            }
        }

        static void Note(Graphics g, float cx, float cy, float k, Color c)
        {
            Dot(g, c, cx - 11 * k, cy + 12 * k, 6 * k);
            Dot(g, c, cx + 11 * k, cy + 8 * k, 6 * k);
            using (var pen = new Pen(c, 3.2f * k))
            using (var beam = new Pen(c, 6 * k))
            {
                g.DrawLine(pen, cx - 6.5f * k, cy + 12 * k, cx - 6.5f * k, cy - 12 * k);
                g.DrawLine(pen, cx + 15.5f * k, cy + 8 * k, cx + 15.5f * k, cy - 16 * k);
                g.DrawLine(beam, cx - 8 * k, cy - 11 * k, cx + 17 * k, cy - 15 * k);
            }
        }

        static void AlbumArt(Graphics g, MediaInfo m, RectangleF art, float radius)
        {
            if (m != null && m.Art != null)
                try { Picture(g, m.Art, art, radius, true); return; }
                catch (Exception) { } // the picture can be replaced while it is read
            using (GraphicsPath p = Layered.RoundedRect(art, radius))
            using (var b = new LinearGradientBrush(art, Color.FromArgb(251, 92, 116), Color.FromArgb(250, 35, 59), 90f)) g.FillPath(b, p);
            Note(g, art.X + art.Width / 2, art.Y + art.Height / 2, art.Width / 76f, Color.White);
        }

        static void Controls(Graphics g, float cx, float cy, float k, float apart, bool playing, Color c, List<KeyValuePair<RectangleF, Action>> hits)
        {
            var own = new List<KeyValuePair<RectangleF, Action>>();
            using (var b = new SolidBrush(c))
            {
                if (playing) { g.FillRectangle(b, cx - 7 * k, cy - 9 * k, 5 * k, 18 * k); g.FillRectangle(b, cx + 2 * k, cy - 9 * k, 5 * k, 18 * k); }
                else g.FillPolygon(b, new[] { new PointF(cx - 6 * k, cy - 10 * k), new PointF(cx + 10 * k, cy), new PointF(cx - 6 * k, cy + 10 * k) });
                foreach (int dir in new[] { -1, 1 })
                    for (int n = 0; n < 2; n++)
                    {
                        float at = cx + dir * apart + dir * (n * 8 - 8) * k;
                        g.FillPolygon(b, new[] { new PointF(at, cy - 6.5f * k), new PointF(at + dir * 8 * k, cy), new PointF(at, cy + 6.5f * k) });
                    }
            }
            Action[] act = { MediaFeed.Previous, MediaFeed.TogglePlayPause, MediaFeed.Next };
            for (int n = 0; n < 3; n++)
            {
                Action a = act[n];
                Hit(hits, new RectangleF(cx + (n - 1) * apart - 19, cy - 17, 38, 34), () => System.Threading.Tasks.Task.Run(a));
            }
        }

        static void AppleMusic(Graphics g, DeskItem i, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            MediaInfo m = MacDock.Feed.Media;
            string title = m == null ? "Not Playing" : m.Title, artist = m == null ? "Nothing playing yet" : m.Artist;
            bool playing = m != null && m.Playing;
            var faint = Color.FromArgb(50, Ink);
            if (m != null && !DeskExpand.Enabled) // nothing to expand into: the cover and title open the app
            {
                if (i.Size == 0) OpenOn(hits, new RectangleF(14, 14, 64, 64), new RectangleF(14, 83, 140, 32));
                else if (i.Size == 1) OpenOn(hits, new RectangleF(14, 14, 136, 136), new RectangleF(164, 28, 136, 41));
                else OpenOn(hits, new RectangleF(66, 16, 212, 212), new RectangleF(20, 236, 304, 40));
            }
            if (i.Size == 0)
            {
                AlbumArt(g, m, new RectangleF(14, 14, 64, 64), 10);
                Note(g, 136, 30, 0.5f, MusicRed);
                T(g, title, 12.5f, true, Ink, 14, 83, 140, 17);
                T(g, artist, 11, false, MusicRed, 14, 100, 140, 15);
                Progress(g, new RectangleF(14, 120, 136, 4), faint, MusicRed, null, false);
                Controls(g, 82, 143, 0.75f, 42, playing, Ink, hits);
            }
            else if (i.Size == 1)
            {
                AlbumArt(g, m, new RectangleF(14, 14, 136, 136), 14);
                Note(g, 316, 28, 0.5f, MusicRed);
                T(g, title, 15, true, Ink, 164, 28, 136, 22); // stops short of the note badge at the top right
                T(g, artist, 12.5f, false, MusicRed, 164, 51, 164, 18);
                Progress(g, new RectangleF(166, 80, 162, 5), faint, MusicRed, hits, true);
                Controls(g, 247, 130, 0.95f, 50, playing, MusicRed, hits);
            }
            else
            {
                AlbumArt(g, m, new RectangleF(66, 16, 212, 212), 16);
                T(g, title, 16, true, Ink, 20, 236, 304, 22, StringAlignment.Center);
                T(g, artist, 13, false, MusicRed, 20, 258, 304, 18, StringAlignment.Center);
                Progress(g, new RectangleF(24, 282, 296, 5), faint, MusicRed, hits, false);
                Controls(g, 172, 314, 1.05f, 70, playing, MusicRed, hits);
            }
        }

        static void AppleMusicView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            MediaInfo m = MacDock.Feed.Media;
            T(g, "Apple Music", 13, true, MusicRed, 420, 24, 80, 18, StringAlignment.Far);
            AlbumArt(g, m, new RectangleF(100, 56, 320, 320), 20);
            if (m != null) OpenOn(hits, new RectangleF(100, 56, 320, 320), new RectangleF(40, 386, 440, 52));
            T(g, m == null ? "Not Playing" : m.Title, 21, true, Ink, 40, 386, 440, 28, StringAlignment.Center);
            T(g, m == null ? "" : m.Artist, 15, false, MusicRed, 40, 416, 440, 22, StringAlignment.Center);
            Progress(g, new RectangleF(60, 450, 400, 6), Color.FromArgb(50, Ink), MusicRed, hits, true);
            Controls(g, 260, 514, 1.4f, 96, m != null && m.Playing, MusicRed, hits);
        }
    }
}
