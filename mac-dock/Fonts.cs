// The user's font choice: presets, installed fonts (found through the Fonts registry and loaded from their files, never
// looked up by name), imported .ttf/.otf files (loaded privately, nothing is installed) and a text size scale.
// Saved in dock.txt as "@font = Family" and "@font-scale 110". Typography applies it when MacDock starts.
// SF Pro is never bundled or preset (Apple's licence); the default is the bundled Inter.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MacDock
{
    static class AppFont
    {
        public static readonly int[] Scales = { 90, 92, 100, 110, 115, 120, 130 };

        // What this MacDock process started with (Typography reads the font once, at start): Settings compares against it to offer Apply.
        public static readonly string RunFamily = SetCfg.Get("font") ?? "";
        public static readonly int RunScale = (int)Math.Round(ReadScale() * 100);

        // The central factory for new code: cached (never dispose it), user's family and size, falling back to Inter then Segoe UI.
        // Point sizes follow the system DPI and the size scale.
        public static Font Make(float points, FontStyle style = FontStyle.Regular)
        {
            return Typography.Text(points, (style & FontStyle.Bold) != 0 ? Weight.Semibold : Weight.Regular);
        }

        public static string ImportDir { get { return Path.Combine(AppPaths.DataDir, "fonts"); } }

        public static float ReadScale()
        {
            int v;
            if (!int.TryParse(SetCfg.Get("font-scale"), out v)) return 1f;
            return Math.Max(90, Math.Min(130, v)) / 100f;
        }

        // ---- installed fonts, from the registry's face names ----
        internal sealed class Face { public string File; public int Order; public bool Bold; }
        static Dictionary<string, List<Face>> index;
        static readonly Regex Tail = new Regex(@"[\s\-_]+(Regular|Normal|Book|Thin|Hairline|(Extra|Ultra|Semi|Demi)[\s\-]?(Light|Bold)|Light|Medium|Bold|Black|Heavy|Italic|Oblique|[1-9]00)$", RegexOptions.IgnoreCase);

        static Dictionary<string, List<Face>> Index()
        {
            if (index != null) return index;
            var map = new Dictionary<string, List<Face>>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                try
                {
                    using (var k = root.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts"))
                    {
                        if (k == null) continue;
                        foreach (string value in k.GetValueNames())
                        {
                            string file = k.GetValue(value) as string;
                            if (string.IsNullOrEmpty(file)) continue;
                            string ext = Path.GetExtension(file).ToLowerInvariant();
                            if (ext != ".ttf" && ext != ".otf" && ext != ".ttc") continue;
                            if (!Path.IsPathRooted(file)) file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
                            string names = value; int p = names.IndexOf(" ("); if (p > 0) names = names.Substring(0, p);
                            foreach (string part in names.Split('&')) AddFace(map, part.Trim(), file);
                        }
                    }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            return index = map;
        }

        static void AddFace(Dictionary<string, List<Face>> map, string face, string file)
        {
            string family = face, tail = "";
            for (Match m = Tail.Match(family); m.Success; m = Tail.Match(family)) { tail = m.Value + tail; family = family.Substring(0, m.Index); }
            string t = tail.ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
            if (family.Length == 0 || t.Contains("italic") || t.Contains("oblique")) return;
            int order = t == "" || t == "regular" || t == "normal" || t == "book" || t == "400" ? 0 : t == "medium" || t == "500" ? 1 : t == "semibold" || t == "demibold" || t == "600" ? 2 : t == "bold" || t == "700" ? 3 : -1;
            if (order < 0) return;
            List<Face> list;
            if (!map.TryGetValue(family, out list)) map[family] = list = new List<Face>();
            list.Add(new Face { File = file, Order = order, Bold = order == 3 });
        }

        static string FamilyOf(string file)
        {
            try { using (var pc = new PrivateFontCollection()) { pc.AddFontFile(file); return pc.Families[0].Name; } }
            catch { return null; }
        }

        // The font files for a family, regular face first; empty when it is neither imported nor installed.
        internal static List<Face> Faces(string family)
        {
            var result = new List<Face>();
            if (string.IsNullOrEmpty(family)) return result;
            try
            {
                if (Directory.Exists(ImportDir))
                    foreach (string file in Directory.GetFiles(ImportDir))
                    {
                        if (!string.Equals(FamilyOf(file), family, StringComparison.OrdinalIgnoreCase)) continue;
                        string n = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                        if (n.Contains("italic")) continue;
                        bool bold = n.EndsWith("bold") && !n.EndsWith("semibold") && !n.EndsWith("extrabold");
                        result.Add(new Face { File = file, Bold = bold, Order = bold ? 3 : n.EndsWith("regular") ? 0 : 1 });
                    }
                if (result.Count == 0)
                {
                    // Segoe UI Variable is one variable file that holds the Text, Display and Small families.
                    string key = family.StartsWith("Segoe UI Variable", StringComparison.OrdinalIgnoreCase) ? "Segoe UI Variable" : family;
                    List<Face> list;
                    if (Index().TryGetValue(key, out list)) result.AddRange(list.Where(f => File.Exists(f.File)));
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return result.OrderBy(f => f.Order).ToList();
        }

        public static List<string> InstalledFamilies()
        {
            var all = new HashSet<string>(Index().Keys, StringComparer.OrdinalIgnoreCase);
            try { if (Directory.Exists(ImportDir)) foreach (string f in Directory.GetFiles(ImportDir)) { string n = FamilyOf(f); if (n != null) all.Add(n); } }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return all.OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // A family for previews, loaded from its file; null if it cannot be loaded.
        static readonly Dictionary<string, FontFamily> previews = new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
        static readonly List<PrivateFontCollection> keep = new List<PrivateFontCollection>();
        public static FontFamily Preview(string family)
        {
            FontFamily ff;
            if (previews.TryGetValue(family, out ff)) return ff;
            var faces = Faces(family);
            if (faces.Count > 0)
                try
                {
                    var pc = new PrivateFontCollection(); pc.AddFontFile(faces[0].File); keep.Add(pc);
                    ff = pc.Families.FirstOrDefault(f => string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase)) ?? pc.Families[0];
                }
                catch { ff = null; }
            return previews[family] = ff;
        }

        // ---- presets: only those whose font is present are offered ----
        public sealed class Preset { public string Name, Family; public int Scale; } // Family null: the default; Scale 0: keep

        public static List<Preset> Presets()
        {
            var list = new List<Preset>();
            list.Add(new Preset { Name = "San Francisco style (Inter, default)" });
            Action<string, string[]> add = (name, families) =>
            {
                string f = families.FirstOrDefault(x => Faces(x).Count > 0);
                if (f != null) list.Add(new Preset { Name = name + " (" + f + ")", Family = f });
            };
            add("Display headings", new[] { "Inter Display" });
            add("Rounded", new[] { "Nunito", "Segoe UI Rounded", "Quicksand" });
            foreach (string f in new[] { "Geist", "Figtree", "Public Sans", "Plus Jakarta Sans" }) add("SF-like", new[] { f });
            add("System", new[] { "Segoe UI Variable Text", "Segoe UI" });
            add("Mono", new[] { "Cascadia Mono", "Cascadia Code", "Consolas" });
            add("Serif", new[] { "Georgia", "Cambria" });
            list.Add(new Preset { Name = "Compact size (92%)", Scale = 92 });
            list.Add(new Preset { Name = "Large size (115%)", Scale = 115 });
            return list;
        }

        // Copies the file into MacDock's data folder and returns its family name; throws if it is not a usable font.
        public static string Import(string source)
        {
            string family = FamilyOf(source);
            if (family == null) throw new InvalidDataException("This file could not be read as a font (some .otf files are not supported).");
            Directory.CreateDirectory(ImportDir);
            string target = Path.Combine(ImportDir, Path.GetFileName(source));
            if (!File.Exists(target)) File.Copy(source, target);
            previews.Remove(family);
            return family;
        }
    }

    // Sample text drawn in the chosen font.
    sealed class FontSample : Control
    {
        string family;
        public FontSample(string family)
        {
            this.family = family;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = 92;
        }
        public string Family { set { family = value; Invalidate(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(SetUi.Content);
            Typography.Prepare(g);
            FontFamily ff = string.IsNullOrEmpty(family) ? Typography.Body().FontFamily : AppFont.Preview(family);
            if (ff == null) { SetText.DrawText(g, "This font cannot be previewed.", Typography.Body(), ClientRectangle, SetUi.Dim, TextFormatFlags.Left); return; }
            FontStyle st = ff.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold;
            using (var big = new Font(ff, 18f, st)) using (var small = new Font(ff, 10.5f, st))
            using (var text = new SolidBrush(SetUi.Text)) using (var dim = new SolidBrush(SetUi.Dim))
            using (var sf = Typography.Format())
            {
                g.DrawStringAA("The quick brown fox  9:41", big, text, new RectangleF(4, 0, Width - 8, Height / 2), sf);
                g.DrawStringAA("ABCDEFGHIJKLMNOPQRSTUVWXYZ abcdefghijklmnopqrstuvwxyz", small, dim, new RectangleF(4, Height / 2, Width - 8, Height / 2), sf);
            }
        }
    }

    sealed class ApplyPill : Control
    {
        bool hot, down;
        public ApplyPill()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.Transparent; Size = new Size(84, 28); Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 2, Height - 2);
            float d = r.Height;
            Color fill = down ? Color.FromArgb(0, 102, 214) : hot ? Color.FromArgb(40, 150, 255) : Color.FromArgb(10, 132, 255);
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(r.X, r.Y, d, d, 90, 180); path.AddArc(r.Right - d, r.Y, d, d, 270, 180); path.CloseFigure();
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            }
            Typography.Prepare(g);
            var f = Typography.Text(10.5f, Weight.Semibold); // cached: never dispose
            using (var w = new SolidBrush(Color.White)) using (var sf = Typography.Format())
            {
                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                g.DrawStringAA("Apply", f, w, new RectangleF(0, 0, Width, Height), sf);
            }
        }
    }

    // Searchable list of every installed and imported font, with a live preview.
    sealed class FontPicker : Form
    {
        public string Picked;
        public FontPicker(string current)
        {
            Text = "Choose a font"; ClientSize = new Size(560, 520); StartPosition = FormStartPosition.CenterParent;
            MacLook.Sheet(this, true); MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            Font = Typography.Body(); BackColor = SetUi.Content; ForeColor = SetUi.Text;
            var all = AppFont.InstalledFamilies();
            var search = new TextBox { Bounds = new Rectangle(14, 14, 532, 26), BackColor = SetUi.Card, ForeColor = SetUi.Text };
            var list = new ListBox { Bounds = new Rectangle(14, 50, 532, 310), BackColor = SetUi.Card, ForeColor = SetUi.Text, IntegralHeight = false };
            var sample = new FontSample(current) { Bounds = new Rectangle(14, 370, 532, 92) };
            var ok = new Button { Text = "Use font", DialogResult = DialogResult.OK, Bounds = new Rectangle(436, 474, 110, 32), FlatStyle = FlatStyle.Flat };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(316, 474, 110, 32), FlatStyle = FlatStyle.Flat };
            Action fill = () =>
            {
                string q = search.Text.Trim();
                list.BeginUpdate(); list.Items.Clear();
                list.Items.AddRange(all.Where(n => q.Length == 0 || n.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0).ToArray());
                list.EndUpdate();
            };
            search.TextChanged += (s, e) => fill();
            list.SelectedIndexChanged += (s, e) => { Picked = list.SelectedItem as string; ok.Enabled = Picked != null; if (Picked != null) sample.Family = Picked; };
            list.DoubleClick += (s, e) => { if (Picked != null) DialogResult = DialogResult.OK; };
            ok.Enabled = false;
            MacLook.Pill(ok, true); MacLook.Pill(cancel, false);
            list.BorderStyle = BorderStyle.None; search.BorderStyle = BorderStyle.FixedSingle;
            if (SetUi.Dark) list.HandleCreated += (s, e) => MacLook.SetWindowTheme(list.Handle, "DarkMode_Explorer", null);
            Controls.AddRange(new Control[] { search, list, sample, cancel, ok });
            AcceptButton = ok; CancelButton = cancel;
            fill();
        }
    }

    sealed partial class SettingsForm
    {
        // Picks are held here until Apply: the font is read once when MacDock starts, so applying saves it and restarts.
        bool fontPending; string pendFamily; int pendScale;
        string ShownFamily { get { return fontPending ? pendFamily : SetCfg.Get("font"); } }
        int ShownScale { get { return fontPending ? pendScale : (int)Math.Round(AppFont.ReadScale() * 100); } }

        void ChooseFont(string family, int scale)
        {
            int s = scale > 0 ? scale : ShownScale;
            pendFamily = family; pendScale = s; fontPending = true;
            BuildPage(current);
        }

        void ApplyFont()
        {
            SetCfg.Set("font", string.IsNullOrEmpty(pendFamily) ? null : pendFamily, true);
            SetCfg.Set("font-scale", pendScale == 100 ? null : pendScale.ToString(), false);
            fontPending = false;
            SetUi.RestartApp();
        }

        void FontControls()
        {
            Head("Font family");
            string family = ShownFamily;
            int percent = ShownScale;
            Add(new FontSample(family) { Tag = "card" });
            SetCard c = NewCard();
            Info(c, "Selected font", string.IsNullOrEmpty(family) ? "Default" : family);
            Action<AppFont.Preset> presetRow = preset =>
            {
                bool on = preset.Scale > 0 ? percent == preset.Scale : string.Equals(family ?? "", preset.Family ?? "", StringComparison.OrdinalIgnoreCase);
                Link(c, preset.Name, on ? "\u2713" : null, () => ChooseFont(preset.Scale > 0 ? family : preset.Family, preset.Scale > 0 ? preset.Scale : 0));
            };
            foreach (AppFont.Preset p in AppFont.Presets()) if (p.Scale <= 0) presetRow(p);
            Head("Text size");
            c = NewCard();
            foreach (AppFont.Preset p in AppFont.Presets()) if (p.Scale > 0) presetRow(p);
            Link(c, "Text size", percent + "%", () =>
            {
                int i = Array.IndexOf(AppFont.Scales, percent);
                ChooseFont(family, AppFont.Scales[(i + 1) % AppFont.Scales.Length]);
            });
            Head("Manage fonts");
            c = NewCard();
            Link(c, "All installed fonts...", null, () =>
            {
                using (var picker = new FontPicker(family))
                    if (picker.ShowDialog(this) == DialogResult.OK && picker.Picked != null) ChooseFont(picker.Picked, 0);
            });
            Link(c, "Import font file...", ".ttf / .otf", () =>
            {
                using (var open = new MacOpenDialog { Filter = "Fonts (*.ttf;*.otf)|*.ttf;*.otf", Title = "Import font file" })
                {
                    if (open.ShowDialog(this) != DialogResult.OK) return;
                    try { ChooseFont(AppFont.Import(open.FileName), 0); }
                    catch (Exception ex) { MacBox.Show(this, "Could not import the font:\n" + ex.Message, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }
            });
            Link(c, "Reset to default", null, () => ChooseFont(null, 100));
            bool changed = fontPending && (!string.Equals(pendFamily ?? "", AppFont.RunFamily, StringComparison.OrdinalIgnoreCase) || pendScale != AppFont.RunScale);
            if (changed)
            {
                SetCard ac = NewCard();
                var row = new SetRow("Apply font and text size");
                var btn = new ApplyPill();
                btn.Click += (s, e) => ApplyFont();
                row.SetWidget(btn);
                ac.Add(row);
                Note("MacDock restarts to apply the font everywhere.");
            }
            else Note("Pick a font or size, then press Apply.");
        }
    }
}
