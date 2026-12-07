// The two cards that can use the internet, both off until switched on:
// Watchlist (island-stocks, default off): prices from Yahoo Finance's public chart address, every 5 minutes while seen.
// Translate and currency (island-translate): a small phrase table works offline; "island-online-translate" (default
// off) allows MyMemory translation and ExchangeRate-API rates (IslandCalc). Symbols: island-stock-symbols.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    static class Watchlist
    {
        public sealed class Quote { public string Symbol, Currency; public double Price, Change; }
        public static bool On { get { return SetCfg.GetBool("island-stocks", false); } } // the card shows
        public static bool Online { get { return On && NetCfg.Allowed; } }
        public const string DefaultSymbols = "AAPL, MSFT, BTC-USD";
        public static volatile Quote[] Quotes = new Quote[0];
        public static volatile string Error;
        static DateTime tried = DateTime.MinValue;
        static string triedFor;
        static int busy;

        public static string[] Symbols
        {
            get
            {
                return (SetCfg.Get("island-stock-symbols") ?? string.Join(", ", UserRegion.Now.Stocks.Split(',').Take(3).ToArray())).Split(',').Select(s => s.Trim().ToUpperInvariant())
                    .Where(s => s.Length > 0 && s.Length <= 15).Take(3).ToArray();
            }
        }

        // Called while the card is drawn. Does nothing unless the watchlist is switched on.
        public static void Want()
        {
            if (!Online) return;
            string[] symbols = Symbols;
            string key = string.Join(",", symbols);
            if (key == triedFor && (DateTime.Now - tried).TotalMinutes < 5) return;
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            tried = DateTime.Now; triedFor = key;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var found = new List<Quote>();
                    foreach (string s in symbols)
                        try { found.Add(Fetch(s)); }
                        catch (Exception ex) { Program.Log("Watchlist " + s + ": " + ex.Message); }
                    Quotes = found.ToArray();
                    Error = found.Count == 0 ? "No prices (offline, or unknown symbols)" : null;
                }
                finally { Interlocked.Exchange(ref busy, 0); }
            });
        }

        static Quote Fetch(string symbol)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create("https://query1.finance.yahoo.com/v8/finance/chart/" + Uri.EscapeDataString(symbol) + "?range=1d&interval=1d");
            q.Timeout = 8000;
            q.UserAgent = "MacDock";
            string json;
            using (var r = q.GetResponse())
            using (var s = new StreamReader(r.GetResponseStream())) json = s.ReadToEnd();
            var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
            var chart = (Dictionary<string, object>)root["chart"];
            var meta = (Dictionary<string, object>)((Dictionary<string, object>)((object[])chart["result"])[0])["meta"];
            double price = Convert.ToDouble(meta["regularMarketPrice"], CultureInfo.InvariantCulture);
            double prev = meta.ContainsKey("chartPreviousClose") ? Convert.ToDouble(meta["chartPreviousClose"], CultureInfo.InvariantCulture) : price;
            return new Quote { Symbol = symbol, Currency = meta.ContainsKey("currency") ? meta["currency"] as string : "", Price = price, Change = prev > 0 ? (price - prev) / prev * 100 : 0 };
        }
    }

    static class Phrases
    {
        public static readonly string[] Languages = { "Spanish", "French", "German", "Italian", "Hindi" };
        static readonly string[,] table =
        {
            { "hello", "Hola", "Bonjour", "Hallo", "Ciao", "Namaste" },
            { "goodbye", "Adiós", "Au revoir", "Auf Wiedersehen", "Arrivederci", "Alvida" },
            { "please", "Por favor", "S'il vous plaît", "Bitte", "Per favore", "Kripya" },
            { "thank you", "Gracias", "Merci", "Danke", "Grazie", "Dhanyavaad" },
            { "yes", "Sí", "Oui", "Ja", "Sì", "Haan" },
            { "no", "No", "Non", "Nein", "No", "Nahin" },
            { "sorry", "Lo siento", "Désolé", "Entschuldigung", "Mi dispiace", "Maaf kijiye" },
            { "good morning", "Buenos días", "Bonjour", "Guten Morgen", "Buongiorno", "Suprabhat" },
            { "good night", "Buenas noches", "Bonne nuit", "Gute Nacht", "Buonanotte", "Shubh ratri" },
            { "how are you", "¿Cómo estás?", "Comment ça va ?", "Wie geht's?", "Come stai?", "Aap kaise hain?" },
            { "how much is this", "¿Cuánto cuesta?", "C'est combien ?", "Was kostet das?", "Quanto costa?", "Yeh kitne ka hai?" },
            { "where is the toilet", "¿Dónde está el baño?", "Où sont les toilettes ?", "Wo ist die Toilette?", "Dov'è il bagno?", "Shauchalay kahan hai?" },
            { "help", "Ayuda", "Au secours", "Hilfe", "Aiuto", "Madad" },
            { "water", "Agua", "Eau", "Wasser", "Acqua", "Paani" },
        };
        public static string Lookup(string text, int language)
        {
            string t = (text ?? "").Trim().TrimEnd('?', '!', '.').ToLowerInvariant();
            for (int i = 0; i < table.GetLength(0); i++) if (table[i, 0] == t) return table[i, language + 1];
            return null;
        }
        public static string English(int i) { return table[i, 0]; }
        public static int Count { get { return table.GetLength(0); } }
    }

    sealed partial class IslandForm
    {
        static bool TranslateCardOn { get { return SetCfg.GetBool("island-translate", true); } }
        static bool OnlineTranslate { get { return NetCfg.Translate; } }
        static int phraseAt, phraseLang;

        void RegisterOnlineCards()
        {
            More("watchlist", 74, () => Watchlist.On, DrawWatchCard);
            More("translate", 75, () => TranslateCardOn, DrawTranslateCard);
            IslandSheet.Register("translate", () => new TranslateView());
        }

        void DrawWatchCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            Watchlist.Want();
            CardHeader(c, r, "converter", "Watchlist  ·  online", SysGreen);
            Watchlist.Quote[] q = Watchlist.Quotes;
            if (!Watchlist.Online) { CardText(c, NetCfg.Blocked, bodyFont, Secondary, r.Left + 18, r.Top + 38 * s, r.Width - 36, 20 * s); return; }
            if (q.Length == 0) { CardText(c, Watchlist.Error ?? "Getting prices…", bodyFont, Secondary, r.Left + 18, r.Top + 38 * s, r.Width - 36, 20 * s); return; }
            for (int i = 0; i < q.Length && i < 3; i++)
            {
                float y = r.Top + (26 + i * 21) * s;
                Color move = q[i].Change >= 0 ? SysGreen : SysRed;
                CardText(c, q[i].Symbol, boldFont, Color.White, r.Left + 18, y, r.Width * 0.35f, 20 * s);
                CardText(c, q[i].Price.ToString("#,##0.00") + " " + q[i].Currency, bodyFont, Color.White, r.Left + r.Width * 0.38f, y, r.Width * 0.36f, 20 * s, StringAlignment.Far);
                CardText(c, (q[i].Change >= 0 ? "+" : "") + q[i].Change.ToString("0.00") + "%", boldFont, move, r.Right - 18 - 70 * s, y, 70 * s, 20 * s, StringAlignment.Far);
            }
        }

        void DrawTranslateCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            CardHeader(c, r, "book", OnlineTranslate ? "Translate and currency  ·  online" : "Phrasebook  ·  offline", SysBlue);
            CardText(c, Phrases.English(phraseAt), nameFont, Secondary, r.Left + 18, r.Top + 27 * s, r.Width - 36, 18 * s);
            CardText(c, Phrases.Lookup(Phrases.English(phraseAt), phraseLang), boldFont, Color.White, r.Left + 18, r.Top + 45 * s, r.Width - 36, 20 * s);
            float right = r.Right - 18, cy = r.Top + 76 * s;
            CardButton(c, right, cy, 62 * s, 22 * s, "Type", () => ExpandCard("translate"));
            CardButton(c, right - 68 * s, cy, 62 * s, 22 * s, "Next", () => phraseAt = (phraseAt + 1) % Phrases.Count);
            CardButton(c, r.Left + 18 + 82 * s, cy, 82 * s, 22 * s, Phrases.Languages[phraseLang], () => phraseLang = (phraseLang + 1) % Phrases.Languages.Length);
            ExpandTap("translate", r);
        }

        // Type a phrase, or an amount like "100 usd to inr". Return translates.
        internal sealed class TranslateView : SheetView
        {
            public override string Title { get { return "Translate"; } }
            public override string Symbol { get { return "book"; } }
            public override Color Tint { get { return SysBlue; } }
            readonly LineInput input = new LineInput(120);
            string text { get { return input.Text; } }
            string answer = "", note = "";
            public override int RefreshMs { get { return 530; } }
            Action onRates;

            public override void Opened()
            {
                onRates = () => { try { S.BeginInvoke((Action)(() => { if (LooksLikeMoney) Go(); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
                IslandCalc.Updated += onRates;
            }
            public override void Closed() { if (onRates != null) IslandCalc.Updated -= onRates; onRates = null; }

            bool LooksLikeMoney { get { return text.Length > 0 && (char.IsDigit(text[0]) || "$€£₹¥".IndexOf(text[0]) >= 0); } }

            public override void Typed(char ch) { input.Type(ch); answer = note = ""; S.Changed(); }

            public override bool Key(Keys key)
            {
                if (key == Keys.Enter) { Go(); return true; }
                string before = text;
                if (!input.Key(key)) return false;
                if (text != before) answer = note = "";
                S.Changed(); return true;
            }

            void Go()
            {
                if (text.Trim().Length == 0) return;
                if (LooksLikeMoney)
                {
                    IslandCalc.NoNetwork = !OnlineTranslate; IslandCalc.Online = OnlineTranslate;
                    try { string n; answer = IslandCalc.Evaluate(text, out n) ?? ""; note = n; }
                    finally { IslandCalc.NoNetwork = IslandCalc.Online = false; }
                    if (answer.Length == 0 && !OnlineTranslate) note = NetCfg.Blocked;
                }
                else
                {
                    string offline = Phrases.Lookup(text, phraseLang);
                    if (offline != null) { answer = offline; note = "Offline phrasebook"; }
                    else if (!OnlineTranslate) { answer = ""; note = "Not in the offline phrasebook. " + NetCfg.Blocked + "."; }
                    else
                    {
                        answer = ""; note = "Translating…";
                        IslandCalc.Online = true;
                        IslandCalc.Translate("translate " + text + " to " + Phrases.Languages[phraseLang].ToLowerInvariant(), (result, why) =>
                        {
                            try { S.BeginInvoke((Action)(() => { answer = result ?? ""; note = why; S.Changed(); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        });
                        IslandCalc.Online = false;
                    }
                }
                S.Changed();
            }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                float s = S.Ds, left = p.Left + 18, w = p.Width - 36, y = p.Top + 4 * s, cw = (w - 32) / 5;
                for (int i = 0; i < Phrases.Languages.Length; i++)
                {
                    int n = i;
                    S.Button(g, new RectangleF(left + i * (cw + 8), y, cw, 28 * s), Phrases.Languages[i], i == phraseLang ? SysBlue : Color.White, a, () => { phraseLang = n; answer = note = ""; S.Changed(); });
                }
                y += 40 * s;
                var box = new RectangleF(left, y, w, 36 * s);
                S.Round(g, box, 12 * s, S.Fill(a));
                input.Draw(g, new RectangleF(box.Left + 14, box.Top, box.Width - 28, box.Height), S.Row, S.White(a), IslandSheet.A(SysBlue, a), S.Gray(a), "A phrase, or 100 usd to inr", true);
                S.AddHit(Rectangle.Round(box), () => { input.Click(S.Pointer.X); S.Changed(); });
                y += 46 * s;
                S.Button(g, new RectangleF(left, y, w, 30 * s), "Translate", SysBlue, a, Go);
                y += 44 * s;
                string result = Typography.Safe(answer);
                if (result.Length > 0)
                {
                    S.Say(g, result, Typography.FontFor(S.TitleFont, result), S.White(a), new RectangleF(left, y, w, 34 * s), StringAlignment.Center);
                    y += 40 * s;
                    S.Button(g, new RectangleF(left + w / 2 - 50 * s, y, 100 * s, 28 * s), "Copy", SysBlue, a, () => { try { Clipboard.SetText(answer); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
                    y += 36 * s;
                }
                S.Say(g, note, S.Caption, S.Gray(a), new RectangleF(left, y, w, 20 * s), StringAlignment.Center);
            }
        }
    }

    sealed partial class SettingsForm
    {
        void OnlineAndSearchSettings()
        {
            Head("Search and translate");
            SetCard c = NewCard();
            HubToggle(c, "Search card (apps, files, maths, units)", "island-search", true);

            c = NewCard();
            HubToggle(c, "Translate and currency card", "island-translate", true);
        }
    }
}
