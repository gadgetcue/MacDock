// "Emoji & Symbols": a glass popover with search, category tabs, Favorites, Recent and skin tones, opened by the user's
// shortcut (RegisterHotKey, no keyboard hook). The pick is typed into the window that had the focus (SendInput).
// Setting (dock.txt): hotkey-emoji ("None" = off). Favorites, recents and tones: emoji-recent.txt in the data folder.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    static class EmojiKeys
    {
        public const string Default = "Ctrl+Alt+E", CfgKey = "hotkey-emoji";
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312) { try { EmojiPicker.Toggle(); } catch (Exception e) { Program.Log("Emoji picker: " + e.Message); } return; }
                base.WndProc(ref m);
            }
        }

        static Sink sink;

        // UI thread: at startup and after every change.
        public static void Apply()
        {
            try
            {
                if (sink == null) { sink = new Sink(); sink.CreateHandle(new CreateParams()); }
                else UnregisterHotKey(sink.Handle, 1);
                string text = SetCfg.Get(CfgKey) ?? Default;
                int mods, vk;
                if (!HotkeyHook.TryParse(text, out mods, out vk)) return;
                uint m = 0x4000; // MOD_NOREPEAT
                if ((mods & HotkeyHook.ModWin) != 0) m |= 8;
                if ((mods & HotkeyHook.ModCtrl) != 0) m |= 2;
                if ((mods & HotkeyHook.ModAlt) != 0) m |= 1;
                if ((mods & HotkeyHook.ModShift) != 0) m |= 4;
                if (!RegisterHotKey(sink.Handle, 1, m, (uint)vk)) Program.Log("Emoji shortcut " + text + " is taken by Windows or another app");
            }
            catch (Exception e) { Program.Log("Emoji shortcut: " + e.Message); }
        }
    }

    sealed partial class EmojiPicker : MacPanelBase
    {
        const int W = 400, H = 440, Cols = 9;
        const float Cell = 42, Left0 = 11, GridTop = 54, GridBottom = 392, Head = 28;
        static readonly string[] Titles = { "Favorites", "Recent", "Smileys & People", "Animals & Nature", "Food & Drink", "Activity", "Travel & Places", "Objects", "Symbols", "Flags" };

        // ---------- opening ----------

        static EmojiPicker open;

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct GuiInfo { public int Size, Flags; public IntPtr Active, Focus, Capture, Menu, Move, Caret; public RECT At; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        public static void Toggle()
        {
            if (open != null && !open.IsDisposed) { open.Leave0(false); return; }
            IntPtr target = Win32.GetForegroundWindow();
            // Beside the text caret when the app tells Windows where it is, else beside the pointer.
            Point at = Cursor.Position;
            uint pid;
            var info = new GuiInfo(); info.Size = Marshal.SizeOf(info);
            if (target != IntPtr.Zero && GetGUIThreadInfo(GetWindowThreadProcessId(target, out pid), ref info) && info.Caret != IntPtr.Zero)
            {
                var p = new Point(info.At.L, info.At.B);
                if (ClientToScreen(info.Caret, ref p)) at = p;
            }
            open = new EmojiPicker(target);
            Rectangle area = Screen.FromPoint(at).WorkingArea;
            open.Location = new Point(Math.Max(area.Left, Math.Min(area.Right - open.Width, at.X - open.Width / 2)),
                at.Y + 12 + open.Height <= area.Bottom ? at.Y + 12 : Math.Max(area.Top, at.Y - open.Height - 36));
            open.Show();
        }

        // ---------- recents and tones ----------

        static string Store { get { return AppPaths.Setting("emoji-recent.txt"); } }
        const int RecentMost = Cols * 2;
        readonly List<string> recent = new List<string>(), favorites = new List<string>(); // newest first; in the order added
        readonly Dictionary<string, string> tones = new Dictionary<string, string>(StringComparer.Ordinal); // plain -> chosen variant

        void ReadStore()
        {
            try
            {
                if (!File.Exists(Store)) return;
                var counted = new Dictionary<string, int>(StringComparer.Ordinal); // the first version kept counts
                foreach (string line in File.ReadAllLines(Store))
                {
                    string[] p = line.Split('\t');
                    int n;
                    if (p.Length != 3) continue;
                    if (p[0] == "recent") recent.Add(p[1]);
                    else if (p[0] == "fav") favorites.Add(p[1]);
                    else if (p[0] == "use" && int.TryParse(p[2], out n)) counted[p[1]] = n;
                    else if (p[0] == "tone") tones[p[1]] = p[2];
                }
                if (recent.Count == 0) recent.AddRange(counted.OrderByDescending(u => u.Value).Take(RecentMost).Select(u => u.Key));
            }
            catch (Exception e) { Program.Log("Emoji recents: " + e.Message); }
        }

        void WriteStore()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Store));
                SettingsStore.WriteLines(Store, favorites.Select(f => "fav\t" + f + "\t0").Concat(recent.Select(r => "recent\t" + r + "\t0"))
                    .Concat(tones.Select(t => "tone\t" + t.Key + "\t" + t.Value)).ToArray());
            }
            catch (Exception e) { Program.Log("Emoji recents: " + e.Message); }
        }
        // ---------- content ----------

        struct Slot { public EmojiItem Item; public float X, Y; public bool Exact; } // Exact: shown as saved, whatever the chosen tone

        readonly IntPtr target;
        readonly List<Slot> slots = new List<Slot>();
        readonly List<KeyValuePair<float, string>> heads = new List<KeyValuePair<float, string>>();
        readonly float[] tabTop = new float[11];
        readonly SmoothScroll smooth;
        readonly Timer holdTimer = new Timer { Interval = 400 };
        string query = "", picked;
        float scroll, height;
        int selected, toneOf = -1, toneAt, holding = -1;

        EmojiPicker(IntPtr target) : base(null, W, H, "Emoji & Symbols")
        {
            this.target = target;
            smooth = new SmoothScroll(this, () => scroll, v => scroll = v, () => Max, () => GridBottom - GridTop, Redraw);
            holdTimer.Tick += (o, e) => { holdTimer.Stop(); if (holding >= 0 && Capture) { OpenTones(holding); held = 0; Redraw(); } };
            ReadStore();
            Build();
            caretTimer = new FrameTimer(this);
            caretTimer.Tick += (o, e) => CaretFrame();
            caretTimer.Start();
        }

        // The search caret of MacDock's other fields (SearchCaret), drawn here because this window has no TextBox.
        readonly FrameTimer caretTimer;
        readonly System.Diagnostics.Stopwatch step = System.Diagnostics.Stopwatch.StartNew(), still = System.Diagnostics.Stopwatch.StartNew();
        float caretX = -1, caretTo;
        int caretAlpha = 255;

        void CaretFrame()
        {
            if (Leaving || !Visible) return;
            float x = SearchCaret.Glide(caretX, caretTo, step.Elapsed.TotalSeconds);
            step.Restart();
            int a = (int)(SearchCaret.Fade(still.Elapsed.TotalSeconds) * 15) * 17; // 16 steps: repaint only on a visible change
            if (!GifTick() && x == caretX && a == caretAlpha) return;
            caretX = x; caretAlpha = a;
            Redraw();
        }

        void SearchField(Graphics g)
        {
            var r = new RectangleF(12, 12, W - 24, 32);
            Fill(g, r, 8, Wash(30));
            using (GraphicsPath p = Layered.RoundedRect(r, 8))
            using (var ring = new Pen(Color.FromArgb(170, Blue), 2f)) g.DrawPath(ring, p);
            var inner = new RectangleF(r.X + 9, r.Y, r.Width - 18, r.Height);
            string text = Typography.Safe(query);
            Font f = Typography.FontFor(Typography.Text(9.5f), text);
            float w = 0;
            if (text.Length > 0)
                using (var format = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap })
                    w = g.MeasureString(text, f, PointF.Empty, format).Width;
            if (text.Length == 0) Say(g, "Search", f, Soft, new RectangleF(inner.X + 4, inner.Y, inner.Width - 4, inner.Height), StringAlignment.Near);
            else Say(g, text, f, Ink, new RectangleF(inner.X, inner.Y, inner.Width + 4, inner.Height), StringAlignment.Near);
            float to = inner.X + Math.Min(w, inner.Width) + 1;
            if (to != caretTo) { caretTo = to; still.Restart(); caretAlpha = 255; }
            if (caretX < 0) caretX = to;
            using (var b = new SolidBrush(Color.FromArgb(caretAlpha, Theme.Light ? Ink : Color.White))) g.FillRectangle(b, caretX, r.Y + 7, 2, r.Height - 14);
        }

        float Max { get { return Math.Max(0, (gifMode ? gifHeight : height) - (GridBottom - GridTop)); } }

        EmojiItem Toned(EmojiItem item)
        {
            string chosen;
            return tones.TryGetValue(item.Text, out chosen) ? EmojiFont.Find(chosen) ?? item : item;
        }

        void Build()
        {
            if (gifMode) { GifSearch(); return; }
            slots.Clear(); heads.Clear();
            float y = 0;
            if (query.Length > 0)
            {
                string[] words = query.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var found = EmojiFont.Items.Where(i => words.All(w => i.Name.ToLowerInvariant().Contains(w)))
                    .OrderBy(i => i.Name.StartsWith(words.Length > 0 ? words[0] : "", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
                Add(ref y, found.Count > 0 ? "Search Results" : "No Results", found, false);
            }
            else
            {
                tabTop[0] = 0;
                Add(ref y, Titles[0], Saved(favorites), true);
                if (favorites.Count == 0) y += Head; // room for the hint
                tabTop[1] = y;
                Add(ref y, Titles[1], Saved(recent), true);
                if (recent.Count == 0) y += Head;
                for (int g = 1; g < 9; g++) { tabTop[g + 1] = y; Add(ref y, Titles[g + 1], EmojiFont.Items.Where(i => i.Group == g).ToList(), false); }
            }
            height = y;
            selected = 0; scroll = 0; toneOf = -1;
        }

        static List<EmojiItem> Saved(List<string> texts) { return texts.Select(t => EmojiFont.Find(t)).Where(i => i != null).ToList(); }

        void Add(ref float y, string title, List<EmojiItem> list, bool exact)
        {
            heads.Add(new KeyValuePair<float, string>(y, title));
            y += Head;
            int col = 0;
            foreach (EmojiItem item in list)
            {
                if (!EmojiFont.Has((exact ? item : Toned(item)).Text)) continue;
                slots.Add(new Slot { Item = item, X = Left0 + col * Cell, Y = y, Exact = exact });
                if (++col == Cols) { col = 0; y += Cell; }
            }
            if (col > 0) y += Cell;
        }

        EmojiItem Shown(int i) { return slots[i].Exact ? slots[i].Item : Toned(slots[i].Item); }

        // The tones the popup over a slot offers (none for a favorite or recent, which is one exact emoji).
        List<EmojiItem> TonesOf(int i) { return slots[i].Item.Tones ?? new List<EmojiItem>(); }
        // ---------- drawing ----------

        // The popup: the skin tones, if any, over a row that adds or removes the favorite.
        RectangleF Popup()
        {
            int n = TonesOf(toneOf).Count, cols = Math.Min(n, Cols);
            float w = Math.Max(cols * Cell, 190), h = (n == 0 ? 0 : (n + Cols - 1) / Cols * Cell) + 32;
            float x = Math.Max(Left0, Math.Min(W - Left0 - w, slots[toneOf].X + Cell / 2 - w / 2));
            float cellTop = GridTop + slots[toneOf].Y - scroll, y = cellTop - h - 4;
            if (y < GridTop) y = cellTop + Cell + 4;
            return new RectangleF(x, y, w, h);
        }

        RectangleF ToneRect(int k)
        {
            RectangleF all = Popup();
            float left = all.X + (all.Width - Math.Min(TonesOf(toneOf).Count, Cols) * Cell) / 2;
            return new RectangleF(left + (k % Cols) * Cell, all.Y + (k / Cols) * Cell, Cell, Cell);
        }

        RectangleF FavoriteRow() { RectangleF all = Popup(); return new RectangleF(all.X, all.Bottom - 32, all.Width, 32); }

        void ToggleFavorite(int i)
        {
            if (i < 0 || i >= slots.Count) return;
            string text = Shown(i).Text;
            if (!favorites.Remove(text)) favorites.Add(text);
            WriteStore();
            float keep = scroll;
            Build();
            scroll = Math.Min(Max, keep);
        }
        void Picture(Graphics g, EmojiItem item, RectangleF cell)
        {
            const float side = 30;
            Bitmap b = EmojiFont.Image(item.Text, (int)Math.Round(side * s));
            if (b != null) g.DrawImage(b, new RectangleF(cell.X + (cell.Width - side) / 2, cell.Y + (cell.Height - side) / 2, side, side));
        }

        protected override void PaintContent(Graphics g)
        {
            SearchField(g);
            if (gifMode) { PaintGifs(g); PaintTabs(g); Say(g, gifSelected < gifs.Count ? gifs[gifSelected].Credit + " · Wikimedia Commons" : "Wikimedia Commons", Typography.Text(7.5f), Soft, new RectangleF(12, GridBottom - 12, W - 24, 14), StringAlignment.Far); using (var rule = new Pen(Wash(24))) g.DrawLine(rule, 12, GridBottom + 3, W - 12, GridBottom + 3); return; }
            GraphicsState state = g.Save();
            g.SetClip(new RectangleF(0, GridTop, W, GridBottom - GridTop), CombineMode.Intersect);
            foreach (var head in heads)
            {
                float y = GridTop + head.Key - scroll;
                if (y + Head < GridTop || y > GridBottom) continue;
                Say(g, head.Value, Typography.Text(9f, Weight.Semibold), Soft, new RectangleF(Left0 + 7, y, W - 40, Head), StringAlignment.Near);
            }
            if (query.Length == 0)
                for (int t = 0; t < 2; t++)
                {
                    float y = GridTop + tabTop[t] + Head - scroll;
                    if ((t == 0 ? favorites.Count : recent.Count) == 0 && y + Head > GridTop && y < GridBottom)
                        Say(g, t == 0 ? "Right-click an emoji to add it here" : "Emoji you use appear here", Typography.Text(9f), Soft, new RectangleF(Left0 + 7, y, W - 40, Head), StringAlignment.Near);
                }
            for (int i = 0; i < slots.Count; i++)
            {
                var cell = new RectangleF(slots[i].X, GridTop + slots[i].Y - scroll, Cell, Cell);
                if (cell.Bottom < GridTop || cell.Top > GridBottom) continue;
                if (i == selected || hover == 1000 + i) Fill(g, RectangleF.Inflate(cell, -2, -2), 9, i == selected ? Color.FromArgb(90, Blue) : Wash(22));
                Picture(g, Shown(i), cell);
            }
            g.Restore(state);

            if (query.Length == 0) PaintTabs(g);
            else if (slots.Count > 0) Say(g, Shown(selected).Name, Typography.Text(9.5f), Soft, new RectangleF(16, 398, W - 32, 38));
            using (var line = new Pen(Wash(24))) g.DrawLine(line, 12, GridBottom + 3, W - 12, GridBottom + 3);

            if (toneOf < 0) return;
            var list = TonesOf(toneOf);
            RectangleF all = RectangleF.Inflate(Popup(), 4, 4);
            Fill(g, all, 12, Theme.Light ? Color.FromArgb(252, 252, 253) : Color.FromArgb(62, 63, 70));
            using (GraphicsPath p = Layered.RoundedRect(all, 12))
            using (var edge = new Pen(Wash(40))) g.DrawPath(edge, p);
            for (int k = 0; k < list.Count; k++)
            {
                if (k == toneAt || hover == 200 + k) Fill(g, RectangleF.Inflate(ToneRect(k), -2, -2), 9, Color.FromArgb(k == toneAt ? 90 : 50, Blue));
                Picture(g, list[k], ToneRect(k));
            }
            RectangleF row = FavoriteRow();
            bool lit = toneAt == list.Count || hover == 300;
            if (lit) Fill(g, row, 8, Blue);
            bool saved = favorites.Contains(Shown(toneOf).Text);
            Color ink = lit ? Color.White : Ink;
            Star(g, row.X + 18, row.Y + row.Height / 2, ink, saved);
            Say(g, saved ? "Remove from Favorites" : "Add to Favorites", Typography.Text(9.5f), ink, new RectangleF(row.X + 34, row.Y, row.Width - 38, row.Height), StringAlignment.Near);
        }

        static void Star(Graphics g, float x, float y, Color c, bool filled)
        {
            var points = new PointF[10];
            for (int i = 0; i < 10; i++)
            {
                double a = -Math.PI / 2 + i * Math.PI / 5, r = i % 2 == 0 ? 8.5 : 3.9;
                points[i] = new PointF(x + (float)(r * Math.Cos(a)), y + (float)(r * Math.Sin(a)));
            }
            using (var p = new Pen(c, 1.4f) { LineJoin = LineJoin.Round }) g.DrawPolygon(p, points);
            if (filled) using (var b = new SolidBrush(c)) g.FillPolygon(b, points);
        }
        static RectangleF Tab(int t) { return new RectangleF(11 + t * 34.36f, 398, 34.36f, 38); }

        void PaintTabs(Graphics g)
        {
            int at = gifMode ? 10 : Current();
            for (int t = 0; t < 11; t++)
            {
                var r = Tab(t);
                if (t == at || hover == 100 + t) Fill(g, new RectangleF(r.X + 3, r.Y + 5, r.Width - 6, r.Height - 10), 8, Wash(t == at ? 36 : 18));
                if (t == 10) Say(g, "GIF", Typography.Text(8.5f, Weight.Semibold), t == at ? Blue : Soft, r);
                else TabIcon(g, t, r.X + r.Width / 2, r.Y + r.Height / 2, t == at ? Blue : Soft);
            }
        }

        // The category the top of the grid is in.
        int Current()
        {
            int at = 0;
            for (int t = 0; t < 10; t++) if (tabTop[t] <= scroll + 8) at = t;
            return at;
        }

        // Thin line icons after SF Symbols: star, clock, face, leaf, cup, ball, car, bulb, heart, flag.
        static void TabIcon(Graphics g, int t, float x, float y, Color c)
        {
            using (var p = new Pen(c, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var b = new SolidBrush(c))
                switch (t - 1)
                {
                    case -1: Star(g, x, y, c, false); break;
                    case 0: g.DrawEllipse(p, x - 8, y - 8, 16, 16); g.DrawLines(p, new[] { new PointF(x, y - 4), new PointF(x, y), new PointF(x + 3.5f, y + 1.5f) }); break;
                    case 1: g.DrawEllipse(p, x - 8, y - 8, 16, 16); g.FillEllipse(b, x - 4, y - 3.5f, 2.2f, 2.8f); g.FillEllipse(b, x + 1.8f, y - 3.5f, 2.2f, 2.8f); g.DrawArc(p, x - 4.5f, y - 4, 9, 8.5f, 30, 120); break;
                    case 2: g.DrawBezier(p, x - 6, y + 6, x - 9, y - 6, x + 1, y - 7, x + 8, y - 8); g.DrawBezier(p, x + 8, y - 8, x + 8, y + 4, x, y + 9, x - 6, y + 6); g.DrawLine(p, x - 8, y + 8, x + 1, y - 1); break;
                    case 3: g.DrawLines(p, new[] { new PointF(x - 7, y - 4), new PointF(x - 5, y + 7), new PointF(x + 3, y + 7), new PointF(x + 5, y - 4) }); g.DrawLine(p, x - 8, y - 4, x + 6, y - 4); g.DrawArc(p, x + 2, y - 2, 6, 6, -80, 170); g.DrawLine(p, x - 1, y - 8, x - 1, y - 6.5f); break;
                    case 4: g.DrawEllipse(p, x - 8, y - 8, 16, 16); g.DrawArc(p, x - 15, y - 7, 14, 14, -55, 110); g.DrawArc(p, x + 1, y - 7, 14, 14, 125, 110); break;
                    case 5: g.DrawLines(p, new[] { new PointF(x - 8, y + 4), new PointF(x - 8, y), new PointF(x - 5, y - 6), new PointF(x + 5, y - 6), new PointF(x + 8, y), new PointF(x + 8, y + 4), new PointF(x - 8, y + 4) }); g.DrawLine(p, x - 7, y, x + 7, y); g.DrawLine(p, x - 5.5f, y + 5, x - 5.5f, y + 7); g.DrawLine(p, x + 5.5f, y + 5, x + 5.5f, y + 7); break;
                    case 6: g.DrawArc(p, x - 6, y - 9, 12, 12, 125, 290); g.DrawLine(p, x - 3.4f, y + 2, x - 3, y + 5); g.DrawLine(p, x + 3.4f, y + 2, x + 3, y + 5); g.DrawLine(p, x - 3, y + 5, x + 3, y + 5); g.DrawLine(p, x - 2, y + 8, x + 2, y + 8); break;
                    case 7: g.DrawBezier(p, x, y + 7, x - 13, y - 2, x - 5, y - 12, x, y - 4); g.DrawBezier(p, x, y - 4, x + 5, y - 12, x + 13, y - 2, x, y + 7); break;
                    default: g.DrawLine(p, x - 6, y - 8, x - 6, y + 8); g.DrawBezier(p, x - 6, y - 7, x, y - 11, x + 1, y - 2, x + 7, y - 6); g.DrawLine(p, x + 7, y - 6, x + 7, y + 2); g.DrawBezier(p, x + 7, y + 2, x + 1, y + 6, x, y - 3, x - 6, y + 1); break;
                }
        }

        // ---------- mouse and keys ----------

        protected override int At(PointF p)
        {
            if (toneOf >= 0)
                for (int k = 0; k < TonesOf(toneOf).Count; k++) if (ToneRect(k).Contains(p)) return 200 + k;
            if (toneOf >= 0 && FavoriteRow().Contains(p)) return 300;
            if (toneOf >= 0 && Popup().Contains(p)) return 0;
            if (query.Length == 0 || gifMode) for (int t = 0; t < 11; t++) if (Tab(t).Contains(p)) return 100 + t;
            if (gifMode) return GifAt(p);
            if (p.Y >= GridTop && p.Y < GridBottom)
                for (int i = 0; i < slots.Count; i++)
                    if (new RectangleF(slots[i].X, GridTop + slots[i].Y - scroll, Cell, Cell).Contains(p)) return 1000 + i;
            return 0;
        }

        protected override void Pressed(int id, PointF p, MouseEventArgs e)
        {
            if (toneOf >= 0 && id < 200) toneOf = -1;
            else if (toneOf >= 0 && id >= 1000) toneOf = -1;
            holding = id >= 1000 && id < 2000 ? id - 1000 : -1;
            holdTimer.Stop();
            if (holding < 0) return;
            if (e.Button == MouseButtons.Right) { OpenTones(holding); held = 0; holding = -1; }
            else holdTimer.Start();
        }

        protected override void Clicked(int id)
        {
            holdTimer.Stop();
            if (id >= 2000) GifPick(id - 2000);
            else if (id >= 1000) Pick(Shown(id - 1000));
            else if (id == 300) ToggleFavorite(toneOf);
            else if (id >= 200) PickTone(id - 200);
            else if (id >= 100) Jump(id - 100);
        }

        void Jump(int tab)
        {
            if (tab == 10) { gifMode = true; query = ""; Build(); Redraw(); return; }
            if (gifMode) { gifMode = false; GifDrop(); query = ""; Build(); }
            GridJump(tab);
        }

        void GridJump(int tab) { scroll = Math.Min(Max, tabTop[tab]); selected = Math.Max(0, slots.FindIndex(x => x.Y >= tabTop[tab])); toneOf = -1; Redraw(); }

        void OpenTones(int i)
        {
            selected = i; toneOf = i;
            toneAt = Math.Max(0, TonesOf(i).IndexOf(Shown(i)));
        }

        void PickTone(int k)
        {
            EmojiItem plain = slots[toneOf].Item, chosen = TonesOf(toneOf)[k];
            tones[plain.Text] = chosen.Text;
            Pick(chosen);
        }

        void Pick(EmojiItem item)
        {
            recent.Remove(item.Text);
            recent.Insert(0, item.Text);
            if (recent.Count > RecentMost) recent.RemoveRange(RecentMost, recent.Count - RecentMost);
            picked = item.Text;
            WriteStore();
            Leave0(true);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            toneOf = -1; holdTimer.Stop();
            smooth.Wheel(e.Delta, 1f);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (Leaving) return true;
            Keys key = keyData & Keys.KeyCode;
            bool shift = (keyData & Keys.Shift) != 0;
            if (gifMode)
            {
                if (key == Keys.Enter) GifPick(gifSelected);
                else if (key == Keys.Left || key == Keys.Right) GifMove(key == Keys.Left ? -1 : 1);
                else if (key == Keys.Up || key == Keys.Down) GifMove(key == Keys.Up ? -2 : 2);
                else if (key == Keys.Tab) Jump(shift ? 9 : 0);
                else if (key == Keys.Escape && query.Length == 0) Leave0(false);
                else if (key == Keys.Escape || key == Keys.Back) { if (query.Length > 0) { query = key == Keys.Escape || (keyData & Keys.Control) != 0 ? "" : query.Substring(0, query.Length - 1); Build(); Redraw(); } }
                else return base.ProcessCmdKey(ref msg, keyData);
                return true;
            }
            if (key == Keys.Escape) { if (toneOf >= 0) toneOf = -1; else if (query.Length > 0) { query = ""; Build(); } else Leave0(false); Redraw(); return true; }
            if (toneOf >= 0)
            {
                int n = TonesOf(toneOf).Count + 1; // the tones, then the favorite row
                if (key == Keys.Left || key == Keys.Right) toneAt = (toneAt + (key == Keys.Left ? n - 1 : 1)) % n;
                else if (key == Keys.Up || key == Keys.Down) toneAt = Math.Max(0, Math.Min(n - 1, toneAt + (key == Keys.Up ? -Cols : Cols)));
                else if (key == Keys.Enter) { if (toneAt == n - 1) { ToggleFavorite(toneOf); Redraw(); } else PickTone(toneAt); return true; }
                else return base.ProcessCmdKey(ref msg, keyData);
                Redraw(); return true;
            }
            if (key == Keys.Enter && slots.Count > 0) { if (shift) OpenTones(selected); else Pick(Shown(selected)); Redraw(); return true; }
            if (keyData == (Keys.Alt | Keys.Down) && slots.Count > 0) { OpenTones(selected); Redraw(); return true; }
            if (key == Keys.Tab && query.Length == 0) { Jump((Current() + (shift ? 10 : 1)) % 11); return true; }
            if (keyData == (Keys.Control | Keys.D) && slots.Count > 0) { ToggleFavorite(selected); Redraw(); return true; }
            if (key == Keys.Left || key == Keys.Right) { Move1(selected + (key == Keys.Left ? -1 : 1)); return true; }
            if ((key == Keys.Up || key == Keys.Down) && slots.Count > 0)
            {
                // The nearest column of the next row, across section headings.
                Slot from = slots[selected];
                var rows = slots.Select((x, i) => new { x, i }).Where(o => key == Keys.Up ? o.x.Y < from.Y : o.x.Y > from.Y);
                var next = rows.OrderBy(o => Math.Abs(o.x.Y - from.Y)).ThenBy(o => Math.Abs(o.x.X - from.X)).FirstOrDefault();
                if (next != null) Move1(next.i);
                return true;
            }
            if (key == Keys.Back) { if (query.Length > 0) { query = (keyData & Keys.Control) != 0 ? "" : query.Substring(0, query.Length - 1); Build(); Redraw(); } return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void Move1(int to)
        {
            if (slots.Count == 0) return;
            selected = Math.Max(0, Math.Min(slots.Count - 1, to));
            float top = slots[selected].Y;
            if (top - Head < scroll) scroll = Math.Max(0, top - Head);
            else if (top + Cell > scroll + GridBottom - GridTop) scroll = Math.Min(Max, top + Cell - (GridBottom - GridTop));
            Redraw();
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            e.Handled = true;
            if (Leaving || char.IsControl(e.KeyChar) || query.Length > 40) return;
            query += e.KeyChar;
            Build(); Redraw();
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!Leaving) Leave0(false); }

        // ---------- typing the pick ----------

        [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public KeyInput Key; public long Pad; } // padded to the mouse member's size
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, Input[] inputs, int size);

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            holdTimer.Dispose();
            caretTimer.Dispose();
            if (gifWait != null) gifWait.Dispose();
            string link = gifPicked != null && DialogResult == DialogResult.OK ? gifPicked.Credit + " " + gifPicked.Link : null;
            byte[] data = gifBytes;
            gifMode = false;
            GifDrop();
            if (open == this) open = null;
            string text = picked;
            IntPtr to = target;
            if ((text == null && link == null) || to == IntPtr.Zero) return;
            SetForegroundWindow(to);
            var wait = new Timer { Interval = 60 };
            wait.Tick += (o, a) => { wait.Dispose(); if (text != null) Type(text, to); else PasteGif(link, data, to); };
            wait.Start();
        }

        static void Type(string text, IntPtr to)
        {
            var list = new List<Input>();
            foreach (char c in text)
                for (int up = 0; up < 2; up++)
                    list.Add(new Input { Type = 1, Key = new KeyInput { Scan = c, Flags = (uint)(4 | (up == 1 ? 2 : 0)) } }); // KEYEVENTF_UNICODE, KEYUP
            bool sent = Win32.GetForegroundWindow() == to && SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(Input))) == list.Count;
            if (sent) return;
            // An elevated window, or the focus could not go back: leave it on the clipboard.
            Program.Log("Emoji could not be typed; copied instead");
            try { Clipboard.SetText(text); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }
}
