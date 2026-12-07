// The macOS colour picker: a colour wheel with a brightness slider, hex and RGB fields, an eyedropper, the macOS accent
// colours and saved swatches, on a live-blurred glass sheet. It replaces the Windows colour dialog.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed class MacColorPicker : Form
    {
        const int Wide = 300, Tall = 494, Radius = 20, WheelSize = 200, MaxSaved = 7; // logical pixels
        const double FadeMs = 140;
        const string SavedKey = "color-swatches";
        static readonly int[] Presets = { 0x007AFF, 0xAF52DE, 0xFF2D55, 0xFF3B30, 0xFF9500, 0xFFCC00, 0x28CD41, 0x8E8E93 };

        static readonly RectangleF
            Wheel = new RectangleF((Wide - WheelSize) / 2f, 42, WheelSize, WheelSize),
            Track = new RectangleF(24, 260, Wide - 48, 4),
            Well = new RectangleF(20, 282, 32, 32),
            Dropper = new RectangleF(Wide - 52, 282, 32, 32),
            Cancel = new RectangleF(16, Tall - 48, 130, 32),
            Done = new RectangleF(154, Tall - 48, 130, 32);

        // hit ids: fields 1-4 are also the field numbers
        const int HexId = 1, WheelId = 10, TrackId = 11, DropperId = 12, CancelId = 13, DoneId = 14, AddId = 15, PresetId = 100, SavedId = 200;

        readonly float s;
        readonly List<Color> saved = new List<Color>();
        double hue, sat, val;
        Color color;
        Surface surface;
        Bitmap wheel;
        VsyncDriver driver;
        System.Diagnostics.Stopwatch fadeClock;
        double alpha;
        bool leaving, accepted, picking;
        int hover, held, field;
        string typed = "";
        bool fresh; // the focused field's text is replaced by the next key
        Point grab;

        // The chosen colour, or null when cancelled.
        public static Color? Pick(Form owner, Color start)
        {
            using (var p = new MacColorPicker(owner, start))
            {
                p.ShowDialog(owner);
                return p.accepted ? p.color : (Color?)null;
            }
        }

        internal MacColorPicker(Form owner, Color start)
        {
            Screen screen = owner != null ? Screen.FromControl(owner) : Screen.FromPoint(Cursor.Position);
            s = Dpi.Of(screen);
            Text = "Colours";
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; AutoScaleMode = AutoScaleMode.None; KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            var size = new Size(P(Wide), P(Tall));
            Rectangle area = screen.WorkingArea;
            Rectangle over = owner != null ? owner.Bounds : area;
            Bounds = new Rectangle(
                Math.Max(area.Left, Math.Min(area.Right - size.Width, over.Left + (over.Width - size.Width) / 2)),
                Math.Max(area.Top, Math.Min(area.Bottom - size.Height, over.Top + (over.Height - size.Height) / 2)), size.Width, size.Height);
            Use(Color.FromArgb(255, start));
            foreach (string part in (SetCfg.Get(SavedKey) ?? "").Split(','))
            {
                Color c;
                if (saved.Count < MaxSaved && TryHex(part, out c)) saved.Add(c);
            }
        }

        int P(float v) { return (int)Math.Round(v * s); }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80; return cp; } // layered, tool window
        }

        // ---------- colour ----------

        void Use(Color c)
        {
            color = c;
            double max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
            val = max / 255.0;
            sat = max <= 0 ? 0 : (max - min) / max;
            if (max > min) hue = c.GetHue(); // a grey keeps the hue it had
        }

        static Color FromHsv(double h, double sv, double v)
        {
            Func<double, int> part = n =>
            {
                double k = (n + h / 60) % 6;
                return (int)Math.Round(255 * (v - v * sv * Math.Max(0, Math.Min(1, Math.Min(k, 4 - k)))));
            };
            return Color.FromArgb(part(5), part(3), part(1));
        }

        static string Hex(Color c) { return c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }

        static bool TryHex(string text, out Color c)
        {
            c = Color.Black;
            string t = (text ?? "").Trim().TrimStart('#');
            if (t.Length == 3) t = new string(new[] { t[0], t[0], t[1], t[1], t[2], t[2] });
            int v;
            if (t.Length != 6 || !int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)) return false;
            c = Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255);
            return true;
        }

        // The wheel at full brightness: hue by angle, saturation by distance from the centre, with a smooth edge.
        static Bitmap MakeWheel(int d)
        {
            var bmp = new Bitmap(d, d, PixelFormat.Format32bppPArgb);
            var px = new int[d * d];
            double r = d / 2.0;
            for (int y = 0; y < d; y++)
                for (int x = 0; x < d; x++)
                {
                    double dx = x + 0.5 - r, dy = y + 0.5 - r, far = Math.Sqrt(dx * dx + dy * dy);
                    double a = Math.Max(0, Math.Min(1, r - far + 0.5));
                    if (a <= 0) continue;
                    Color c = FromHsv((Math.Atan2(-dy, dx) * 180 / Math.PI + 360) % 360, Math.Min(1, far / r), 1);
                    px[y * d + x] = (int)(a * 255) << 24 | (int)(c.R * a) << 16 | (int)(c.G * a) << 8 | (int)(c.B * a);
                }
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, d, d), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            System.Runtime.InteropServices.Marshal.Copy(px, 0, data.Scan0, px.Length);
            bmp.UnlockBits(data);
            return bmp;
        }

        // ---------- layout ----------

        static RectangleF HexBox { get { return new RectangleF(62, 284, Wide - 124, 28); } }
        static RectangleF Rgb(int i) { return new RectangleF(20 + i * 89, 324, 82, 28); }
        static RectangleF Box(int n) { return n == HexId ? HexBox : Rgb(n - 2); }
        static RectangleF Preset(int i) { return new RectangleF(20 + i * 34, 378, 22, 22); }
        static RectangleF Slot(int i) { return new RectangleF(20 + i * 34, 410, 22, 22); }

        int At(Point pixel)
        {
            var p = new PointF(pixel.X / s, pixel.Y / s);
            double dx = p.X - (Wheel.X + Wheel.Width / 2), dy = p.Y - (Wheel.Y + Wheel.Height / 2);
            if (Math.Sqrt(dx * dx + dy * dy) <= WheelSize / 2f + 4) return WheelId;
            if (RectangleF.Inflate(Track, 4, 11).Contains(p)) return TrackId;
            if (Dropper.Contains(p)) return DropperId;
            if (Cancel.Contains(p)) return CancelId;
            if (Done.Contains(p)) return DoneId;
            for (int n = HexId; n <= 4; n++) if (Box(n).Contains(p)) return n;
            for (int i = 0; i < Presets.Length; i++) if (Preset(i).Contains(p)) return PresetId + i;
            for (int i = 0; i < saved.Count; i++) if (Slot(i).Contains(p)) return SavedId + i;
            if (saved.Count < MaxSaved && Slot(saved.Count).Contains(p)) return AddId;
            return 0;
        }

        // ---------- drawing ----------

        void Redraw()
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (surface == null) { surface = new Surface(Width, Height); surface.Bitmap.SetResolution(96, 96); }
            using (Graphics g = surface.Begin()) Paint0(g);
            LiveBlur.Set(this, new GlassShape(new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f), Radius * s));
            surface.Present(Handle, Left, Top, (byte)Math.Round(255 * alpha));
        }

        void Paint0(Graphics g)
        {
            bool light = Theme.Light;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            Typography.Prepare(g);
            var edge = new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f);
            using (GraphicsPath path = Layered.RoundedRect(edge, Radius * s))
            {
                int a = LiveBlur.On ? (light ? 205 : 200) : 255;
                using (var b = new SolidBrush(light ? Color.FromArgb(a, 246, 246, 249) : Color.FromArgb(a, 36, 37, 43))) g.FillPath(b, path);
                if (light) using (var pen = new Pen(Color.FromArgb(28, 0, 0, 0))) g.DrawPath(pen, path);
            }
            if (GlassRim.On) GlassRim.Draw(g, edge, Radius * s, 1f, false, null, GlassRim.Soft);

            g.ScaleTransform(s, s);
            Color ink = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(242, 242, 246);
            Color soft = light ? Color.FromArgb(150, 40, 40, 46) : Color.FromArgb(150, 235, 235, 245);
            Color wash = light ? Color.Black : Color.White;
            Color blue = Color.FromArgb(10, 132, 255);
            Say(g, "Colours", Typography.Text(10.5f, Weight.Semibold), ink, new RectangleF(0, 12, Wide, 22));

            if (wheel == null) wheel = MakeWheel(P(WheelSize));
            g.DrawImage(wheel, Wheel);
            using (var b = new SolidBrush(Color.FromArgb((int)Math.Round(255 * (1 - val)), 0, 0, 0))) g.FillEllipse(b, Wheel);
            double rad = hue * Math.PI / 180, reach = sat * WheelSize / 2;
            var at = new PointF(Wheel.X + Wheel.Width / 2 + (float)(Math.Cos(rad) * reach), Wheel.Y + Wheel.Height / 2 - (float)(Math.Sin(rad) * reach));
            var knob = new RectangleF(at.X - 8, at.Y - 8, 16, 16);
            using (var b = new SolidBrush(color)) g.FillEllipse(b, knob);
            using (var pen = new Pen(Color.FromArgb(70, 0, 0, 0), 4f)) g.DrawEllipse(pen, knob);
            using (var pen = new Pen(Color.White, 2.2f)) g.DrawEllipse(pen, knob);

            Color full = light ? Color.FromArgb(215, 28, 28, 30) : Color.White, rest = Color.FromArgb(light ? 34 : 56, wash);
            using (GraphicsPath line = Layered.RoundedRect(Track, Track.Height / 2))
            using (var b = new SolidBrush(rest)) g.FillPath(b, line);
            using (GraphicsPath line = Layered.RoundedRect(new RectangleF(Track.X, Track.Y, Math.Max(Track.Height, Track.Width * (float)val), Track.Height), Track.Height / 2))
            using (var b = new SolidBrush(full)) g.FillPath(b, line);
            SliderKnob.Draw(g, Track, val, held == TrackId, 1f, full, rest, this, Redraw);

            using (var b = new SolidBrush(color)) g.FillEllipse(b, Well);
            using (var pen = new Pen(Color.FromArgb(50, wash))) g.DrawEllipse(pen, Well);

            using (var b = new SolidBrush(Color.FromArgb(hover == DropperId ? 52 : 24, wash))) g.FillEllipse(b, Dropper);
            Eyedropper(g, Dropper, ink);

            Font body = Typography.Text(9.5f);
            for (int n = HexId; n <= 4; n++)
            {
                RectangleF r = Box(n);
                using (GraphicsPath p = Layered.RoundedRect(r, 8))
                {
                    using (var b = new SolidBrush(Color.FromArgb(field == n ? 34 : hover == n ? 28 : 18, wash))) g.FillPath(b, p);
                    if (field == n) using (var ring = new Pen(Color.FromArgb(170, blue), 2f)) g.DrawPath(ring, p);
                }
                string value = field == n ? typed : n == HexId ? Hex(color) : (n == 2 ? color.R : n == 3 ? color.G : color.B).ToString();
                string label = n == HexId ? "#" : n == 2 ? "R" : n == 3 ? "G" : "B";
                Say(g, label, Typography.Text(8.5f, Weight.Medium), soft, new RectangleF(r.X + 2, r.Y, 20, r.Height));
                if (field == n && fresh && value.Length > 0)
                {
                    float w = g.MeasureString(value, body, PointF.Empty, StringFormat.GenericTypographic).Width;
                    using (var b = new SolidBrush(Color.FromArgb(90, blue))) g.FillRectangle(b, r.X + (r.Width - w) / 2 - 1, r.Y + 6, w + 2, r.Height - 12);
                }
                Say(g, value, body, ink, r);
                if (field == n && !fresh)
                {
                    float w = value.Length == 0 ? 0 : g.MeasureString(value, body, PointF.Empty, StringFormat.GenericTypographic).Width;
                    using (var pen = new Pen(blue, 1.2f)) g.DrawLine(pen, r.X + (r.Width + w) / 2 + 2, r.Y + 7, r.X + (r.Width + w) / 2 + 2, r.Bottom - 7);
                }
            }

            using (var pen = new Pen(Color.FromArgb(26, wash))) g.DrawLine(pen, 20, 365, Wide - 20, 365);
            for (int i = 0; i < Presets.Length; i++)
                Swatch(g, Preset(i), Color.FromArgb(255, Color.FromArgb(Presets[i])), hover == PresetId + i, wash, ink);
            for (int i = 0; i < saved.Count; i++) Swatch(g, Slot(i), saved[i], hover == SavedId + i, wash, ink);
            if (saved.Count < MaxSaved)
            {
                RectangleF r = Slot(saved.Count);
                using (var b = new SolidBrush(Color.FromArgb(hover == AddId ? 52 : 24, wash))) g.FillEllipse(b, r);
                float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
                using (var pen = new Pen(ink, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(pen, cx - 4.5f, cy, cx + 4.5f, cy);
                    g.DrawLine(pen, cx, cy - 4.5f, cx, cy + 4.5f);
                }
            }

            Button0(g, Cancel, "Cancel", Color.FromArgb((light ? 18 : 30) + (hover == CancelId ? held == CancelId ? 28 : 14 : 0), wash), ink);
            Button0(g, Done, "Done", hover == DoneId ? held == DoneId ? Color.FromArgb(0, 104, 214) : Color.FromArgb(38, 146, 255) : blue, Color.White);
        }

        static void Say(Graphics g, string text, Font f, Color c, RectangleF r)
        {
            using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(c)) g.DrawStringAA(text, f, b, r, format);
        }

        static void Swatch(Graphics g, RectangleF r, Color c, bool hot, Color wash, Color ink)
        {
            if (hot) r = RectangleF.Inflate(r, 1.5f, 1.5f);
            using (var b = new SolidBrush(c)) g.FillEllipse(b, r);
            using (var pen = new Pen(Color.FromArgb(hot ? 120 : 40, wash))) g.DrawEllipse(pen, r);
        }

        static void Button0(Graphics g, RectangleF r, string label, Color fill, Color ink)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, r.Height / 2))
            using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            Say(g, label, Typography.Text(9.5f, Weight.Medium), ink, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height));
        }

        // SF Symbols "eyedropper": a slanted tube, its collar and the rubber bulb.
        static void Eyedropper(Graphics g, RectangleF r, Color ink)
        {
            GraphicsState state = g.Save();
            g.TranslateTransform(r.X + r.Width / 2, r.Y + r.Height / 2);
            g.RotateTransform(45);
            using (var pen = new Pen(ink, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var b = new SolidBrush(ink))
            {
                using (GraphicsPath bulb = Layered.RoundedRect(new RectangleF(-2.6f, -9.5f, 5.2f, 6.5f), 2.6f)) g.FillPath(b, bulb);
                using (GraphicsPath collar = Layered.RoundedRect(new RectangleF(-4.6f, -3.8f, 9.2f, 2.4f), 1.2f)) g.FillPath(b, collar);
                g.DrawLines(pen, new[] { new PointF(-2.3f, -1.4f), new PointF(-2.3f, 5.5f), new PointF(0, 9.5f), new PointF(2.3f, 5.5f), new PointF(2.3f, -1.4f) });
            }
            g.Restore(state);
        }

        // ---------- open and close: a short fade the compositor paces ----------

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            Redraw();
            driver = new VsyncDriver(this, Step);
            Animate();
        }

        void Animate()
        {
            fadeClock = System.Diagnostics.Stopwatch.StartNew();
            driver.Wake();
        }

        void Step()
        {
            if (IsDisposed || fadeClock == null) return;
            double t = Motion.Scale <= 0 ? 1 : Math.Min(1, fadeClock.Elapsed.TotalMilliseconds / (leaving ? FadeMs * 0.8 : FadeMs));
            alpha = leaving ? 1 - Tokens.EaseOut(t) : Tokens.EaseOut(t);
            alpha = Math.Max(0, Math.Min(1, alpha));
            surface.Present(Handle, Left, Top, (byte)Math.Round(255 * alpha));
            if (t < 1) return;
            driver.Sleep();
            fadeClock = null;
            if (leaving) DialogResult = accepted ? DialogResult.OK : DialogResult.Cancel;
        }

        void Leave0(bool ok)
        {
            if (leaving || driver == null) return;
            accepted = ok; leaving = true;
            Animate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!leaving && e.CloseReason == CloseReason.UserClosing && driver != null) { e.Cancel = true; Leave0(false); return; }
            base.OnFormClosing(e);
        }

        // ---------- eyedropper ----------

        void PickFromScreen()
        {
            if (picking) return;
            picking = true;
            alpha = 0; surface.Present(Handle, Left, Top, 0); LiveBlur.Cloak(this, true); // the sheet is not in the picture
            var wait = new Timer { Interval = 120 };
            wait.Tick += (o, e) =>
            {
                wait.Dispose();
                try
                {
                    Rectangle all = SystemInformation.VirtualScreen;
                    using (var shot = new Bitmap(all.Width, all.Height, PixelFormat.Format32bppPArgb))
                    {
                        using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(all.Location, Point.Empty, all.Size);
                        using (var f = new ColorPickForm(shot, all))
                        {
                            f.ShowDialog(this);
                            Color c;
                            if (TryHex(f.Hex, out c)) Use(c);
                        }
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
                picking = false;
                if (IsDisposed) return;
                LiveBlur.Cloak(this, false);
                alpha = 1; Redraw(); Activate();
            };
            wait.Start();
        }

        // ---------- input ----------

        void Drag(Point pixel)
        {
            var p = new PointF(pixel.X / s, pixel.Y / s);
            if (held == WheelId)
            {
                double dx = p.X - (Wheel.X + Wheel.Width / 2), dy = p.Y - (Wheel.Y + Wheel.Height / 2);
                hue = (Math.Atan2(-dy, dx) * 180 / Math.PI + 360) % 360;
                sat = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / (WheelSize / 2.0));
            }
            else val = Math.Max(0, Math.Min(1, (p.X - Track.X) / Track.Width));
            color = FromHsv(hue, sat, val);
            Redraw();
        }

        void Focus0(int n)
        {
            field = n; fresh = true;
            typed = n == HexId ? Hex(color) : (n == 2 ? color.R : n == 3 ? color.G : color.B).ToString();
        }

        void Typed(string next)
        {
            Color c;
            int v;
            typed = next; fresh = false;
            if (field == HexId) { if (next.Length == 6 && TryHex(next, out c)) Use(c); }
            else if (int.TryParse(next, out v) && v <= 255)
                Use(Color.FromArgb(field == 2 ? v : color.R, field == 3 ? v : color.G, field == 4 ? v : color.B));
        }

        // Leaving a field: a three-digit hex counts too; anything unfinished is dropped.
        void Commit()
        {
            Color c;
            if (field == HexId && typed.Length == 3 && TryHex(typed, out c)) Use(c);
            field = 0;
        }

        void SaveSwatches() { SetCfg.Set(SavedKey, saved.Count == 0 ? null : string.Join(",", saved.Select(Hex).ToArray()), false); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (leaving || picking) return;
            int hit = At(e.Location);
            if (e.Button == MouseButtons.Right && hit >= SavedId) { saved.RemoveAt(hit - SavedId); hover = At(e.Location); SaveSwatches(); Redraw(); return; }
            if (e.Button != MouseButtons.Left) return;
            Commit();
            held = hit; hover = hit;
            if (hit == WheelId || hit == TrackId) { Drag(e.Location); return; }
            if (hit >= HexId && hit <= 4) Focus0(hit);
            if (hit == 0) grab = e.Location;
            Redraw();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (leaving || picking) return;
            if (held == WheelId || held == TrackId) { Drag(e.Location); return; }
            if (held == 0 && e.Button == MouseButtons.Left) // drag the sheet by its background
            {
                Location = new Point(Left + e.X - grab.X, Top + e.Y - grab.Y);
                return;
            }
            int h = At(e.Location);
            if (h != hover) { hover = h; Redraw(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != 0 && !leaving && !picking) { hover = 0; Redraw(); } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || leaving || picking) return;
            int hit = At(e.Location), was = held;
            held = 0;
            if (hit == was)
            {
                if (hit == CancelId) { Leave0(false); return; }
                if (hit == DoneId) { Leave0(true); return; }
                if (hit == DropperId) { PickFromScreen(); return; }
                if (hit == AddId) { if (!saved.Contains(color)) { saved.Add(color); SaveSwatches(); } }
                else if (hit >= SavedId) Use(saved[hit - SavedId]);
                else if (hit >= PresetId) Use(Color.FromArgb(255, Color.FromArgb(Presets[hit - PresetId])));
            }
            Redraw();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (leaving || picking) return true;
            Keys key = keyData & Keys.KeyCode;
            if (keyData == Keys.Escape) { Leave0(false); return true; }
            if (key == Keys.Enter) { if (field == 0) Leave0(true); else { Commit(); Redraw(); } return true; }
            if (key == Keys.Tab)
            {
                int next = (keyData & Keys.Shift) != 0 ? (field <= 1 ? 4 : field - 1) : field % 4 + 1;
                Commit(); Focus0(next); Redraw();
                return true;
            }
            if (field != 0 && key == Keys.Back) { Typed(fresh || typed.Length == 0 ? "" : typed.Substring(0, typed.Length - 1)); Redraw(); return true; }
            if (keyData == (Keys.Control | Keys.C)) { try { Clipboard.SetText(field > HexId ? typed : "#" + Hex(color)); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } return true; }
            if (keyData == (Keys.Control | Keys.V))
            {
                try
                {
                    Color c;
                    if (TryHex(Clipboard.GetText(), out c)) { Use(c); field = 0; Redraw(); }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (field == 0 || leaving) return;
            char c = char.ToUpperInvariant(e.KeyChar);
            bool ok = char.IsDigit(c) || (field == HexId && c >= 'A' && c <= 'F');
            e.Handled = true;
            if (!ok) return;
            string next = fresh ? c.ToString() : typed + c;
            if (next.Length > (field == HexId ? 6 : 3) || (field != HexId && int.Parse(next) > 255)) return;
            Typed(next);
            Redraw();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (driver != null) { driver.Dispose(); driver = null; }
                if (surface != null) { surface.Dispose(); surface = null; }
                if (wheel != null) { wheel.Dispose(); wheel = null; }
            }
            base.Dispose(disposing);
        }
    }
}
