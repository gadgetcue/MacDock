// The "Applications panel" Launchpad style (macOS 27 Spotlight app browser): a centred glass panel with a title header,
// category chips, a grid split into category sections (or a list) and a "..." view menu. "Classic" keeps the old layout.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class MissionControl
    {
        public static bool PanelStyle { get { return StyleName == "panel"; } }
        static bool ListSetting { get { return SetCfg.Get("launchpad-view") == "list"; } }

        readonly bool panelStyle = PanelStyle; // fixed for this window; a changed setting rebuilds the hidden spare

        // Reference screenshots are 1600 x 1041: every panel measure is in those units.
        float S { get { return Math.Max(1f, Math.Min(Height / 1041f, Width / 1000f)); } }
        int Px(float v) { return (int)Math.Round(v * S); }

        bool ListView { get { return panelStyle && (search.Length > 0 || ListSetting); } }
        bool Sectioned { get { return panelStyle && search.Length == 0 && openFolder == null && category == "All"; } }
        int PanelRadius { get { return panelStyle ? Px(26) : 28; } }

        Font nameFont, chipFont, headFont;
        static Font PixelFont(float px, Weight weight)
        {
            float dpi;
            using (var b = new Bitmap(1, 1)) dpi = b.VerticalResolution;
            return Typography.Text(px * 72f / Math.Max(72f, dpi), weight);
        }
        Font NameFont { get { return !panelStyle ? titleFont : nameFont ?? (nameFont = PixelFont(14f * S, Weight.Regular)); } }
        Font ChipFont { get { return !panelStyle ? titleFont : chipFont ?? (chipFont = PixelFont(14.5f * S, Weight.Medium)); } }
        Font HeadFont { get { return headFont ?? (headFont = PixelFont(27f * S, Weight.Regular)); } }

        Rectangle HeaderRect { get { Rectangle pn = PanelRect; return new Rectangle(pn.Left, pn.Top, pn.Width, Px(60)); } }

        // ---------- sections and layout ----------

        readonly List<int> dividers = new List<int>(); // grid-space y of the lines between sections

        static int CategoryIndex(Tile t)
        {
            int i = Array.IndexOf(PanelCategories, AppCategories.Of(t.Target, t.Name));
            return i < 0 ? PanelCategories.Length : i;
        }

        // Rows break at every section: pinned apps, folders, then one section per category.
        int SectionOf(Tile t) { return t.PinRow ? 0 : !Sectioned ? 1 : t.Folder != null ? 1 : 2 + CategoryIndex(t); }

        void ArrangeSections()
        {
            if (!Sectioned) return;
            tiles = tiles.OrderBy(t => SectionOf(t)).ToList(); // stable: the sort order holds inside each section
        }

        void LayoutPanelTiles()
        {
            Rectangle area = ContentArea;
            bool list = ListView;
            int width = list ? PanelRect.Width - Px(28) : Px(856);
            int left = list ? PanelRect.Left + Px(14) : PanelRect.Left + Px(20);
            columns = list ? 1 : 7;
            int cw = width / columns, ch = Px(list ? 46 : 111), icon = Px(list ? 32 : 66), gap = Px(18);
            dividers.Clear();
            pinBand = Rectangle.Empty;
            int y = area.Top, col = 0, section = int.MinValue;
            for (int i = 0; i < tiles.Count; i++)
            {
                Tile t = tiles[i];
                int s = SectionOf(t);
                if (s != section)
                {
                    if (section != int.MinValue)
                    {
                        if (col > 0) y += ch;
                        col = 0;
                        dividers.Add(y + gap / 2);
                        y += gap;
                    }
                    section = s;
                }
                t.Rect = new Rectangle(left + col * cw, y, cw, ch);
                if (list)
                {
                    t.IconRect = new Rectangle(t.Rect.Left + Px(12), t.Rect.Top + (ch - icon) / 2, icon, icon);
                    t.AddRect = new Rectangle(t.Rect.Right - Px(12) - 26, t.Rect.Top + (ch - 26) / 2, 26, 26);
                }
                else
                {
                    t.IconRect = new Rectangle(t.Rect.Left + (cw - icon) / 2, t.Rect.Top + Px(12), icon, icon);
                    t.AddRect = new Rectangle(t.IconRect.Right - 12, t.IconRect.Top - 8, 26, 26);
                }
                if (t.PinRow) pinBand = pinBand.IsEmpty ? t.Rect : Rectangle.Union(pinBand, t.Rect);
                if (++col >= columns) { col = 0; y += ch; }
            }
            if (col > 0) y += ch;
            if (!pinBand.IsEmpty) pinBand = new Rectangle(left, pinBand.Top, width, pinBand.Height);
            maxScroll = Math.Max(0, y - area.Top - area.Height + Px(12));
            scrollGoal = Math.Max(0, Math.Min(maxScroll, scrollGoal));
        }

        // Up / down in the panel: the nearest tile in the next row, since sections leave rows part-filled.
        int Below(int from, int dir)
        {
            Rectangle r = tiles[from].Rect;
            int best = from; long score = long.MaxValue;
            for (int i = 0; i < tiles.Count; i++)
            {
                int dy = (tiles[i].Rect.Top - r.Top) * dir;
                if (dy <= 0) continue;
                long v = dy * 100000L + Math.Abs(tiles[i].Rect.Left - r.Left);
                if (v < score) { score = v; best = i; }
            }
            return best;
        }

        // ---------- drawing ----------

        void PaintPanelTile(Graphics g, Tile t, Rectangle cell, Rectangle icon, StringFormat format, Brush white)
        {
            string shown = Typography.Safe(t.Label);
            if (t.Edit != null) // a field behind the name being typed
                using (var field = Layered.RoundedRect(ListView ? new Rectangle(icon.Right + Px(12), cell.Top + Px(8), Px(300), cell.Height - Px(16)) : new Rectangle(cell.Left + Px(2), icon.Bottom + Px(3), cell.Width - Px(4), Px(24)), Px(6)))
                using (var fill = new SolidBrush(renameAll ? Color.FromArgb(230, 10, 110, 230) : Color.FromArgb(170, 0, 0, 0)))
                    g.FillPath(fill, field);
            Font font = Typography.FontFor(NameFont, shown);
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.EllipsisCharacter;
            if (!ListView)
            {
                format.Alignment = StringAlignment.Center; format.LineAlignment = StringAlignment.Near;
                g.DrawStringAA(shown, font, white, new Rectangle(cell.Left + Px(4), icon.Bottom + Px(6), cell.Width - Px(8), Px(22)), format);
                return;
            }
            format.Alignment = StringAlignment.Near; format.LineAlignment = StringAlignment.Center;
            int x = icon.Right + Px(18), side = Px(230);
            g.DrawStringAA(shown, font, white, new Rectangle(x, cell.Top, cell.Right - x - side, cell.Height), format);
            string kind = t.Folder != null ? "Folder" : t.IsFile ? "File" : AppCategories.Of(t.Target, t.Name);
            using (var dim = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
            {
                format.Alignment = StringAlignment.Far;
                g.DrawStringAA(kind, Typography.FontFor(NameFont, kind), dim, new Rectangle(cell.Right - side, cell.Top, side - Px(48), cell.Height), format);
            }
        }

        void FillPanelGlass(Graphics g, Rectangle pn)
        {
            using (GraphicsPath p = Layered.RoundedRect(pn, PanelRadius))
            {
                if (deskBlur != null) using (var blurred = new TextureBrush(deskBlur, WrapMode.Clamp)) g.FillPath(blurred, p);
                using (var tint = new SolidBrush(deskBlur != null || LiveBlur.On ? PanelTint : Color.FromArgb(240, 30, 28, 34))) g.FillPath(tint, p);
            }
        }

        // A lit edge: bright along the top, fading down the sides, with a faint return at the bottom.
        void DrawRim(Graphics g)
        {
            Rectangle pn = PanelRect;
            if (GlassRim.Around(g, pn, panelStyle ? PanelRadius : 28, 1f, panelStyle ? Px(1000) / 1000f : 1f)) return;
            if (!panelStyle)
            {
                using (GraphicsPath rp = Layered.RoundedRect(pn, 28))
                using (var rim = new Pen(Color.FromArgb(46, 255, 255, 255))) g.DrawPath(rim, rp);
                return;
            }
            var rf = new RectangleF(pn.Left + 0.5f, pn.Top + 0.5f, pn.Width - 1, pn.Height - 1);
            using (GraphicsPath rp = Layered.RoundedRect(rf, PanelRadius))
            using (var light = new LinearGradientBrush(new Rectangle(pn.Left, pn.Top - 1, pn.Width, pn.Height + 2), Color.White, Color.White, LinearGradientMode.Vertical))
            {
                light.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb(135, 255, 255, 255), Color.FromArgb(48, 255, 255, 255), Color.FromArgb(34, 255, 255, 255), Color.FromArgb(80, 255, 255, 255) },
                    Positions = new[] { 0f, 0.18f, 0.82f, 1f }
                };
                using (var pen = new Pen(light, 1.2f)) g.DrawPath(pen, rp);
            }
        }

        // Title row: Applications glyph and name, or the magnifier, the typed text and its completion while searching.
        void DrawPanelHeader(Graphics g)
        {
            Rectangle h = HeaderRect;
            float s = S, cy = h.Top + h.Height / 2f;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool empty = search.Length == 0;
            float gx = h.Left + 35 * s;
            using (var pen = new Pen(Color.FromArgb(185, 255, 255, 255), 2.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (empty)
                {
                    float k = 26f * s / 530f;
                    g.DrawLine(pen, gx - 207 * k, cy + 220 * k, gx + 48 * k, cy - 220 * k);
                    g.DrawLine(pen, gx + 213 * k, cy + 220 * k, gx - 52 * k, cy - 220 * k);
                    g.DrawLine(pen, gx - 262 * k, cy + 105 * k, gx + 263 * k, cy + 105 * k);
                }
                else
                {
                    g.DrawEllipse(pen, gx - 12 * s, cy - 12 * s, 19 * s, 19 * s);
                    g.DrawLine(pen, gx + 4.5f * s, cy + 4.5f * s, gx + 12 * s, cy + 12 * s);
                }
            }
            int tx = h.Left + Px(66), right = h.Right - Px(70);
            string shown = empty ? "Applications" : Typography.Safe(search);
            Font font = Typography.FontFor(HeadFont, shown);
            var line = new RectangleF(tx, h.Top, right - tx, h.Height);
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
            using (var ink = new SolidBrush(empty ? Color.FromArgb(135, 255, 255, 255) : Color.White))
            {
                fmt.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                g.DrawStringAA(shown, font, ink, line, fmt);
                float typed = empty ? 0 : Math.Min(line.Width, g.MeasureString(shown, font, 2000, fmt).Width);
                caretBox = h; caretCx = tx + typed + (empty ? 0 : 1);
                caretRect = Rectangle.Intersect(new Rectangle((int)caretCx - 6, h.Top + Px(14), 12, h.Height - Px(28)), new Rectangle(0, 0, surface.Width, surface.Height));
                Tile top = !empty && tiles.Count > 0 ? tiles[Math.Max(0, Math.Min(tiles.Count - 1, selected))] : null;
                if (top != null)
                {
                    string name = Typography.Safe(top.Shown);
                    bool prefix = name.StartsWith(shown, StringComparison.CurrentCultureIgnoreCase);
                    string rest = (prefix ? name.Substring(shown.Length) : " – " + name) + " — Open";
                    Font rf = Typography.FontFor(HeadFont, rest);
                    float x = tx + typed + 3 * s, w = Math.Min(right - x, g.MeasureString(rest, rf, 2000, fmt).Width);
                    if (w > 30 * s)
                    {
                        using (GraphicsPath p = Layered.RoundedRect(new RectangleF(x, cy - 18 * s, w + 8 * s, 36 * s), 8 * s))
                        using (var plate = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
                            g.FillPath(plate, p);
                        fmt.Trimming = StringTrimming.EllipsisCharacter;
                        using (var dim = new SolidBrush(Color.FromArgb(185, 255, 255, 255)))
                            g.DrawStringAA(rest, rf, dim, new RectangleF(x + 4 * s, h.Top, w + 2, h.Height), fmt);
                    }
                    if (top.Icon == null) CachedIcon(top);
                    if (top.Icon != null) g.DrawImage(IconGlass.Of(top.Icon), h.Right - Px(54), (int)(cy - 16 * s), Px(32), Px(32));
                }
                else
                {
                    Rectangle dots = SortRect;
                    float d = 4.4f * s, mx = dots.Left + dots.Width / 2f, my = dots.Top + dots.Height / 2f;
                    using (var b = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
                        for (int i = -1; i <= 1; i++) g.FillEllipse(b, mx + i * 7.5f * s - d / 2, my - d / 2, d, d);
                }
            }
            try { if (caretPatch != null) caretPatch.Dispose(); caretPatch = caretRect.Width > 0 && caretRect.Height > 0 ? surface.Bitmap.Clone(caretRect, System.Drawing.Imaging.PixelFormat.Format32bppPArgb) : null; } catch { caretPatch = null; }
            DrawCaretMark(g, caretBox, caretCx);
            using (var rule = new Pen(Color.FromArgb(48, 255, 255, 255)))
                g.DrawLine(rule, h.Left + Px(20), h.Bottom, h.Right - Px(20), h.Bottom);
            g.SmoothingMode = old;
        }

        static void CachedIcon(Tile t)
        {
            if (t.Target != null) lock (tileIconCache) tileIconCache.TryGetValue(t.Target, out t.Icon);
        }

        // ---------- the "..." menu ----------

        void ShowViewMenu()
        {
            if (tileMenu != null) tileMenu.Close();
            bool list = ListSetting;
            string mode = LaunchpadOrder.Mode;
            var entries = new List<MenuEntry>
            {
                MenuEntry.Item("View content as", null, null),
                new MenuEntry { Text = "Grid", Action = () => SetView("grid"), Checked = !list },
                new MenuEntry { Text = "List", Action = () => SetView("list"), Checked = list },
                MenuEntry.Sep(),
                MenuEntry.Item("Sort by", null, null),
                new MenuEntry { Text = "Name A–Z", Action = () => SetSort("name-asc"), Checked = mode == "name-asc" },
                new MenuEntry { Text = "Name Z–A", Action = () => SetSort("name-desc"), Checked = mode == "name-desc" },
                new MenuEntry { Text = "Newest first", Action = () => SetSort("date-new"), Checked = mode == "date-new" },
                new MenuEntry { Text = "Oldest first", Action = () => SetSort("date-old"), Checked = mode == "date-old" },
                new MenuEntry { Text = "Custom order", Action = () => SetSort("custom"), Checked = mode == "custom" }
            };
            Rectangle r = SortRect;
            MenuPopup menu = null;
            menu = new MenuPopup(entries, PointToScreen(new Point(r.Right - Px(130), r.Bottom + 4)), 0, () =>
            {
                if (tileMenu == menu) tileMenu = null;
                try { BeginInvoke(new Action(() => { if (!closing && !IsDisposed && tileMenu == null) { WinUtil.Focus(Handle); Activate(); } })); }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
            tileMenu = menu;
            menu.Show();
        }

        void SetView(string view)
        {
            SetCfg.Set("launchpad-view", view, false);
            selected = -1; hover = -1;
            scroll = new Spring(0); scrollGoal = 0;
            LayoutAll();
            lastStaticKey = int.MinValue; dirty = true;
            Kick();
        }

        void SetAppCategory(Tile t, string next)
        {
            AppCategories.Set(t.Target, next);
            selected = -1; hover = -1;
            ApplyFilter(); LayoutAll();
            lastStaticKey = int.MinValue; dirty = true;
            Kick();
        }

        // Open: a short rise on the ease-out curve, no overshoot. Close: drops away a few pixels.
        int SpringRise()
        {
            if (!panelStyle || prog >= 1 || Motion.Reduced) return 0;
            if (closing) return (int)Math.Round((1 - prog) * Px(8));
            double left = (1 - prog) * (1 - prog) * (1 - prog);
            return (int)Math.Round(left * Px(18));
        }
    }

    // Which category each app belongs to: the user's choice (launchpad-categories.txt, next to the exe), otherwise a
    // built-in guess from the app's name.
    static class AppCategories
    {
        static readonly Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> guessed = new Dictionary<string, string>(StringComparer.Ordinal);
        static bool loaded;

        static string FilePath { get { return AppPaths.Setting("launchpad-categories.txt"); } }

        static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!System.IO.File.Exists(FilePath)) return;
                foreach (string line in System.IO.File.ReadAllLines(FilePath))
                {
                    int tab = line.IndexOf('\t');
                    if (tab > 0 && tab < line.Length - 1) map[line.Substring(tab + 1)] = line.Substring(0, tab);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static string Of(string target, string name)
        {
            Load();
            string c;
            if (target != null && map.TryGetValue(target, out c)) return c;
            string key = name ?? "";
            if (!guessed.TryGetValue(key, out c)) guessed[key] = c = MissionControl.Categorize(key);
            return c;
        }

        // null goes back to the built-in guess.
        public static void Set(string target, string category)
        {
            Load();
            if (target == null) return;
            if (category == null) map.Remove(target); else map[target] = category;
            try { SettingsStore.WriteLines(FilePath, map.Select(kv => kv.Value + "\t" + kv.Key).ToArray()); }
            catch (Exception ex) { Program.Log(ex); }
        }
    }
}
