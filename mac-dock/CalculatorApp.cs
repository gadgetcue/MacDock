// The Calculator app: basic, scientific, programmer and convert, with history. Sums, units and currency are worked out by
// the Island's calculator (IslandCalc); the expression and history are the desktop Calculator widget's own (DeskArt).
// Currency goes online only with the existing "Calculator currency" internet switch, which is off by default.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    static partial class DeskWidgets
    {
        public static DeskItem CalculatorWidget()
        {
            if (file == null) return null;
            foreach (DeskItem i in file.Widgets)
                foreach (DeskItem c in i.Cards ?? new List<DeskItem> { i })
                    if (c.Type == "calculator") return c;
            return null;
        }
    }

    sealed class CalculatorApp : MacWindow
    {
        public const string Target = ShellIcons.AppsFolderPrefix + "macdock:calculator";
        public static bool Enabled { get { return SetCfg.GetBool("calculator-app", true); } }

        static CalculatorApp inst;
        public static void OpenWindow()
        {
            if (!Enabled) return;
            if (inst == null || inst.IsDisposed) inst = new CalculatorApp();
            if (!inst.Visible) inst.Show();
            if (inst.WindowState == FormWindowState.Minimized) inst.WindowState = FormWindowState.Normal;
            WinUtil.Focus(inst.Handle);
        }

        public static Bitmap AppIcon(int size)
        {
            var b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float m = size * 0.08f, w = size - 2 * m;
                using (GraphicsPath p = Layered.RoundedRect(new RectangleF(m, m, w, w), w * 0.23f))
                using (var dark = new SolidBrush(Color.FromArgb(40, 40, 44))) g.FillPath(dark, p);
                using (var grey = new SolidBrush(Color.FromArgb(120, 120, 126)))
                using (var orange = new SolidBrush(Color.FromArgb(255, 149, 10)))
                    for (int row = 0; row < 3; row++)
                        for (int col = 0; col < 3; col++)
                            g.FillEllipse(col == 2 ? orange : grey, m + w * (0.17f + col * 0.24f), m + w * (0.17f + row * 0.24f), w * 0.18f, w * 0.18f);
            }
            return b;
        }

        // ---------- state ----------
        sealed class Key { public Rectangle R; public string Label; public int Kind; public Action Run; public bool On, Off; }
        static readonly string[] modes = { "Basic", "Scientific", "Programmer", "Convert" };
        int mode, hover = -1, pressed = -1, hotLine = -1;
        bool history, radians;
        static double memory;
        static bool historyRead;
        static string TapeFile { get { return System.IO.Path.Combine(AppPaths.DataDir, "calculator-history.txt"); } }
        readonly DeskItem item, own = new DeskItem { Type = "calculator", Data = "" };
        readonly List<Key> keys = new List<Key>();
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer { Interval = 300 };
        string seen = "";
        // programmer
        long value, left;
        string op;
        bool fresh = true;
        int radix = 16;
        // convert
        static readonly string[][] kinds =
        {
            new[] { "Length", "m", "ft", "km", "mi", "cm", "mm", "in", "yd" },
            new[] { "Weight", "kg", "lb", "g", "oz", "mg", "t", "st" },
            new[] { "Temperature", "c", "f", "k" },
            new[] { "Volume", "l", "gal", "ml", "cup", "pt", "qt", "floz", "tbsp", "tsp" },
            new[] { "Speed", "km/h", "mph", "m/s", "kn" },
            new[] { "Area", "m2", "ft2", "km2", "acre", "ha" },
            new[] { "Data", "gb", "mb", "kb", "tb", "byte", "gib", "mib" },
            new[] { "Time", "min", "s", "h", "day", "week", "year" },
            new[] { "Currency", "usd", "inr", "eur", "gbp", "jpy", "cny", "aed", "aud", "cad", "chf" }
        };
        int kind;
        string from = "m", to = "ft", amount = "1";

        CalculatorApp() : base(Target)
        {
            Text = "Calculator";
            AutoScaleMode = AutoScaleMode.None;
            item = DeskWidgets.CalculatorWidget() ?? own;
            if (!historyRead)
            {
                historyRead = true;
                try { if (DeskArt.Sums.Count == 0 && System.IO.File.Exists(TapeFile)) DeskArt.Sums.AddRange(System.IO.File.ReadAllLines(TapeFile).Take(8)); }
                catch (Exception ex) { Program.Log(ex); }
            }
            Resize_();
            IslandCalc.Updated += Arrived;
            watch.Tick += (s, e) => { string now = (item.Data ?? "") + DeskArt.Sums.Count; if (now != seen) { seen = now; Invalidate(); } };
            watch.Start();
        }

        void Arrived() { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => Invalidate())); } catch (Exception ex) { Program.Log(ex); } }

        // each mode has its own window size, as on the Mac
        void Resize_()
        {
            Size[] sizes = { new Size(320, 500), new Size(660, 500), new Size(480, 580), new Size(380, 500) };
            Size s = sizes[mode];
            var client = new Size(P(s.Width + (history ? 220 : 0)), P(s.Height));
            MinimumSize = Size.Empty;
            if (WindowState == FormWindowState.Normal && Visible && !Motion.Reduced) { Grow(client); return; }
            if (WindowState == FormWindowState.Normal) ClientSize = client;
            MinimumSize = Size;
            Invalidate();
        }

        // the window eases to the new mode's size, as on a Mac
        VsyncDriver growDriver;
        readonly System.Diagnostics.Stopwatch growClock = new System.Diagnostics.Stopwatch();
        Size growFrom, growTo;
        void Grow(Size to)
        {
            growFrom = ClientSize; growTo = to; growClock.Restart();
            if (growDriver == null)
            {
                growDriver = new VsyncDriver(this, () =>
                {
                    if (IsDisposed || !growClock.IsRunning) { growDriver.Sleep(); return; }
                    double t = growClock.Elapsed.TotalMilliseconds / 220, k = Tokens.EaseOut(t);
                    if (WindowState == FormWindowState.Normal) ClientSize = new Size((int)Math.Round(growFrom.Width + (growTo.Width - growFrom.Width) * k), (int)Math.Round(growFrom.Height + (growTo.Height - growFrom.Height) * k));
                    if (t >= 1) { growClock.Reset(); MinimumSize = Size; growDriver.Sleep(); }
                });
                Disposed += (s, e) => growDriver.Dispose();
            }
            growDriver.Wake();
        }

        int Main { get { return ClientSize.Width - (history ? P(220) : 0); } }

        // ---------- sums ----------
        void Press(string k)
        {
            DeskArt.CalcKey(item, k);
            if (item != own) DeskWidgets.Save();
            Invalidate();
        }

        void Wrap(string before, string after)
        {
            string e = item.Data ?? "";
            item.Data = e.Length == 0 ? before : before + e + after;
            if (item != own) DeskWidgets.Save();
            Invalidate();
        }

        static string Result(string e)
        {
            if (string.IsNullOrEmpty(e)) return "0";
            string note, v = IslandCalc.Evaluate(e, out note);
            return v;
        }

        // ---------- programmer ----------
        void Digit(int d)
        {
            if (d >= radix) return;
            if (fresh) { value = 0; fresh = false; }
            value = unchecked(value * radix + (value < 0 && radix == 10 ? -d : d));
        }

        void Finish()
        {
            if (op == null) return;
            long a = left, b = value;
            switch (op)
            {
                case "+": value = unchecked(a + b); break;
                case "−": value = unchecked(a - b); break;
                case "×": value = unchecked(a * b); break;
                case "÷": value = b == 0 || b == -1 && a == long.MinValue ? 0 : a / b; break;
                case "mod": value = b == 0 || b == -1 ? 0 : a % b; break;
                case "AND": value = a & b; break;
                case "OR": value = a | b; break;
                case "XOR": value = a ^ b; break;
                case "<<": value = a << (int)(b & 63); break;
                case ">>": value = a >> (int)(b & 63); break;
            }
            op = null; fresh = true;
        }

        void Operator(string o) { if (op != null && !fresh) Finish(); left = value; op = o; fresh = true; }

        static string In(long v, int radix) { return radix == 10 ? v.ToString(CultureInfo.InvariantCulture) : Convert.ToString(v, radix).ToUpperInvariant(); }

        // ---------- keys ----------
        void Add(Rectangle r, string label, int style, Action run, bool on = false, bool off = false) { keys.Add(new Key { R = r, Label = label, Kind = style, Run = run, On = on, Off = off }); }

        // style: 0 digit, 1 function, 2 operator
        void Grid(Rectangle a, string[] labels, int columns, Func<string, int> style, Action<string> run, Func<string, bool> on = null, Func<string, bool> off = null)
        {
            int rows = (labels.Length + columns - 1) / columns, gap = P(6);
            float w = (a.Width - gap * (columns - 1)) / (float)columns, h = (a.Height - gap * (rows - 1)) / (float)rows;
            for (int n = 0; n < labels.Length; n++)
            {
                string k = labels[n];
                if (k.Length == 0) continue;
                var r = Rectangle.Round(new RectangleF(a.X + (n % columns) * (w + gap), a.Y + (n / columns) * (h + gap), w, h));
                Add(r, k, style(k), () => run(k), on != null && on(k), off != null && off(k));
            }
        }

        static readonly string[] basic = { "C", "(", ")", "÷", "7", "8", "9", "×", "4", "5", "6", "−", "1", "2", "3", "+", "0", ".", "%", "=" };
        static readonly string[] science = { "x²", "x³", "xʸ", "1/x", "√", "x!", "eˣ", "10ˣ", "ln", "log", "e", "π", "sin", "cos", "tan", "Rad", "sinh", "cosh", "tanh", "⌫", "mc", "m+", "m−", "mr" };

        static int Style(string k) { return k == "÷" || k == "×" || k == "−" || k == "+" || k == "=" ? 2 : k.Length == 1 && (char.IsDigit(k[0]) || k == ".") ? 0 : 1; }

        void Science(string k)
        {
            string r = radians && (k == "sin" || k == "cos" || k == "tan") ? "r" + k : k;
            if (k == "mc") { memory = 0; Invalidate(); return; }
            if (k == "m+" || k == "m−")
            {
                double v;
                if (double.TryParse(Result(item.Data), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out v)) memory += k == "m+" ? v : -v;
                Invalidate(); return;
            }
            if (k == "mr") { Press(memory.ToString("0.##########", CultureInfo.InvariantCulture)); return; }
            if (k == "x²") Press("^2");
            else if (k == "x³") Press("^3");
            else if (k == "xʸ") Press("^");
            else if (k == "1/x") Wrap("1/(", ")");
            else if (k == "√") Press("√(");
            else if (k == "x!") Wrap("fact(", ")");
            else if (k == "eˣ") Press("e^");
            else if (k == "10ˣ") Press("10^");
            else if (k == "e" || k == "π") Press(k == "π" ? "pi" : "e");
            else if (k == "Rad") { radians = !radians; Invalidate(); }
            else if (k == "⌫") Press("Del");
            else Press(r + "(");
        }

        void Choose(Rectangle below, IEnumerable<string> options, Action<int> picked)
        {
            ShowMenu(options.Select((o, at) => Row(o, () => { picked(at); Invalidate(); })).ToList(), PointToScreen(new Point(below.X, below.Bottom)));
        }

        void Layout_()
        {
            keys.Clear();
            int w = Main, h = ClientSize.Height, m = P(12);
            // modes and history
            int each = (w - m * 2 - P(34)) / 4;
            for (int i = 0; i < 4; i++)
            {
                int to_ = i;
                Add(new Rectangle(m + i * each, P(10), each, P(28)), i == 1 && each < P(76) ? "Science" : i == 2 && each < P(84) ? "Prog." : modes[i], 3, () => { mode = to_; Resize_(); }, mode == i);
            }
            Add(new Rectangle(w - m - P(28), P(10), P(28), P(28)), "≡", 3, () => { history = !history; Resize_(); }, history);
            if (mode == 0) Grid(new Rectangle(m, P(160), w - 2 * m, h - P(160) - m), basic, 4, Style, Press);
            else if (mode == 1)
            {
                int half = (w - 3 * m) / 2;
                Grid(new Rectangle(m, P(160), half, h - P(160) - m), science, 4, k => 1, Science, k => k == "Rad" && radians || k == "mr" && memory != 0);
                Grid(new Rectangle(2 * m + half, P(160), w - half - 3 * m, h - P(160) - m), basic, 4, Style, Press);
            }
            else if (mode == 2)
            {
                int[] bases = { 16, 10, 8, 2 };
                string[] names = { "HEX", "DEC", "OCT", "BIN" };
                for (int i = 0; i < 4; i++)
                {
                    int b = bases[i];
                    Add(new Rectangle(m, P(116) + i * P(28), P(52), P(26)), names[i], 3, () => { radix = b; fresh = true; Invalidate(); }, radix == b);
                }
                string[] pad = { "AND", "OR", "XOR", "NOT", "<<", ">>",  "D", "E", "F", "C", "⌫", "mod",  "A", "B", "7", "8", "9", "÷",  "", "", "4", "5", "6", "×",  "", "", "1", "2", "3", "−",  "", "±", "0", "", "=", "+" };
                // C is the hex digit in the second block and Clear is "AC"
                pad[9] = "AC"; pad[18] = "C";
                Grid(new Rectangle(m, P(236), w - 2 * m, h - P(236) - m), pad, 6,
                    k => k == "÷" || k == "×" || k == "−" || k == "+" || k == "=" ? 2 : k.Length == 1 && Uri.IsHexDigit(k[0]) ? 0 : 1,
                    k =>
                    {
                        if (k.Length == 1 && Uri.IsHexDigit(k[0])) Digit(Convert.ToInt32(k, 16));
                        else if (k == "AC") { value = left = 0; op = null; fresh = true; }
                        else if (k == "⌫") { value /= radix; }
                        else if (k == "NOT") { value = ~value; fresh = true; }
                        else if (k == "±") value = unchecked(-value);
                        else if (k == "=") Finish();
                        else Operator(k);
                        Invalidate();
                    }, null, k => k.Length == 1 && Uri.IsHexDigit(k[0]) && Convert.ToInt32(k, 16) >= radix);
            }
            else
            {
                var pick = new Rectangle(m, P(52), w - 2 * m, P(30));
                Add(pick, kinds[kind][0] + "  ▾", 3, () => Choose(pick, kinds.Select(k => k[0]), i => { kind = i; from = kinds[i][1]; to = kinds[i][2]; }));
                var a = new Rectangle(w - m - P(86), P(92), P(86), P(30));
                var b = new Rectangle(w - m - P(86), P(152), P(86), P(30));
                Add(a, from + "  ▾", 3, () => Choose(a, kinds[kind].Skip(1), i => from = kinds[kind][i + 1]));
                Add(b, to + "  ▾", 3, () => Choose(b, kinds[kind].Skip(1), i => to = kinds[kind][i + 1]));
                string[] pad = { "7", "8", "9", "4", "5", "6", "1", "2", "3", "±", "0", ".", "C", "⇅", "⌫" };
                Grid(new Rectangle(m, P(236), w - 2 * m, h - P(236) - m), pad, 3, k => k == "⇅" ? 2 : Style(k), Type);
            }
        }

        void Type(string k)
        {
            if (k == "C") amount = "0";
            else if (k == "⌫") amount = amount.Length > 1 ? amount.Substring(0, amount.Length - 1) : "0";
            else if (k == "±") amount = amount.StartsWith("-") ? amount.Substring(1) : "-" + amount;
            else if (k == "⇅") { string t = from; from = to; to = t; }
            else if (k == ".") { if (!amount.Contains(".")) amount += "."; }
            else if (amount.Length < 15) amount = amount == "0" ? k : amount + k;
            Invalidate();
        }

        // ---------- input ----------
        int At(Point p) { return keys.FindIndex(k => !k.Off && k.R.Contains(p)); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = At(e.Location); int line = history && e.X > Main && e.Y >= P(44) ? (e.Y - P(44)) / P(48) : -1; if (h != hover || line != hotLine) { hover = h; hotLine = line; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = pressed = hotLine = -1; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { pressed = At(e.Location); Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int p = pressed; pressed = -1; Invalidate();
            if (p >= 0 && p == At(e.Location)) { Cross(); keys[p].Run(); return; }
            // a history line puts its answer back
            if (history && e.X > Main && e.Y >= P(44))
            {
                int n = (e.Y - P(44)) / P(48);
                if (n < DeskArt.Sums.Count)
                {
                    string[] s = DeskArt.Sums[n].Split(new[] { " = " }, StringSplitOptions.None);
                    item.Data = s[s.Length - 1].Replace(",", "");
                    if (item != own) DeskWidgets.Save();
                    Invalidate();
                }
            }
        }

        // a key typed on the keyboard lights its button, which then fades with the new figures
        void Flash(string label)
        {
            pressed = keys.FindIndex(k => !k.Off && k.Kind != 3 && k.Label == label);
            Cross();
            pressed = -1;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.W)) { Close(); return true; }
            for (int i = 0; i < 4; i++) if (keyData == (Keys.Control | (Keys.D1 + i))) { Cross(); mode = i; Resize_(); return true; }
            if (keyData == (Keys.Control | Keys.C))
            {
                string s = mode == 2 ? In(value, radix) : mode == 3 ? Converted() : Result(item.Data);
                if (!string.IsNullOrEmpty(s)) try { Clipboard.SetText(s); } catch (Exception ex) { Program.Log(ex); }
                return true;
            }
            if (keyData == Keys.Enter) { Flash("="); if (mode == 2) Finish(); else if (mode != 3) Press("="); Invalidate(); return true; }
            if (keyData == Keys.Back) { Flash("⌫"); if (mode == 2) { value /= radix; Invalidate(); } else if (mode == 3) Type("⌫"); else Press("Del"); return true; }
            if (keyData == Keys.Escape || keyData == Keys.Delete) { Flash(mode == 2 ? "AC" : "C"); if (mode == 2) { value = left = 0; op = null; fresh = true; Invalidate(); } else if (mode == 3) Type("C"); else Press("C"); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            char c = e.KeyChar;
            string o = c == '+' ? "+" : c == '-' ? "−" : c == '*' ? "×" : c == '/' ? "÷" : null;
            if (c >= 32) Flash(o ?? char.ToUpperInvariant(c).ToString());
            if (mode == 2)
            {
                if (Uri.IsHexDigit(c)) Digit(Convert.ToInt32(c.ToString(), 16));
                else if (o != null) Operator(o);
                else if (c == '=') Finish();
            }
            else if (mode == 3) { if (char.IsDigit(c) || c == '.') Type(c.ToString()); }
            else if (char.IsDigit(c) || c == '.' || c == '(' || c == ')' || c == '%' || c == '^') Press(c.ToString());
            else if (o != null) Press(o);
            else if (c == '=') Press("=");
            e.Handled = true;
            Invalidate();
        }

        string Note_;
        string Converted()
        {
            string v = IslandCalc.Evaluate(amount.TrimEnd('.') + " " + from + " to " + to, out Note_);
            return v;
        }

        // ---------- painting ----------
        static Color Wash(int light, int dark) { return Theme.Light ? Color.FromArgb(light, 0, 0, 0) : Color.FromArgb(dark, 255, 255, 255); }

        // large figures shrink to fit rather than being cut off
        void Figures(Graphics g, string s, Rectangle r, float px, Color c, bool right = true)
        {
            if (string.IsNullOrEmpty(s)) return;
            float size = px * S;
            float wide;
            using (Font f = Typography.Pixel(size, FontStyle.Regular, s)) wide = g.MeasureString(s, f).Width;
            if (wide > r.Width) size = Math.Max(8 * S, size * r.Width / wide);
            using (Font f = Typography.Pixel(size, FontStyle.Regular, s))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = right ? StringAlignment.Far : StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip })
                g.DrawStringAA(s, f, b, r, sf);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Back);
            Layout_();
            int w = Main, h = ClientSize.Height, m = P(12);
            Color soft = Theme.Light ? Color.FromArgb(120, 120, 126) : Color.FromArgb(150, 150, 156);
            Color orange = Color.FromArgb(255, 149, 10);

            for (int i = 0; i < keys.Count; i++)
            {
                Key k = keys[i];
                Color fill = k.Kind == 2 ? orange : k.Kind == 3 ? (k.On ? Wash(30, 44) : Color.Transparent) : k.Kind == 1 ? Wash(40, 52) : Wash(18, 26);
                if (k.On && k.Kind == 1) fill = Accent;
                var r = (RectangleF)k.R;
                if (i == pressed) r.Inflate(-P(2), -P(2));
                float radius = k.Kind == 3 ? P(8) : Math.Min(r.Width, r.Height) / 2f;
                using (GraphicsPath p = Round(r, radius))
                {
                    using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                    if (i == pressed) using (var b = new SolidBrush(Wash(30, 40))) g.FillPath(b, p);
                }
                Color ink = k.Off ? Color.FromArgb(70, soft) : k.Kind == 2 || k.On && k.Kind == 1 ? Color.White : Ink;
                float px = k.Kind == 3 ? 13 : k.Label.Length > 2 ? 15 : 20;
                float wide;
                using (Font f = Typography.Pixel(px * S, FontStyle.Regular, k.Label)) wide = g.MeasureString(k.Label, f).Width;
                if (wide > r.Width - P(2)) px *= (r.Width - P(2)) / wide;
                using (Font f = Typography.Pixel(px * S, FontStyle.Regular, k.Label))
                using (var b = new SolidBrush(ink))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip })
                    g.DrawStringAA(k.Label, f, b, r, sf);
            }

            if (mode < 2)
            {
                string ex = item.Data ?? "", v = Result(ex);
                Figures(g, ex, new Rectangle(m, P(48), w - 2 * m, P(28)), 17, soft);
                Figures(g, v ?? "…", new Rectangle(m, P(78), w - 2 * m, P(70)), 52, Ink);
            }
            else if (mode == 2)
            {
                Figures(g, op == null ? "" : In(left, radix) + " " + op, new Rectangle(m, P(44), w - 2 * m, P(22)), 14, soft);
                Figures(g, In(value, radix), new Rectangle(m, P(66), w - 2 * m, P(44)), 34, Ink);
                if (value >= 32 && value <= 0x10FFFF && (value < 0xD800 || value > 0xDFFF))
                    Say(g, "“" + char.ConvertFromUtf32((int)value) + "”  U+" + value.ToString("X4"), Typography.Secondary(), soft, new Rectangle(m, P(44), P(140), P(22)));
                int[] bases = { 16, 10, 8, 2 };
                for (int i = 0; i < 4; i++) Figures(g, In(value, bases[i]), new Rectangle(m + P(60), P(116) + i * P(28), w - 2 * m - P(60), P(26)), 14, radix == bases[i] ? Ink : soft, false);
            }
            else
            {
                string v = Converted();
                var one = new Rectangle(m, P(86), w - 2 * m - P(96), P(44));
                var two = new Rectangle(m, P(146), w - 2 * m - P(96), P(44));
                Figures(g, amount, one, 32, Ink);
                if (v != null && v.EndsWith(" " + to, StringComparison.OrdinalIgnoreCase)) v = v.Substring(0, v.Length - to.Length - 1);
                Figures(g, v ?? "—", two, 32, orange);
                Say(g, Note_ == NetCfg.Blocked ? "Currency is off: Settings, Island, Internet features" : Note_, Typography.Secondary(), soft, new Rectangle(m, P(196), w - 2 * m, P(30)), TextFormatFlags.HorizontalCenter);
            }

            if (history)
            {
                using (var pen = new Pen(Wash(24, 28))) g.DrawLine(pen, w, 0, w, h);
                Say(g, "History", Typography.Heading(), Ink, new Rectangle(w + m, P(10), P(196), P(28)));
                var clear = new Rectangle(w + P(150), P(10), P(60), P(28));
                Say(g, "Clear", Typography.Secondary(), Accent, clear, TextFormatFlags.Right);
                Add(clear, "", 3, () => { DeskArt.Sums.Clear(); Invalidate(); });
                if (DeskArt.Sums.Count == 0) Say(g, "No sums yet", Typography.Secondary(), soft, new Rectangle(w + m, P(48), P(196), P(24)));
                for (int i = 0; i < DeskArt.Sums.Count && P(44) + (i + 1) * P(48) <= h; i++)
                {
                    string[] s = DeskArt.Sums[i].Split(new[] { " = " }, StringSplitOptions.None);
                    Figures(g, s[0], new Rectangle(w + m, P(44) + i * P(48), P(196), P(20)), 13, soft);
                    Figures(g, s[s.Length - 1], new Rectangle(w + m, P(64) + i * P(48), P(196), P(24)), 18, Ink);
                }
            }

            // hover: a key, else a history line
            Point mouse = PointToClient(Cursor.Position);
            if (hover >= 0 && hover < keys.Count)
            {
                Key k = keys[hover];
                PaintHover(g, "k" + hover, k.R, k.Kind == 3 ? -1 : Math.Min(k.R.Width, k.R.Height) / 2f);
            }
            else
            {
                int n = history && ClientRectangle.Contains(mouse) && mouse.X > Main && mouse.Y >= P(44) ? (mouse.Y - P(44)) / P(48) : -1;
                if (n >= DeskArt.Sums.Count || P(44) + (n + 1) * P(48) > h) n = -1;
                PaintHover(g, n < 0 ? null : "h" + n, new Rectangle(Main + P(6), P(44) + Math.Max(0, n) * P(48), P(208), P(46)));
            }
            PaintCross(g);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            IslandCalc.Updated -= Arrived;
            watch.Dispose();
            try { System.IO.Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteLines(TapeFile, DeskArt.Sums.ToArray()); }
            catch (Exception ex) { Program.Log(ex); }
            if (inst == this) inst = null;
            base.OnFormClosed(e);
        }
    }
}
