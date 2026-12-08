// Island additions: high-load alert with GPU reading, color picker, copy text from the screen (built-in Windows OCR),
// time zone answers and the long-press quick-actions bar. No hooks, no processes (apps the user adds are opened by the shell).
// Settings keys (dock.txt): island-gpu, island-load-alert, island-battery-10, island-timezones, island-drag-share,
// island-picker, island-ocr (on by default), island-quickbar (on by default), island-quick-actions, island-quick-apps.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace MacDock
{
    static class PlusCfg
    {
        public static bool On(string name) { return SetCfg.GetBool("island-" + name, true); }
    }

    // Busiest GPU engine, from the "GPU Engine" performance counters. Reading them is slow: worker threads only.
    static class GpuLoad
    {
        static Dictionary<string, CounterSample> last = new Dictionary<string, CounterSample>();
        static PerformanceCounterCategory category;
        static bool missing;

        public static int Read()
        {
            if (missing) return -1;
            try
            {
                if (category == null) category = new PerformanceCounterCategory("GPU Engine");
                InstanceDataCollection col = category.ReadCategory()["Utilization Percentage"];
                if (col == null) return -1;
                var now = new Dictionary<string, CounterSample>();
                var engines = new Dictionary<string, float>(); // one engine's load is the sum over processes
                foreach (InstanceData d in col.Values)
                {
                    now[d.InstanceName] = d.Sample;
                    CounterSample before;
                    if (!last.TryGetValue(d.InstanceName, out before)) continue;
                    int at = d.InstanceName.IndexOf("_luid_", StringComparison.Ordinal);
                    string engine = at < 0 ? d.InstanceName : d.InstanceName.Substring(at);
                    float sum; engines.TryGetValue(engine, out sum);
                    engines[engine] = sum + CounterSample.Calculate(before, d.Sample);
                }
                bool first = last.Count == 0;
                last = now;
                return first || engines.Count == 0 ? -1 : (int)Math.Max(0, Math.Min(100, engines.Values.Max()));
            }
            catch (Exception ex) { missing = true; Program.Log("GPU counters: " + ex.Message); return -1; }
        }
    }

    // "time in tokyo", "3pm london to tokyo", "15:30 in new york" (from local time when only one city is given).
    static class ZoneAnswers
    {
        static readonly Regex Now = new Regex(@"^(?:what(?:'s| is) the )?time (?:in|at) (?<b>[a-z .]+)$");
        static readonly Regex At = new Regex(@"^(?<h>\d{1,2})(?::(?<m>\d\d))?\s*(?<ap>am|pm)?\s+(?:(?:in\s+)?(?<a>[a-z .]+?)\s+)?(?:to|in)\s+(?<b>[a-z .]+)$");

        public static string Answer(string input, out string note)
        {
            note = "";
            if (!PlusCfg.On("timezones")) return null;
            string s = input.ToLowerInvariant().Trim();
            Match m = Now.Match(s);
            if (m.Success)
            {
                TimeZoneInfo z = Cities.Zone(m.Groups["b"].Value.Trim());
                if (z == null) return null;
                DateTime t = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, z);
                note = t.ToString("dddd d MMM", CultureInfo.CurrentCulture);
                return t.ToString("t", CultureInfo.CurrentCulture);
            }
            m = At.Match(s);
            if (!m.Success || (!m.Groups["ap"].Success && !m.Groups["m"].Success)) return null; // "5 in to cm" is a length
            int h = int.Parse(m.Groups["h"].Value), min = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : 0;
            if (m.Groups["ap"].Success) { if (h < 1 || h > 12) return null; h = h % 12 + (m.Groups["ap"].Value == "pm" ? 12 : 0); }
            if (h > 23 || min > 59) return null;
            TimeZoneInfo from = m.Groups["a"].Success ? Cities.Zone(m.Groups["a"].Value.Trim()) : TimeZoneInfo.Local;
            TimeZoneInfo to = Cities.Zone(m.Groups["b"].Value.Trim());
            if (from == null || to == null) return null;
            DateTime day = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, from).Date, local = day.AddHours(h).AddMinutes(min);
            if (from.IsInvalidTime(local)) local = local.AddHours(1);
            DateTime there = TimeZoneInfo.ConvertTime(local, from, to);
            int shift = (there.Date - day).Days;
            note = shift == 0 ? "Same day" : shift > 0 ? "Next day" : "Previous day";
            return there.ToString("t", CultureInfo.CurrentCulture);
        }
    }

    // Frozen copy of the screen: click a pixel to copy its hex value. Esc or right-click cancels.
    sealed class ColorPickForm : Form
    {
        readonly Bitmap shot;
        Point at;
        public string Hex;

        public ColorPickForm(Bitmap frozen, Rectangle screen)
        {
            shot = frozen;
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; Bounds = screen;
            ShowInTaskbar = false; TopMost = true; DoubleBuffered = true; KeyPreview = true; Cursor = Cursors.Cross;
            at = new Point(Cursor.Position.X - screen.X, Cursor.Position.Y - screen.Y);
        }

        Color Under(Point p) { return shot.GetPixel(Math.Max(0, Math.Min(shot.Width - 1, p.X)), Math.Max(0, Math.Min(shot.Height - 1, p.Y))); }
        static string HexOf(Color c) { return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }
        Rectangle Loupe(Point p) { int x = p.X + 24, y = p.Y + 24; if (x + 150 > Width) x = p.X - 174; if (y + 178 > Height) y = p.Y - 202; return new Rectangle(x, y, 150, 178); }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.DrawImage(shot, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
            Rectangle box = Loupe(at), zoom = new Rectangle(box.X, box.Y, 150, 150);
            g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.Half;
            g.FillRectangle(Brushes.Black, box);
            g.DrawImage(shot, zoom, new Rectangle(at.X - 7, at.Y - 7, 15, 15), GraphicsUnit.Pixel);
            g.DrawRectangle(Pens.White, zoom.X + 70, zoom.Y + 70, 10, 10);
            Color c = Under(at);
            using (var b = new SolidBrush(c)) g.FillRectangle(b, box.X + 8, box.Y + 156, 16, 16);
            using (var f = Typography.Pixel(14, FontStyle.Regular, null))
                g.DrawStringAA(HexOf(c), f, Brushes.White, box.X + 32, box.Y + 154);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            Invalidate(Rectangle.Inflate(Loupe(at), 2, 2));
            at = e.Location;
            Invalidate(Rectangle.Inflate(Loupe(at), 2, 2));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) Hex = HexOf(Under(e.Location));
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); }
    }

    static class ScreenText
    {
        // Worker thread. Null: Windows has no OCR language installed.
        public static string Read(Bitmap source)
        {
            OcrEngine engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) return null;
            double k = Math.Min(1.0, OcrEngine.MaxImageDimension / (double)Math.Max(source.Width, source.Height));
            if (k >= 1 && Math.Max(source.Width, source.Height) * 2 <= OcrEngine.MaxImageDimension) k = 2; // small text reads better doubled
            using (var bmp = new Bitmap(Math.Max(40, (int)(source.Width * k)), Math.Max(40, (int)(source.Height * k)), PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(source, 0, 0, (int)(source.Width * k), (int)(source.Height * k));
                }
                var bytes = new byte[bmp.Width * bmp.Height * 4];
                BitmapData d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                Marshal.Copy(d.Scan0, bytes, 0, bytes.Length);
                bmp.UnlockBits(d);
                var writer = new DataWriter();
                writer.WriteBytes(bytes);
                using (var soft = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied))
                    return string.Join("\r\n", WinRt.Wait(engine.RecognizeAsync(soft)).Lines.Select(l => l.Text));
            }
        }
    }

    // The quick-actions bar: a glass strip under the island. Closes on a click, on Esc or when focus leaves.
    sealed class QuickBar : Form
    {
        public sealed class Item { public string Label, Glyph; public Image Icon; public Action Run; }
        static QuickBar open;
        readonly List<Item> items;
        readonly float s;
        int hot = -1;

        public static void Open(List<Item> items, int centerX, int top, float scale)
        {
            if (open != null && !open.IsDisposed) open.Close();
            if (items.Count == 0) return;
            open = new QuickBar(items, scale);
            Rectangle screen = Screen.FromPoint(new Point(centerX, top)).Bounds;
            open.Location = new Point(Math.Max(screen.Left + 8, Math.Min(screen.Right - open.Width - 8, centerX - open.Width / 2)), top);
            open.Show();
            open.Activate();
        }

        QuickBar(List<Item> list, float scale)
        {
            items = list; s = scale;
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false; TopMost = true; DoubleBuffered = true; KeyPreview = true;
            BackColor = Color.FromArgb(28, 28, 30);
            ClientSize = new Size((int)((items.Count * 74 + 16) * s), (int)(72 * s));
            using (var path = Layered.RoundedRect(new RectangleF(0, 0, Width, Height), 24 * s)) Region = new Region(path);
        }

        int ItemAt(Point p) { int i = (int)((p.X - 8 * s) / (74 * s)); return p.X >= 8 * s && i < items.Count ? i : -1; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            GlassRim.Draw(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 24 * s, s, false, false);
            var fmt = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using (var font = Typography.Pixel(11 * s, FontStyle.Regular, string.Concat(items.Select(x => x.Label))))
                for (int i = 0; i < items.Count; i++)
                {
                    var cell = new RectangleF(8 * s + i * 74 * s, 6 * s, 74 * s, 60 * s);
                    if (i == hot)
                        using (var path = Layered.RoundedRect(cell, 14 * s))
                        using (var b = new SolidBrush(Color.FromArgb(34, 255, 255, 255))) g.FillPath(b, path);
                    float cx = cell.X + cell.Width / 2f, cy = cell.Y + 22 * s;
                    if (items[i].Icon != null) g.DrawImage(items[i].Icon, cx - 12 * s, cy - 12 * s, 24 * s, 24 * s);
                    else IslandSharp.Cc(g, items[i].Glyph, cx, cy, 0.95f * s, Color.White);
                    g.DrawStringAA(items[i].Label, Typography.FontFor(font, items[i].Label), Brushes.White, new RectangleF(cell.X + 3, cell.Y + 40 * s, cell.Width - 6, 18 * s), fmt);
                }
        }

        protected override void OnMouseMove(MouseEventArgs e) { int i = ItemAt(e.Location); if (i != hot) { hot = i; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { hot = -1; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            int i = ItemAt(e.Location);
            if (e.Button != MouseButtons.Left || i < 0) return;
            Action run = items[i].Run;
            Close();
            try { run(); } catch (Exception ex) { Program.Log("Quick action: " + ex.Message); }
        }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); BeginInvoke((Action)Close); }
    }

    sealed partial class IslandForm
    {
        // ---------- high-load alert (hub thread, once a second) ----------

        [DllImport("kernel32.dll", EntryPoint = "GetSystemTimes")] static extern bool LoadTimes(out long idle, out long kernel, out long user);
        long loadIdle, loadTotal;
        int loadHigh;
        DateTime loadSaid = DateTime.MinValue;

        void CheckLoad()
        {
            if (!PlusCfg.On("load-alert")) { loadHigh = 0; return; }
            long idle, kernel, user;
            if (!LoadTimes(out idle, out kernel, out user)) return;
            long total = kernel + user, span = total - loadTotal;
            int cpu = loadTotal == 0 || span <= 0 ? 0 : (int)(100 - (idle - loadIdle) * 100 / span);
            loadIdle = idle; loadTotal = total;
            loadHigh = cpu >= 90 ? loadHigh + 1 : 0;
            // 30 s in a row, and at most once in 10 minutes.
            if (loadHigh < 30 || (DateTime.Now - loadSaid).TotalMinutes < 10) return;
            loadSaid = DateTime.Now; loadHigh = 0;
            MorePop("High CPU load", cpu + "%", "cpu", PopOrange, 4);
        }

        // ---------- color picker and screen text ----------

        static Bitmap GrabScreen(Rectangle all)
        {
            var bmp = new Bitmap(all.Width, all.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(all.Location, Point.Empty, all.Size);
            return bmp;
        }

        // The panel closes first so it is not in the picture.
        void AfterPanel(Action a)
        {
            ClosePanel();
            var t = new Timer { Interval = 450 };
            t.Tick += delegate { t.Stop(); t.Dispose(); try { a(); } catch (Exception ex) { Program.Log("Island tool: " + ex.Message); } };
            t.Start();
        }

        void PickColor()
        {
            AfterPanel(delegate
            {
                Rectangle all = SystemInformation.VirtualScreen;
                Bitmap bmp = GrabScreen(all);
                var f = new ColorPickForm(bmp, all);
                f.FormClosed += delegate
                {
                    bmp.Dispose();
                    if (f.Hex == null) return;
                    try { Clipboard.SetText(f.Hex); } catch { ActionToast("Copy failed", "Clipboard is busy", "doc.on.doc", PopRed, 2.5); return; }
                    ActionToast(f.Hex, "Copied", "doc.on.doc", ColorTranslator.FromHtml(f.Hex), 3);
                };
                f.Show();
                f.Activate();
            });
        }

        void CopyScreenText()
        {
            AfterPanel(delegate
            {
                Rectangle all = SystemInformation.VirtualScreen;
                Bitmap bmp = GrabScreen(all);
                var picker = new ShotPicker(bmp, all, false);
                picker.FormClosed += delegate
                {
                    Rectangle r = Rectangle.Intersect(picker.Picked, new Rectangle(Point.Empty, bmp.Size));
                    Bitmap part = r.Width > 2 && r.Height > 2 ? bmp.Clone(r, PixelFormat.Format32bppPArgb) : null;
                    bmp.Dispose();
                    if (part != null) ReadPart(part);
                };
                picker.Show();
                picker.Activate();
            });
        }

        void ReadPart(Bitmap part)
        {
            var t = new System.Threading.Thread(delegate ()
            {
                string text = null, error = null;
                try { text = ScreenText.Read(part); if (text == null) error = "No OCR language installed"; }
                catch (Exception ex) { error = "Couldn't read the text"; Program.Log("OCR: " + ex.Message); }
                finally { part.Dispose(); }
                OnUi(delegate
                {
                    if (error == null && text.Length == 0) error = "No text found";
                    if (error == null) try { Clipboard.SetText(text, TextDataFormat.UnicodeText); } catch { error = "Clipboard is busy"; }
                    if (error != null) ActionToast("Copy text", error, "doc.on.doc", PopRed, 3);
                    else ActionToast("Text copied", text.Length + " characters", "doc.on.doc", PopBlue, 3);
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---------- long-press quick actions ----------

        public static readonly string[][] QuickChoices =
        {
            new[] { "color", "Pick color", "eyedropper" }, new[] { "ocr", "Copy text", "text.viewfinder" },
            new[] { "shot", "Screenshot", "shot" }, new[] { "mute", "Mute mic", "mic.fill" }, new[] { "calc", "Calculator", "calculator" },
        };

        public static List<string> QuickKeys()
        {
            string v = SetCfg.Get("island-quick-actions");
            return v == null ? QuickChoices.Select(c => c[0]).ToList() : v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        public static List<string> QuickApps() { return (SetCfg.Get("island-quick-apps") ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList(); }

        void OpenQuickBar()
        {
            var items = new List<QuickBar.Item>();
            foreach (string key in QuickKeys())
            {
                string[] c = QuickChoices.FirstOrDefault(q => q[0] == key);
                if (c == null || (key == "color" && !PlusCfg.On("picker")) || (key == "ocr" && !PlusCfg.On("ocr"))) continue;
                string k = key;
                items.Add(new QuickBar.Item { Label = c[1], Glyph = c[2], Run = delegate
                {
                    if (k == "color") PickColor();
                    else if (k == "ocr") CopyScreenText();
                    else if (k == "shot") AfterPanel(delegate { ScreenCapture.Take(ShotKind.Region, 0, ScreenCapture.SaveToFile); });
                    else if (k == "mute") { bool m; if (MicMute.Get(out m)) MicMute.Set(!m); }
                    else OpenEntry(true);
                } });
            }
            foreach (string app in QuickApps())
            {
                string path = app;
                Image icon = null;
                try { icon = ShellIcons.Load(path, 48); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                items.Add(new QuickBar.Item { Label = Typography.Safe(Path.GetFileNameWithoutExtension(path)), Glyph = "window", Icon = icon, Run = delegate { ClosePanel(); Process.Start(path); } });
            }
            ClosePanel();
            QuickBar.Open(items, Left + Width / 2, Top + (int)(48 * Ds), Math.Max(1f, DeviceDpi / 96f));
        }

        Timer quickHold;
        Point quickFrom;

        // A still press on the top strip of the open island (where the pill was). True: the press belongs to the bar.
        bool QuickPressDown(Point p)
        {
            if (!PlusCfg.On("quickbar") || editing || p.Y > 30 * Ds || hits.Any(h => h.Rect.Contains(p))) return false;
            if (quickHold == null)
            {
                quickHold = new Timer { Interval = 450 };
                quickHold.Tick += delegate
                {
                    quickHold.Stop();
                    Point now = PointToClient(Cursor.Position);
                    if (MouseButtons != MouseButtons.Left || Math.Abs(now.X - quickFrom.X) > 12 || Math.Abs(now.Y - quickFrom.Y) > 12) return;
                    editPressDone = true; // the release is not a click
                    OpenQuickBar();
                };
            }
            quickFrom = PointToClient(Cursor.Position);
            quickHold.Start();
            return true;
        }
    }

    sealed partial class SettingsForm
    {
        void IslandPlusSettings()
        {
            Head("Island tools");
            SetCard c = NewCard();
            HubToggle(c, "GPU in system glance", "island-gpu", true);
            HubToggle(c, "High CPU load alert", "island-load-alert", true);
            HubToggle(c, "Battery alert at 10% and unplug reminder", "island-battery-10", true);
            HubToggle(c, "Time zones in the calculator", "island-timezones", true);
            HubToggle(c, "Drag held files onto File Share and other tiles", "island-drag-share", true);
            HubToggle(c, "Color picker", "island-picker", true);
            HubToggle(c, "Copy text from the screen", "island-ocr", true);
            Note("Time zones: type \"time in Tokyo\" or \"3pm London to Tokyo\".");

            SportsSettings();

            Head("Quick actions");
            c = NewCard();
            HubToggle(c, "Long-press the top of the island for quick actions", "island-quickbar", true);
            List<string> keys = IslandForm.QuickKeys();
            foreach (string[] q in IslandForm.QuickChoices)
            {
                string key = q[0];
                Toggle(c, q[1], keys.Contains(key), v =>
                {
                    List<string> k = IslandForm.QuickKeys();
                    k.Remove(key);
                    if (v) k.Add(key);
                    SetCfg.Set("island-quick-actions", string.Join(",", k), false);
                });
            }
            foreach (string app in IslandForm.QuickApps())
            {
                string path = app;
                Link(c, Path.GetFileNameWithoutExtension(path), "Remove", () =>
                {
                    SetCfg.Set("island-quick-apps", string.Join("|", IslandForm.QuickApps().Where(a => a != path)), false);
                    BuildPage(current);
                });
            }
            Link(c, "Add an app", null, () =>
            {
                string path = PickApp();
                if (path == null) return;
                SetCfg.Set("island-quick-apps", string.Join("|", IslandForm.QuickApps().Where(a => a != path).Concat(new[] { path })), false);
                BuildPage(current);
            });
        }
    }
}
