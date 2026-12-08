// StandBy widget stacks (two cards, swipe up or down on one; hold to edit: jiggle, remove, Smart Rotate, Widget
// Suggestions), the photo page with time and caption, and the overlays: next alarm, battery ring, charging ring.
// Everything shown is read from this PC; MacDock's data files are only read.

extern alias pf;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using pf::System.Windows;
using pf::System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shape = pf::System.Windows.Shapes.Path;
using Ellipse = pf::System.Windows.Shapes.Ellipse;
using Rectangle = pf::System.Windows.Shapes.Rectangle;

namespace MacDock
{
    static class StandByData
    {
        static string Data(string name) { return Path.Combine(AppPaths.DataDir, name); }

        // The next alarm of MacDock's Alarms widget (lines "on|minute of day|weekday bits|label"), or minimum if none.
        public static DateTime NextAlarm(DateTime now)
        {
            DateTime best = DateTime.MinValue;
            try
            {
                string file = Data("widget-alarms.txt");
                if (!File.Exists(file)) return best;
                foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    string[] x = line.Split('|');
                    int minute, days;
                    if (x.Length < 3 || x[0] != "1" || !int.TryParse(x[1], out minute) || !int.TryParse(x[2], out days)) continue;
                    for (int d = 0; d < 8; d++)
                    {
                        DateTime at = now.Date.AddDays(d).AddMinutes(minute);
                        if (at <= now || (days != 0 && (days & (1 << (int)at.DayOfWeek)) == 0)) continue;
                        if (best == DateTime.MinValue || at < best) best = at;
                        break;
                    }
                }
            }
            catch (Exception e) { Program.Log("SAVER alarms: " + e.Message); }
            return best;
        }

        // Today's Screen Time: seconds per hour, the three most used apps and the total.
        public static void ScreenTime(int[] hours, List<KeyValuePair<string, int>> apps, out int total)
        {
            Array.Clear(hours, 0, hours.Length); apps.Clear(); total = 0;
            try
            {
                string file = Data("screentime.txt");
                if (!File.Exists(file)) return;
                string today = null;
                var lines = File.ReadAllLines(file, Encoding.UTF8);
                foreach (string pattern in new[] { "yyyy-MM-dd", "yyyyMMdd" })
                {
                    string key = DateTime.Today.ToString(pattern, CultureInfo.InvariantCulture);
                    if (lines.Any(l => l.StartsWith("h|" + key + "|"))) { today = key; break; }
                }
                if (today == null) return;
                var sum = new List<KeyValuePair<string, int>>();
                foreach (string line in lines)
                {
                    string[] x = line.Split('|');
                    int n;
                    if (x.Length == 3 && x[0] == "h" && x[1] == today)
                    {
                        string[] v = x[2].Split(',');
                        for (int i = 0; i < 24 && i < v.Length; i++) if (int.TryParse(v[i], out n)) hours[i] = n;
                    }
                    else if (x.Length == 4 && x[0] == "a" && x[1] == today && int.TryParse(x[3], out n))
                    {
                        string name = x[2];
                        int cut = name.LastIndexOf('\\'); if (cut >= 0) name = name.Substring(cut + 1);
                        cut = name.IndexOf('_'); if (cut > 0) name = name.Substring(0, cut);
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                        if (name.Length > 0) name = char.ToUpper(name[0]) + name.Substring(1);
                        sum.Add(new KeyValuePair<string, int>(name, n));
                        total += n;
                    }
                }
                apps.AddRange(sum.OrderByDescending(a => a.Value).Take(3));
            }
            catch (Exception e) { Program.Log("SAVER screen time: " + e.Message); }
        }

        public static bool Battery(out int percent, out bool plugged)
        {
            var p = System.Windows.Forms.SystemInformation.PowerStatus;
            percent = (int)Math.Round(Math.Min(1f, p.BatteryLifePercent) * 100);
            plugged = p.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
            return (p.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) == 0;
        }
    }

    // What the two stacks hold and show; shared by all displays.
    class StandByStacksState
    {
        public static readonly string[][] Standard = { new[] { "clock", "round", "date", "music", "battery" }, new[] { "calendar", "agenda", "weather", "screentime" } };
        static readonly string[] Keys = { "standby-stack-left", "standby-stack-right" };
        public readonly List<string>[] Items = new List<string>[2];
        public readonly int[] At = new int[2], From = { -1, -1 }, Dir = { 1, 1 };
        public readonly double[] Turned = { -9, -9 };
        public bool Rotate, Suggest;
        public int Version;
        readonly bool save;
        double rotated;
        bool wasPlaying;

        public StandByStacksState(bool save, bool weather, bool? rotate)
        {
            this.save = save;
            for (int i = 0; i < 2; i++)
            {
                string[] known = Standard[0].Concat(Standard[1]).ToArray();
                string stored = SetCfg.Get(Keys[i]);
                Items[i] = (stored == null ? Standard[i] : stored.Split(',')).Where(x => known.Contains(x) && (weather || x != "weather")).ToList();
                if (Items[i].Count == 0) Items[i].Add(Standard[i][0]);
            }
            Rotate = rotate ?? SetCfg.GetBool("standby-rotate", false);
            Suggest = SetCfg.GetBool("standby-suggest", true);
        }

        public string Shown(int side) { return Items[side][At[side] % Items[side].Count]; }

        public void Turn(int side, int dir, double t)
        {
            if (Items[side].Count < 2 || t - Turned[side] < 0.35) return;
            From[side] = At[side]; Dir[side] = dir; Turned[side] = t;
            At[side] = (At[side] + dir + Items[side].Count) % Items[side].Count;
            Program.Log("SAVER stack " + side + " " + Shown(side));
        }

        public void Remove(int side)
        {
            if (Items[side].Count < 2) return;
            Items[side].RemoveAt(At[side]);
            At[side] %= Items[side].Count; From[side] = -1; Version++;
            if (save) SetCfg.Set(Keys[side], string.Join(",", Items[side]), false);
        }

        // The "+" button: removed widgets come back.
        public void Restore(int side)
        {
            foreach (string id in Standard[side]) if (!Items[side].Contains(id)) Items[side].Add(id);
            From[side] = -1; Version++;
            if (save) SetCfg.Set(Keys[side], null, false);
        }

        public void ToggleRotate() { Rotate = !Rotate; Version++; if (save) SetCfg.SetBool("standby-rotate", Rotate); }
        public void ToggleSuggest() { Suggest = !Suggest; Version++; if (save) SetCfg.SetBool("standby-suggest", Suggest); }

        public void Tick(double t, MediaInfo media, bool editing)
        {
            if (editing) { rotated = t; return; }
            // Smart Rotate turns one stack every 30 seconds; a suggestion brings Now Playing up when music starts.
            if (Rotate && t - rotated >= 30) { rotated = t; Turn((int)(t / 30) % 2, 1, t); }
            bool playing = media != null && media.Playing;
            if (playing && !wasPlaying && Suggest)
            {
                int i = Items[0].IndexOf("music"), side = 0;
                if (i < 0) { i = Items[1].IndexOf("music"); side = 1; }
                if (i >= 0 && At[side] != i) { From[side] = At[side]; Dir[side] = 1; Turned[side] = t; At[side] = i; }
            }
            wasPlaying = playing;
        }
    }

    // One widget, drawn on a 1060 x 1188 piece of the design sheet (half a screen), without a card behind it.
    class StandByCard : StandByPanel
    {
        internal const double CW = 1060, CH = 1188, LeftAt = 172, RightAt = 1348;
        readonly string kind;
        string built;
        StandByDial dial;

        // Puts a card on a design sheet over the left (0) or right (1) half, enlarged to use a taller screen.
        internal static void Place(pf::System.Windows.FrameworkElement card, int side, double zoom)
        {
            double z = Math.Min(zoom, 1.12);
            card.RenderTransform = new ScaleTransform(z, z, 530, 594);
            Canvas.SetLeft(card, DW * (side == 0 ? 0.265 : 0.74) - 530);
        }

        public StandByCard(StandByState s, string kind) : base(s)
        {
            this.kind = kind;
            Root.Background = Brushes.Transparent;
            Root.Width = CW; Root.Height = CH; Root.HorizontalAlignment = HorizontalAlignment.Left; Root.VerticalAlignment = VerticalAlignment.Top;
        }

        public override void Frame(double t, double w, double h)
        {
            DateTime now = DateTime.Now;
            if (kind == "clock" || kind == "round")
            {
                if (built == null) { built = kind; C.Children.Clear(); dial = new StandByDial(this, kind == "round" ? "round" : "square", 530, 594, 1, true, Rgb(244, 244, 246), Orange); }
                dial.Set(now, State.Sweep);
                return;
            }
            MediaInfo m = State.Media;
            string key = kind + now.ToString("yyyyMMddHHmm") + (kind == "music" && m != null ? m.Title + m.Playing : "") + (kind == "battery" ? System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus.ToString() : "");
            if (key == built) return;
            built = key;
            C.Children.Clear(); Forget();
            if (kind == "date") DateBlock(now, 530);
            else if (kind == "agenda") Agenda(now, 40);
            else if (kind == "calendar") Month(now, 0);
            else if (kind == "screentime") ScreenTime(now);
            else if (kind == "weather") Weather(now);
            else if (kind == "battery")
            {
                int percent; bool plugged;
                bool has = StandByData.Battery(out percent, out plugged);
                Ring(530, 530, 300, 60, has ? percent / 100.0 : 1, plugged || percent > 20 ? Green : Red);
                if (plugged) Bolt(530, 530, 270, Green); else Laptop(530, 530, 300, White);
                T(White, has ? percent + "%" : "Mains power", 140, 530, 1050, 0.5);
            }
            else if (kind == "music")
            {
                MusicNote(530, 420, 430, Orange);
                T(White, m == null ? "Nothing is playing" : m.Title ?? "", 96, 530, 850, 0.5, "Inter-SemiBold", 960);
                if (m != null) T(Grey, m.Artist ?? "", 76, 530, 970, 0.5, "Inter-Regular", 960);
            }
        }

        void ScreenTime(DateTime now)
        {
            var hours = new int[24]; var apps = new List<KeyValuePair<string, int>>(); int total;
            StandByData.ScreenTime(hours, apps, out total);
            var badge = Add(new Ellipse { Width = 178, Height = 178, Fill = Rgb(199, 199, 204) });
            Canvas.SetLeft(badge, 34); Canvas.SetTop(badge, 124);
            T(Brushes.Black, "ST", 76, 123, 240, 0.5, "Inter-Regular");
            T(White, ScreenUse.Span(total), 190, 262, 282, 0, "Inter-Regular", 780);
            const double x0 = 34, x1 = 818, floor = 961, tall = 588;
            Brush rule = Rgb(72, 72, 74);
            foreach (int mins in new[] { 0, 30, 60 })
            {
                double y = floor - tall * mins / 60.0;
                Shape line = Add(Line(rule, 3)); line.Data = new LineGeometry(new Point(x0, y), new Point(x1, y));
                T(Grey, mins == 0 ? "0" : mins + "m", 80, 847, y + 29, 0, "Inter-Regular");
            }
            // From midnight to now, never narrower than nine hours.
            int span = Math.Max(9, Math.Min(24, now.Hour + 1));
            double pitch = (x1 - x0) / span;
            string[] marks = { "12 AM", "6 AM", "12 PM", "6 PM" };
            int step = span > 14 ? 2 : 1;
            for (int i = 0; i * 6 < span; i += step)
            {
                double x = x0 + pitch * i * 6;
                Shape dashed = Add(Line(rule, 3)); dashed.StrokeDashArray = new DoubleCollection { 3, 4 };
                dashed.Data = new LineGeometry(new Point(x, floor - tall), new Point(x, floor + 112));
                T(Grey, marks[i], 80, x + 26, 1064, 0, "Inter-Regular");
            }
            Brush blue = State.Night ? Accent : new SolidColorBrush(Color.FromRgb(0, 145, 255));
            for (int i = 0; i < span; i++)
            {
                if (hours[i] <= 0) continue;
                double wide = Math.Min(37, pitch * 0.6), high = Math.Max(8, tall * Math.Min(3600, hours[i]) / 3600);
                var bar = Add(new Rectangle { Width = wide, Height = high, RadiusX = 8, RadiusY = 8, Fill = blue });
                Canvas.SetLeft(bar, x0 + pitch * i + (pitch - wide) / 2); Canvas.SetTop(bar, floor - high);
            }
        }

        void Weather(DateTime now)
        {
            WxData d = WeatherFeed.Data;
            if (d == null) { T(Grey, WeatherFeed.Status, 70, 40, 600, 0, "Inter-Regular", 960); built = null; return; }
            string place = d.Place ?? "";
            double wide = Math.Min(820, Measure(place, 100, "Inter-SemiBold"));
            T(White, place, 100, 40, 182, 0, "Inter-SemiBold", 820);
            LocationArrow(40 + wide + 70, 145, 78, White);
            string degrees = WeatherFeed.Deg(d.Temp) + "\u00B0";
            double across = 573 * Measure(degrees, 100, "Inter-Medium") / Measure("15\u00B0", 100, "Inter-Medium");
            Add(new Shape { Fill = White, Data = Fitted(degrees, "Inter-Medium", new Rect(57, 257, across, 315)) });
            if (d.Code >= 2 && d.Code <= 3)
                Icon("M 6,19 C 3,19 1.5,17 1.5,15 C 1.5,13 3,11.5 4.8,11.2 C 5.4,7.8 8,5.5 11.3,5.5 C 14,5.5 16.2,7 17.2,9.3 C 20.3,9.4 22.5,11.5 22.5,14.2 C 22.5,17 20.3,19 17.5,19 Z", 105, 820, 140, White, true);
            else Symbol(d.Code, d.Day, 36, 750, 140, White);
            T(White, Condition(d.Code), 96, 40, 970, 0, "Inter-Medium", 960);
            if (d.DMax != null && d.DMax.Length > 0 && d.DMin != null)
            {
                int today = Math.Max(0, Array.FindIndex(d.DTime, x => x.StartsWith(now.ToString("yyyy-MM-dd"))));
                T(White, "H:" + WeatherFeed.Deg(d.DMax[today]) + "\u00B0 L:" + WeatherFeed.Deg(d.DMin[today]) + "\u00B0", 96, 40, 1085, 0, "Inter-Medium");
            }
        }

        static string Condition(int c)
        {
            return c == 0 ? "Clear" : c == 1 ? "Mostly Clear" : c == 2 ? "Partly Cloudy" : c == 3 ? "Mostly Cloudy" : c <= 48 ? "Fog" : c <= 57 ? "Drizzle"
                 : c <= 67 ? "Rain" : c <= 77 ? "Snow" : c <= 82 ? "Showers" : c <= 86 ? "Snow Showers" : "Thunderstorms";
        }
    }

    // A page of two fixed widgets (calendar and weather pages).
    class StandByPair : StandByPanel
    {
        readonly StandByCard left, right;
        double bw, bh;
        public StandByPair(StandByState s, string a, string b) : base(s) { left = new StandByCard(s, a); right = new StandByCard(s, b); }
        public override void Frame(double t, double w, double h)
        {
            if (w != bw || h != bh)
            {
                bw = w; bh = h; C.Children.Clear();
                Canvas sheet = Sheet(w, h);
                sheet.Children.Add(left.Root); sheet.Children.Add(right.Root);
                StandByCard.Place(left.Root, 0, Zoom(w, h)); StandByCard.Place(right.Root, 1, Zoom(w, h));
            }
            left.Frame(t, StandByCard.CW, StandByCard.CH); right.Frame(t, StandByCard.CW, StandByCard.CH);
        }
    }

    class StandByStacks : StandByPanel
    {
        sealed class Side
        {
            public readonly Grid Box = new Grid { Width = StandByCard.CW, Height = StandByCard.CH };
            public readonly Canvas Marks = new Canvas();
            public readonly Dictionary<string, StandByCard> Made = new Dictionary<string, StandByCard>();
        }
        readonly Side[] sides = { new Side(), new Side() };
        Canvas edit;
        double bw, bh;
        string chrome;

        public StandByStacks(StandByState s) : base(s) { }

        public override void Frame(double t, double w, double h)
        {
            if (w != bw || h != bh)
            {
                bw = w; bh = h; chrome = null; C.Children.Clear(); Forget();
                Canvas sheet = Sheet(w, h);
                for (int i = 0; i < 2; i++)
                {
                    Side s = sides[i];
                    s.Box.Children.Clear(); s.Made.Clear(); s.Marks.Children.Clear();
                    s.Box.Clip = new RectangleGeometry(new Rect(0, 0, StandByCard.CW, StandByCard.CH));
                    StandByCard.Place(s.Box, i, Zoom(w, h));
                    sheet.Children.Add(s.Box); sheet.Children.Add(s.Marks);
                }
                double z = Math.Min(Zoom(w, h), 1.1);
                edit = new Canvas { RenderTransform = new ScaleTransform(z, z, DW / 2, DH / 2) }; sheet.Children.Add(edit);
            }
            StandByStacksState stacks = State.Stacks;
            for (int i = 0; i < 2; i++)
            {
                Side s = sides[i];
                s.Box.Visibility = s.Marks.Visibility = State.Editing ? Visibility.Hidden : Visibility.Visible;
                double k = State.Animate ? Math.Min(1, (t - stacks.Turned[i]) / 0.4) : 1;
                k = 1 - Math.Pow(1 - k, 3);
                string now = stacks.Shown(i), old = k < 1 && stacks.From[i] >= 0 && stacks.From[i] < stacks.Items[i].Count ? stacks.Items[i][stacks.From[i]] : null;
                foreach (var made in s.Made) made.Value.Root.Visibility = made.Key == now || made.Key == old ? Visibility.Visible : Visibility.Hidden;
                if (State.Editing) continue;
                foreach (string id in new[] { now, old })
                {
                    if (id == null) continue;
                    StandByCard card;
                    if (!s.Made.TryGetValue(id, out card))
                    {
                        s.Made[id] = card = new StandByCard(State, id);
                        card.Root.RenderTransform = new TranslateTransform();
                        s.Box.Children.Add(card.Root);
                    }
                    card.Root.Visibility = Visibility.Visible;
                    ((TranslateTransform)card.Root.RenderTransform).Y = old == null ? 0 : id == now ? stacks.Dir[i] * StandByCard.CH * (1 - k) : -stacks.Dir[i] * StandByCard.CH * k;
                    card.Frame(t, StandByCard.CW, StandByCard.CH);
                }
            }
            if (State.Editing) Editor(t);
            string state = stacks.At[0] + "," + stacks.At[1] + "," + stacks.Version + State.Editing + State.EditSide;
            if (state == chrome) return;
            chrome = state;
            for (int i = 0; i < 2; i++)
            {
                // Page dots of the stack: between the halves for the left one, at the far right for the other.
                Canvas marks = sides[i].Marks;
                marks.Children.Clear();
                int n = stacks.Items[i].Count;
                for (int j = 0; n > 1 && j < n; j++)
                {
                    var dot = new Ellipse { Width = 14, Height = 14, Fill = j == stacks.At[i] ? White : Rgb(110, 110, 112) };
                    Canvas.SetLeft(dot, (i == 0 ? 1310 : 2535) - 7); Canvas.SetTop(dot, 594 + (j - (n - 1) / 2.0) * 30 - 7);
                    marks.Children.Add(dot);
                }
            }
            edit.Children.Clear(); tile = null; previews.Clear(); Forget();
            if (State.Editing) Build(stacks);
        }

        Grid tile;
        readonly List<StandByCard> previews = new List<StandByCard>();

        void Editor(double t)
        {
            if (tile == null) return;
            ((RotateTransform)tile.RenderTransform).Angle = State.Animate ? 0.9 * Math.Sin(t * 38) : 0;
            foreach (StandByCard c in previews) c.Frame(t, StandByCard.CW, StandByCard.CH);
        }

        // The stack being edited, in a grey tile with its neighbours peeking in, and the controls around it.
        void Build(StandByStacksState stacks)
        {
            int which = State.EditSide, n = stacks.Items[which].Count, at = stacks.At[which] % n;
            tile = new Grid { Width = 884, Height = 884, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(), Clip = new RectangleGeometry(new Rect(0, 0, 884, 884), 190, 190) };
            tile.Children.Add(new Rectangle { RadiusX = 190, RadiusY = 190, Fill = Rgb(32, 32, 32), Stroke = Rgb(62, 62, 62), StrokeThickness = 3 });
            var inner = new Canvas();
            tile.Children.Add(inner);
            for (int offset = n > 1 ? -1 : 0; offset <= (n > 1 ? 1 : 0); offset++)
            {
                var black = new Grid { Width = 540, Height = 540, Background = Brushes.Black, Clip = new RectangleGeometry(new Rect(0, 0, 540, 540), 90, 90) };
                var card = new StandByCard(State, stacks.Items[which][(at + offset + n) % n]);
                card.Root.RenderTransform = new MatrixTransform(0.45, 0, 0, 0.45, 32, 2);
                var holder = new Canvas(); holder.Children.Add(card.Root); black.Children.Add(holder);
                Canvas.SetLeft(black, 172); Canvas.SetTop(black, 172 + offset * 590);
                inner.Children.Add(black); previews.Add(card);
            }
            Canvas.SetLeft(tile, 846); Canvas.SetTop(tile, 152);
            edit.Children.Add(tile);
            Brush grey = Rgb(64, 64, 64), pill = Rgb(38, 38, 38), blue = State.Night ? Rgb(200, 30, 22) : new SolidColorBrush(Color.FromRgb(46, 107, 201));
            Glyph(Pill(186, 76, pill, (Action)(() => State.Stacks.Restore(which)), 139, 45), "M 75,38 H 111 M 93,20 V 56", Brushes.White, 6);
            Glyph(Pill(186, 76, pill, (Action)(() => State.Editing = false), 2250, 45), "M 74,40 L 87,54 L 112,22", Brushes.White, 9);
            if (n > 1) Glyph(Pill(80, 80, Rgb(161, 158, 158), (Action)(() => State.Stacks.Remove(which)), 1001, 506), "M 22,40 H 58", Brushes.Black, 8);
            for (int j = 0; n > 1 && j < n; j++)
            {
                var dot = new Ellipse { Width = 20, Height = 20, Fill = j == at ? White : Rgb(110, 110, 112) };
                Canvas.SetLeft(dot, 1766); Canvas.SetTop(dot, 594 + (j - (n - 1) / 2.0) * 46 - 10);
                edit.Children.Add(dot);
            }
            Grid rotate = Pill(150, 150, stacks.Rotate ? blue : grey, (Action)stacks.ToggleRotate, 2074, 280);
            Bar(rotate, 38, 84, 18, 0.55); Bar(rotate, 64, 74, 28, 0.55); Bar(rotate, 90, 63, 39, 1);
            Grid suggest = Pill(150, 150, stacks.Suggest ? blue : grey, (Action)stacks.ToggleSuggest, 2074, 656);
            Glyph(suggest, "M 53,52 H 87 Q 95,52 95,60 V 94 Q 95,102 87,102 H 53 Q 45,102 45,94 V 60 Q 45,52 53,52 Z", Rgb(160, 160, 160), 6);
            Glyph(suggest, "M 84,56 H 108 M 96,44 V 68", Brushes.White, 7);
            Label("Smart Rotate", stacks.Rotate, 480);
            Label("Widget Suggestions", stacks.Suggest, 856);
        }

        void Label(string name, bool on, double y)
        {
            var a = new Shape { Fill = White }; var b = new Shape { Fill = White };
            edit.Children.Add(a); edit.Children.Add(b);
            Write(a, name, 33, 2149, y, 0.5, 0, "Inter-Bold");
            Write(b, on ? "On" : "Off", 33, 2149, y + 40, 0.5, 0, "Inter-Regular");
        }

        static void Bar(Grid on, double x, double y, double high, double opacity)
        {
            var c = new Canvas();
            var r = new Rectangle { Width = 20, Height = high, RadiusX = 4, RadiusY = 4, Fill = Brushes.White, Opacity = opacity };
            Canvas.SetLeft(r, x); Canvas.SetTop(r, y); c.Children.Add(r); on.Children.Add(c);
        }

        Grid Pill(double w, double h, Brush fill, Action act, double x, double y)
        {
            var g = new Grid { Width = w, Height = h, Tag = act, Background = Brushes.Transparent };
            g.Children.Add(new Rectangle { RadiusX = Math.Min(w, h) / 2, RadiusY = Math.Min(w, h) / 2, Fill = fill });
            Canvas.SetLeft(g, x); Canvas.SetTop(g, y);
            edit.Children.Add(g);
            return g;
        }

        static void Glyph(Grid on, string data, Brush ink, double thick)
        {
            on.Children.Add(new Shape { Data = Geometry.Parse(data), Stroke = ink, StrokeThickness = thick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
        }
    }

    // Full-screen photos with the time top right, and the folder they came from and the date bottom right.
    class StandByPhotos : StandByPanel
    {
        readonly SaverPhotos show;
        string file, taken = "", built;

        public StandByPhotos(StandByState s) : base(s)
        {
            show = new SaverPhotos(s.Photos, (int)System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width, s.Night);
            Root.Children.Insert(0, show.Root);
        }

        public override void Frame(double t, double w, double h)
        {
            show.Frame(t, w, h);
            if (!State.Captions) return;
            string now = show.Current;
            if (now != file)
            {
                file = now; taken = "";
                if (now != null) Task.Run(() => { string d = Taken(now); if (file == now) taken = d; });
            }
            string key = Time(DateTime.Now) + taken + file + w + "x" + h;
            if (key == built) return;
            built = key;
            C.Children.Clear(); Forget();
            Sheet(w, h);
            double extra = Extra(w, h);
            Shape time = T(State.Night ? Ink : new SolidColorBrush(Color.FromRgb(245, 239, 230)), Time(DateTime.Now), 250, 2405, 276 - extra, 1, Rounded);
            time.Opacity = 0.93;
            if (file == null) return;
            Shape place = T(White, Path.GetFileName(Path.GetDirectoryName(file)) ?? "", 88, 2405, 945 + extra, 1, Wide, 1500);
            double left = Canvas.GetLeft(place);
            place.RenderTransform = new ScaleTransform(1.18, 1, 2405 - left, 0);
            Spaced(White, taken.ToUpperInvariant(), 50, 2405, 1025 + extra, 7, Wide);
            foreach (UIElement e in target.Children) e.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.35, Color = Colors.Black };
        }

        static string Taken(string file)
        {
            try
            {
                using (var s = File.OpenRead(file))
                {
                    var meta = BitmapFrame.Create(s, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Metadata as BitmapMetadata;
                    DateTime d;
                    if (meta != null && DateTime.TryParse(meta.DateTaken, out d)) return d.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { return File.GetLastWriteTime(file).ToString("d MMM yyyy", CultureInfo.InvariantCulture); } catch { return ""; }
        }
    }

    // Over the pages: the next alarm, the battery ring, and a big ring for a moment when the charger is plugged in.
    class StandByExtras
    {
        sealed class Layer : StandByPanel
        {
            Shape ring;
            readonly List<UIElement> charge = new List<UIElement>();
            string built;

            public Layer(StandByState s) : base(s) { Root.Background = null; }

            public override void Frame(double t, double w, double h)
            {
                bool clock = State.Page == "clock", widgets = (State.Page == "widgets" && !State.Editing) || State.Page == "pair";
                double plug = State.ShowCharging ? t - State.PluggedAt : 99;
                bool plugging = plug >= 0 && plug < 3.2;
                int p; bool plugged;
                bool has = StandByData.Battery(out p, out plugged);
                string key = State.Page + State.Editing + State.Face + w + "x" + h + plugging + State.Alarm.Ticks + p + plugged;
                if (key != built)
                {
                    built = key; C.Children.Clear(); Forget(); ring = null; charge.Clear();
                    Sheet(w, h);
                    // Clock faces with an alarm of their own show it there; the analog and world faces show none here.
                    string face = StandByState.Faces[State.Face];
                    bool own = face == "wide" || face == "rolling" || face == "bold" || face == "analog" || face == "square" || face == "worldmap";
                    if (clock && !own && State.Alarm != DateTime.MinValue && (State.Alarm - DateTime.Now).TotalHours < 24)
                        AlarmMark(State.Alarm, 2480, 1130 + Extra(w, h), 60, 1, Orange, Orange);
                    if (State.ShowBattery && has && widgets)
                    {
                        double top = 138 - Extra(w, h);
                        Ring(2409, top, 87, 20, p / 100.0, plugged || p > 20 ? Green : Red);
                        if (plugged) Bolt(2409, top, 86, Green);
                        else T(Green, p.ToString(), 72, 2409, top + 27, 0.5);
                    }
                    if (plugging)
                    {
                        charge.Add(Add(new Rectangle { Width = 8000, Height = 8000, Fill = Brushes.Black, RenderTransform = new TranslateTransform(-2700, -3400) }));
                        charge.Add(Ring(1288, 540, 270, 48, 1, Faint));
                        ring = Add(Line(Green, 48)); charge.Add(ring);
                        charge.Add(Bolt(1288, 540, 250, Green));
                        charge.Add(T(White, has ? p + "% Charged" : "Charging", 90, 1288, 1010, 0.5));
                    }
                }
                if (ring != null)
                {
                    double k = State.Animate ? Math.Min(1, plug / 1.1) : 1;
                    ring.Data = Arc(1288, 540, 270, (has ? p / 100.0 : 1) * (1 - Math.Pow(1 - k, 3)));
                    double show = Math.Min(1, plug / 0.25) * Math.Min(1, Math.Max(0, 3.2 - plug) / 0.4);
                    foreach (UIElement e in charge) e.Opacity = show;
                }
            }
        }

        public readonly Grid Root = new Grid { IsHitTestVisible = false };
        readonly StandByState state;
        Layer layer;
        public StandByExtras(StandByState state) { this.state = state; }
        public void Reset() { Root.Children.Clear(); layer = null; }
        public void Frame(double t, double w, double h)
        {
            if (layer == null) { layer = new Layer(state); Root.Children.Add(layer.Root); }
            layer.Frame(t, w, h);
        }
    }
}