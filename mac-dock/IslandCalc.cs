// Instant maths, unit and currency answers for the island's calculator box.
// Currency: open.er-api.com (free, no key), rates cached for 12 h in %APPDATA%\MacDock\fx-rates.json.
// Translation: "translate <text> to <language>" via api.mymemory.translated.net (free, no key); sent only on Enter.
// Setting (dock.txt): island-calc, hotkey-island-calc.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace MacDock
{
    static class IslandCalc
    {
        public static bool On { get { return SetCfg.GetBool("island-calc", true); } }
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // The answer for what is typed so far, or null. "note" is a short line under it.
        public static string Evaluate(string input, out string note)
        {
            note = "";
            string s = (input ?? "").Trim().TrimEnd('=', ' ', '?');
            if (s.Length == 0 || s.Length > 200) return null;
            if (TranslateRx.IsMatch(s)) { note = NetCfg.Calc ? "Press Return to translate (sent to MyMemory)" : NetCfg.Blocked; return null; }
            string r = ZoneAnswers.Answer(s, out note) ?? Convert(s, out note);
            if (r != null || note.Length > 0) return r;
            double v;
            if (!Math_(s, out v)) return null;
            return Number(v);
        }

        static string Number(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return null;
            if (v != 0 && (Math.Abs(v) >= 1e15 || Math.Abs(v) < 1e-6)) return v.ToString("0.######E+0", Inv);
            return Math.Round(v, 10).ToString("#,##0.######", Inv);
        }

        // ---------- expressions ----------

        static bool Math_(string s, out double v)
        {
            v = 0;
            string e = s.ToLowerInvariant().Replace(",", "").Replace("×", "*").Replace("÷", "/").Replace("−", "-");
            e = Regex.Replace(e, @"%\s*of\b", "%*");
            e = Regex.Replace(e, @"(?<=[\d)])\s*x\s*(?=[\d(])", "*");
            e = Regex.Replace(e, @"\bmod\b", "m");
            e = e.Replace(" ", "");
            try
            {
                var p = new Parser { S = e };
                bool pct;
                v = p.Sum(out pct);
                return p.I == e.Length && e.Length > 0;
            }
            catch (FormatException) { return false; }
        }

        sealed class Parser
        {
            public string S;
            public int I, Depth;
            char Peek { get { return I < S.Length ? S[I] : '\0'; } }

            public double Sum(out bool pct)
            {
                if (++Depth > 60) throw new FormatException();
                double v = Product(out pct);
                while (Peek == '+' || Peek == '-')
                {
                    char op = S[I++];
                    bool rp;
                    double r = Product(out rp);
                    if (rp) r = v * r; // 50 + 10% = 55
                    v = op == '+' ? v + r : v - r;
                    pct = false;
                }
                Depth--;
                return v;
            }

            double Product(out bool pct)
            {
                double v = Unary(out pct);
                while (Peek == '*' || Peek == '/' || Peek == 'm' || Peek == '(')
                {
                    char op = Peek == '(' ? '*' : S[I++];
                    bool rp;
                    double r = Unary(out rp);
                    v = op == '*' ? v * r : op == '/' ? v / r : v % r;
                    pct = false;
                }
                return v;
            }

            double Unary(out bool pct)
            {
                if (Peek == '-') { I++; if (++Depth > 60) throw new FormatException(); double n = -Unary(out pct); Depth--; return n; }
                if (Peek == '+') I++;
                double v = Primary();
                pct = false;
                if (Peek == '^') { I++; bool rp; v = Math.Pow(v, Unary(out rp)); }
                if (Peek == '%') { I++; v /= 100; pct = true; }
                return v;
            }

            double Primary()
            {
                if (Peek == '(')
                {
                    I++;
                    bool p;
                    double v = Sum(out p);
                    if (Peek == ')') I++; else if (I < S.Length) throw new FormatException();
                    return v;
                }
                if (char.IsLetter(Peek))
                {
                    int a = I;
                    while (char.IsLetter(Peek)) I++;
                    string name = S.Substring(a, I - a);
                    if (name == "pi" || name == "π") return Math.PI;
                    if (name == "e") return Math.E;
                    double x = Primary();
                    switch (name)
                    {
                        case "sqrt": return Math.Sqrt(x);
                        case "abs": return Math.Abs(x);
                        case "round": return Math.Round(x, MidpointRounding.AwayFromZero);
                        case "floor": return Math.Floor(x);
                        case "ceil": return Math.Ceiling(x);
                        case "sin": return Math.Sin(x * Math.PI / 180);
                        case "cos": return Math.Cos(x * Math.PI / 180);
                        case "tan": return Math.Tan(x * Math.PI / 180);
                        case "log": return Math.Log10(x);
                        case "ln": return Math.Log(x);
                        case "rsin": return Math.Sin(x);
                        case "rcos": return Math.Cos(x);
                        case "rtan": return Math.Tan(x);
                        case "sinh": return Math.Sinh(x);
                        case "cosh": return Math.Cosh(x);
                        case "tanh": return Math.Tanh(x);
                        case "fact":
                            if (x < 0 || x > 170 || x != Math.Floor(x)) return double.NaN;
                            double f = 1; for (int k = 2; k <= x; k++) f *= k;
                            return f;

                    }
                    throw new FormatException();
                }
                if (Peek == '√') { I++; return Math.Sqrt(Primary()); }
                int s = I;
                while (char.IsDigit(Peek) || Peek == '.') I++;
                double d;
                if (!double.TryParse(S.Substring(s, I - s), NumberStyles.AllowDecimalPoint, Inv, out d)) throw new FormatException();
                return d;
            }
        }

        // ---------- units ----------

        // name -> (kind, size in the kind's base unit)
        static readonly Dictionary<string, KeyValuePair<string, double>> units = BuildUnits();
        static Dictionary<string, KeyValuePair<string, double>> BuildUnits()
        {
            var d = new Dictionary<string, KeyValuePair<string, double>>();
            Action<string, double, string> u = (kind, size, names) => { foreach (string n in names.Split(',')) d[n] = new KeyValuePair<string, double>(kind, size); };
            u("length", 0.001, "mm,millimeter,millimeters,millimetre,millimetres"); u("length", 0.01, "cm,centimeter,centimeters,centimetre,centimetres");
            u("length", 1, "m,meter,meters,metre,metres"); u("length", 1000, "km,kms,kilometer,kilometers,kilometre,kilometres");
            u("length", 0.0254, "in,inch,inches"); u("length", 0.3048, "ft,foot,feet"); u("length", 0.9144, "yd,yard,yards");
            u("length", 1609.344, "mi,mile,miles"); u("length", 1852, "nmi");
            u("mass", 1e-6, "mg"); u("mass", 0.001, "g,gram,grams"); u("mass", 1, "kg,kgs,kilo,kilos,kilogram,kilograms"); u("mass", 1000, "t,tonne,tonnes");
            u("mass", 0.028349523125, "oz,ounce,ounces"); u("mass", 0.45359237, "lb,lbs,pound,pounds"); u("mass", 6.35029318, "st,stone,stones");
            u("volume", 0.001, "ml"); u("volume", 1, "l,liter,liters,litre,litres"); u("volume", 3.785411784, "gal,gallon,gallons"); u("volume", 0.946352946, "qt,quart,quarts");
            u("volume", 0.473176473, "pt,pint,pints"); u("volume", 0.2365882365, "cup,cups"); u("volume", 0.0295735295625, "floz"); u("volume", 0.01478676478125, "tbsp"); u("volume", 0.00492892159375, "tsp");
            u("speed", 1, "m/s,mps"); u("speed", 1 / 3.6, "km/h,kmh,kph"); u("speed", 0.44704, "mph"); u("speed", 0.514444444, "kn,knot,knots");
            u("area", 1, "m2,sqm"); u("area", 1e6, "km2,sqkm"); u("area", 0.09290304, "ft2,sqft"); u("area", 4046.8564224, "acre,acres"); u("area", 10000, "ha,hectare,hectares");
            u("data", 1, "byte,bytes"); u("data", 0.125, "bit,bits"); u("data", 1e3, "kb"); u("data", 1e6, "mb"); u("data", 1e9, "gb"); u("data", 1e12, "tb");
            u("data", 1024, "kib"); u("data", 1048576, "mib"); u("data", 1073741824, "gib"); u("data", 1099511627776.0, "tib");
            u("time", 0.001, "ms"); u("time", 1, "s,sec,secs,second,seconds"); u("time", 60, "min,mins,minute,minutes"); u("time", 3600, "h,hr,hrs,hour,hours");
            u("time", 86400, "day,days"); u("time", 604800, "week,weeks"); u("time", 31557600, "year,years");
            u("temp", 0, "c,°c,celsius"); u("temp", 1, "f,°f,fahrenheit"); u("temp", 2, "k,kelvin");
            return d;
        }

        static readonly Dictionary<string, string> money = new Dictionary<string, string>
        {
            { "$", "USD" }, { "dollar", "USD" }, { "dollars", "USD" }, { "€", "EUR" }, { "euro", "EUR" }, { "euros", "EUR" }, { "£", "GBP" }, { "pound", "GBP" }, { "pounds", "GBP" }, { "quid", "GBP" },
            { "₹", "INR" }, { "rs", "INR" }, { "rupee", "INR" }, { "rupees", "INR" }, { "¥", "JPY" }, { "yen", "JPY" }, { "yuan", "CNY" }, { "dirham", "AED" }, { "dirhams", "AED" },
        };

        static readonly Regex ConvRx = new Regex(@"^(?<v>.*?)\s*(?<a>[$€£₹¥]|°?[a-z]+(/[a-z]+)?2?)\s+(to|in|into|as|->|=)\s+(?<b>[$€£₹¥]|°?[a-z]+(/[a-z]+)?2?)$");

        static string Convert(string input, out string note)
        {
            note = "";
            string s = input.ToLowerInvariant().Trim();
            s = Regex.Replace(s, @"^([$€£₹¥])\s*([\d.,]+)", "$2 $1"); // $100 -> 100 $
            s = s.Replace("fl oz", "floz");
            Match m = ConvRx.Match(s);
            if (!m.Success) return null;
            string a = m.Groups["a"].Value, b = m.Groups["b"].Value, expr = m.Groups["v"].Value.Trim();
            double v = 1;
            if (expr.Length > 0 && !Math_(expr, out v)) return null;

            KeyValuePair<string, double> ua, ub;
            if (units.TryGetValue(a, out ua) && units.TryGetValue(b, out ub) && ua.Key == ub.Key)
            {
                double r;
                if (ua.Key == "temp")
                {
                    double c = ua.Value == 0 ? v : ua.Value == 1 ? (v - 32) * 5 / 9 : v - 273.15;
                    r = ub.Value == 0 ? c : ub.Value == 1 ? c * 9 / 5 + 32 : c + 273.15;
                }
                else r = v * ua.Value / ub.Value;
                return Number(r) + " " + b;
            }

            string ca = Code(a), cb = Code(b);
            if (ca == null || cb == null) return null;
            Dictionary<string, double> rates = Rates();
            if (rates == null) { note = !MayFetch ? NetCfg.Blocked : fxError ?? "Getting exchange rates…"; return null; }
            double ra, rb;
            if (!rates.TryGetValue(ca, out ra) || !rates.TryGetValue(cb, out rb) || ra <= 0) return null;
            note = "Rates by ExchangeRate-API, " + fxTime.ToString("d MMM h:mm tt");
            return Math.Round(v * rb / ra, 2).ToString("#,##0.00", Inv) + " " + cb;
        }

        static string Code(string s)
        {
            string c;
            if (money.TryGetValue(s, out c)) return c;
            return s.Length == 3 && Regex.IsMatch(s, "^[a-z]{3}$") ? s.ToUpperInvariant() : null;
        }

        // ---------- exchange rates ----------

        static Dictionary<string, double> fx;
        static DateTime fxTime = DateTime.MinValue, fxTried = DateTime.MinValue;
        static string fxError;
        static bool fxRead;
        public static event Action Updated; // raised on a worker thread when rates or a translation arrive

        static string FxFile { get { return Path.Combine(AppPaths.DataDir, "fx-rates.json"); } }

        [ThreadStatic] public static bool NoNetwork; // set by callers that must not go online
        [ThreadStatic] public static bool Online;    // set by the translate card, which has its own switch
        static bool MayFetch { get { return !NoNetwork && (Online || NetCfg.Calc); } }

        static Dictionary<string, double> Rates()
        {
            if (!fxRead)
            {
                fxRead = true;
                try { if (File.Exists(FxFile)) { fx = ReadRates(File.ReadAllText(FxFile)); fxTime = File.GetLastWriteTime(FxFile); } } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            if (MayFetch && (fx == null || (DateTime.Now - fxTime).TotalHours > 12) && (DateTime.Now - fxTried).TotalSeconds > 60)
            {
                fxTried = DateTime.Now;
                fxError = null;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        string json = Download("https://open.er-api.com/v6/latest/USD");
                        Dictionary<string, double> r = ReadRates(json);
                        if (r == null) throw new Exception("unexpected reply");
                        fx = r; fxTime = DateTime.Now;
                        File.WriteAllText(FxFile, json);
                    }
                    catch (Exception e) { fxError = "No exchange rates (offline?)"; Program.Log("Island rates: " + e.Message); }
                    Raise();
                });
            }
            return fx;
        }

        static Dictionary<string, double> ReadRates(string json)
        {
            var root = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            object o;
            if (root == null || !root.TryGetValue("rates", out o)) return null;
            var d = new Dictionary<string, double>();
            foreach (KeyValuePair<string, object> p in (Dictionary<string, object>)o) d[p.Key] = System.Convert.ToDouble(p.Value, Inv);
            return d.Count > 0 ? d : null;
        }

        static string Download(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(url);
            q.Timeout = 8000;
            q.UserAgent = "MacDock";
            using (var r = q.GetResponse())
            using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                return s.ReadToEnd();
        }

        static void Raise() { Action h = Updated; if (h != null) h(); }

        // ---------- translation ----------

        static readonly Regex TranslateRx = new Regex(@"^translate\s+(?<t>.+)\s+(to|into|in)\s+(?<l>[a-z]+)$", RegexOptions.IgnoreCase);
        static readonly Dictionary<string, string> langs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "english", "en" }, { "hindi", "hi" }, { "spanish", "es" }, { "french", "fr" }, { "german", "de" }, { "italian", "it" }, { "portuguese", "pt" }, { "japanese", "ja" },
            { "chinese", "zh" }, { "korean", "ko" }, { "russian", "ru" }, { "arabic", "ar" }, { "bengali", "bn" }, { "marathi", "mr" }, { "tamil", "ta" }, { "telugu", "te" },
            { "gujarati", "gu" }, { "punjabi", "pa" }, { "urdu", "ur" }, { "dutch", "nl" }, { "turkish", "tr" },
        };

        public static bool IsTranslation(string input) { return TranslateRx.IsMatch((input ?? "").Trim()); }

        // done(answer, note) is called on a worker thread. The source text is taken to be English unless the target is.
        public static void Translate(string input, Action<string, string> done)
        {
            Match m = TranslateRx.Match(input.Trim());
            string code;
            if (!m.Success) return;
            if (!MayFetch) { done(null, NetCfg.Blocked); return; }
            if (!langs.TryGetValue(m.Groups["l"].Value, out code)) { if (m.Groups["l"].Value.Length == 2) code = m.Groups["l"].Value.ToLowerInvariant(); else { done(null, "Unknown language"); return; } }
            string text = m.Groups["t"].Value.Trim();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string from = code == "en" ? "Autodetect" : "en";
                    string json = Download("https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text) + "&langpair=" + from + "|" + code);
                    var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
                    var data = (Dictionary<string, object>)root["responseData"];
                    string answer = WebUtility.HtmlDecode(data["translatedText"] as string ?? "");
                    if (System.Convert.ToString(root["responseStatus"]) != "200") done(null, answer.Length > 0 ? answer : "Translation failed");
                    else done(answer, "Translated by MyMemory");
                }
                catch (Exception e) { Program.Log("Island translate: " + e.Message); done(null, "Translation failed (offline?)"); }
            });
        }
    }
}
