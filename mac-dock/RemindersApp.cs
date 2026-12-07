// The Reminders app, laid out like macOS Reminders, over the Island's and the widgets' own reminders (IslandNotes,
// reminders.json). Due alerts are the Island's existing ones. Times are read by the same parser ("tomorrow 5pm").

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed class RemindersApp : MacWindow
    {
        public const string Target = ShellIcons.AppsFolderPrefix + "macdock:reminders";
        public static bool Enabled { get { return SetCfg.GetBool("reminders-app", true); } }

        static RemindersApp inst;
        public static void OpenWindow()
        {
            if (!Enabled) return;
            if (inst == null || inst.IsDisposed) inst = new RemindersApp();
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
                using (GraphicsPath p = Layered.RoundedRect(new RectangleF(m, m, w, w), w * 0.23f)) g.FillPath(Brushes.White, p);
                Color[] dots = { Color.FromArgb(0, 122, 255), Color.FromArgb(255, 59, 48), Color.FromArgb(255, 149, 0) };
                using (var line = new Pen(Color.FromArgb(205, 205, 210), size * 0.028f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    for (int i = 0; i < 3; i++)
                    {
                        float y = m + w * (0.27f + i * 0.23f);
                        using (var dot = new SolidBrush(dots[i])) g.FillEllipse(dot, m + w * 0.15f, y - w * 0.07f, w * 0.14f, w * 0.14f);
                        g.DrawLine(line, m + w * 0.41f, y, m + w * 0.84f, y);
                    }
            }
            return b;
        }

        // ---------- state ----------
        sealed class Hot { public Rectangle R; public string Id; public Action Click, Double, Menu; }
        static readonly string[] smart = { "Today", "Scheduled", "All", "Flagged", "Completed" };
        static readonly Color[] smartColors = { Color.FromArgb(0, 122, 255), Color.FromArgb(255, 59, 48), Color.FromArgb(91, 98, 106), Color.FromArgb(255, 149, 0), Color.FromArgb(142, 142, 147) };
        const string Home = "Reminders";
        string view = "All", hover = "", seen = "";
        int scroll, sideScroll, content;
        bool showCompleted;
        OverlayScrollbar bar;
        Rectangle ListArea { get { return new Rectangle(Side + 1, P(64), Math.Max(0, ClientSize.Width - Side - 1), Math.Max(0, ClientSize.Height - P(118))); } }
        static readonly string[] repeats = { "Never", "Every Day", "Every Week", "Every Month", "Every Year" };
        static readonly string[] priorities = { "None", "Low", "Medium", "High" };
        readonly List<Hot> hots = new List<Hot>();
        Rubber rubber;
        SmoothScroll smooth, sideSmooth;
        readonly TextBox entry = new TextBox { BorderStyle = BorderStyle.None };
        readonly TextBox search = new TextBox { BorderStyle = BorderStyle.None };
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 300 };

        int Side { get { return P(250); } }
        static string ListsFile { get { return Path.Combine(AppPaths.DataDir, "reminder-lists.txt"); } }

        List<string> Lists()
        {
            var l = new List<string> { Home };
            try { if (File.Exists(ListsFile)) l.AddRange(File.ReadAllLines(ListsFile)); } catch (Exception ex) { Program.Log(ex); }
            l.AddRange(IslandNotes.All.Select(n => n.List));
            return l.Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
        }

        static void SaveLists(IEnumerable<string> lists)
        {
            try { Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteLines(ListsFile, lists.Where(x => x != Home).ToArray()); }
            catch (Exception ex) { Program.Log(ex); }
        }

        static string ListOf(IslandNote n) { return string.IsNullOrEmpty(n.List) ? Home : n.List; }

        RemindersApp() : base(Target)
        {
            Text = "Reminders";
            AutoScaleMode = AutoScaleMode.None;
            MinimumSize = new Size(P(680), P(440));
            Size = new Size(P(840), P(600));
            foreach (TextBox t in new[] { entry, search }) { t.Font = Typography.Secondary(); Controls.Add(t); }
            SearchCaret.Attach(search); SearchCaret.Attach(entry);
            search.TextChanged += (s, e) => { scroll = 0; Invalidate(); };
            bar = Scroller(() => content, () => ListArea.Height, () => scroll, v => scroll = v);
            Reskin(); Arrange();
            tick.Tick += (s, e) => { string now = Signature(); if (now != seen) { seen = now; Invalidate(); } };
            tick.Start();
        }

        static string Signature() { return string.Join("|", IslandNotes.All.Select(n => n.Text + n.Due.Ticks + n.Completed.Ticks + n.Flagged + n.List + n.Notes + n.Priority + n.Repeat + n.Lingering).ToArray()); }

        protected override void Reskin()
        {
            search.BackColor = Theme.Light ? Color.FromArgb(232, 232, 236) : Color.FromArgb(56, 56, 60);
            entry.BackColor = Theme.Light ? Color.FromArgb(236, 236, 240) : Color.FromArgb(48, 48, 52);
            search.ForeColor = entry.ForeColor = Ink;
        }

        protected override void Arrange()
        {
            Place(bar, ListArea);
            search.SetBounds(P(40), P(12) + (P(28) - search.Height) / 2, Side - P(56), search.Height);
            entry.SetBounds(Side + P(52), ClientSize.Height - P(46) + (P(32) - entry.Height) / 2, Math.Max(20, ClientSize.Width - Side - P(76)), entry.Height);
        }

        // ---------- changes (the Island and the widgets redraw too) ----------
        void Changed()
        {
            IslandNotes.Save();
            IslandForm.DeskRemindersChanged();
            seen = Signature();
            Invalidate();
        }

        List<IslandNote> In(string v)
        {
            IEnumerable<IslandNote> all = IslandNotes.All;
            if (v == "Completed") return all.Where(n => n.Done).OrderByDescending(n => n.Completed).ToList();
            all = all.Where(n => !n.Done || n.Lingering || showCompleted && !smart.Contains(v));
            if (v == "Today") all = all.Where(n => n.Due != DateTime.MinValue && n.Due.Date <= DateTime.Today);
            else if (v == "Scheduled") all = all.Where(n => n.Due != DateTime.MinValue);
            else if (v == "Flagged") all = all.Where(n => n.Flagged);
            else if (v != "All" && !v.StartsWith("#")) all = all.Where(n => ListOf(n) == v);
            if (v.StartsWith("#")) all = IslandNotes.All.Where(n => !n.Done && (n.Text + " " + n.Notes).IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!smart.Contains(v) && !v.StartsWith("#")) return all.Reverse().ToList(); // a list keeps its own order (oldest first), so subtasks stay under their parent
            return all.OrderBy(n => n.Due == DateTime.MinValue ? DateTime.MaxValue : n.Due).ToList();
        }

        void Add()
        {
            Cross();
            IslandNote n = IslandNotes.Parse(entry.Text, DateTime.Now);
            if (n == null) return;
            if (view == "Today" && n.Due == DateTime.MinValue) n.Due = DateTime.Now.Hour < 18 ? DateTime.Today.AddHours(18) : DateTime.Today.AddHours(23);
            if (view == "Scheduled" && n.Due == DateTime.MinValue) n.Due = DateTime.Today.AddDays(1).AddHours(9);
            n.Flagged = view == "Flagged";
            if (view.StartsWith("#")) { n.Text += " " + view; n.List = ""; }
            else n.List = smart.Contains(view) || view == Home ? "" : view;
            if (view == "Completed") view = "All";
            IslandNotes.Add(n);
            entry.Text = "";
            Changed();
        }

        void SetDue(IslandNote n, DateTime due) { n.Due = due; n.Alerted = false; Changed(); }

        void PickDue(IslandNote n)
        {
            DateTime from = n.Due != DateTime.MinValue ? n.Due : DateTime.Today.AddDays(1).AddHours(9);
            MacDatePicker.Show(this, Cursor.Position, from, true, d => SetDue(n, d));
        }

        void Rename(IslandNote n)
        {
            string t = MacSheet.Show(this, "Edit Reminder", "", "Save", n.Text);
            if (t == null || t.Trim().Length == 0) return;
            n.Text = t.Trim(); Changed();
        }

        void NoteMenu(IslandNote n)
        {
            var move = Lists().Select(l => Row(l, ListOf(n) == l ? (Action)null : () => { n.List = l == Home ? "" : l; Changed(); })).ToList();
            ShowMenu(new List<MenuEntry>
            {
                Row("Edit…", () => Rename(n)),
                Row(n.Sub ? "Outdent" : "Indent", () => { n.Sub = !n.Sub; Changed(); }),
                Row(n.Flagged ? "Remove Flag" : "Flag", () => { n.Flagged = !n.Flagged; Changed(); }),
                MenuEntry.Sep(),
                Row("Due Today", () => SetDue(n, DateTime.Now.Hour < 18 ? DateTime.Today.AddHours(18) : DateTime.Today.AddHours(23))),
                Row("Due Tomorrow", () => SetDue(n, DateTime.Today.AddDays(1).AddHours(9))),
                Row("Due This Weekend", () => SetDue(n, DateTime.Today.AddDays(((int)DayOfWeek.Saturday - (int)DateTime.Today.DayOfWeek + 7) % 7).AddHours(10))),
                Row("Date and Time…", () => PickDue(n)),
                Row("Remove Due Date", n.Due == DateTime.MinValue ? (Action)null : () => SetDue(n, DateTime.MinValue)),
                MenuEntry.Menu("Repeat", null, repeats.Select((r, i) => Row(r, n.Repeat == i || n.Due == DateTime.MinValue ? (Action)null : () => { n.Repeat = i; Changed(); })).ToList()),
                MenuEntry.Menu("Priority", null, priorities.Select((r, i) => Row(r, n.Priority == i ? (Action)null : () => { n.Priority = i; Changed(); })).ToList()),
                Row("Notes…", () => { string t = MacSheet.Show(this, "Notes", "", "Save", n.Notes); if (t != null) { n.Notes = t.Trim(); Changed(); } }),
                MenuEntry.Sep(),
                MenuEntry.Menu("Move To", null, move),
                Row("Delete", () => { IslandNotes.Remove(n); Changed(); })
            }, Cursor.Position);
        }

        void NewList()
        {
            string name = MacSheet.Show(this, "New List", "", "Create", "New List");
            if (name == null || (name = name.Trim()).Length == 0 || smart.Contains(name)) return;
            List<string> l = Lists();
            if (!l.Contains(name)) { l.Add(name); SaveLists(l); }
            view = name; scroll = 0; Invalidate();
        }

        void DeleteList(string name)
        {
            if (MacSheet.Show(this, "Delete “" + name + "”?", "Its reminders move to Reminders.", "Delete", null, true) == null) return;
            Cross();
            List<string> l = Lists(); l.Remove(name); SaveLists(l);
            foreach (IslandNote n in IslandNotes.All) if (n.List == name) n.List = "";
            view = "All"; Changed();
        }

        // ---------- input ----------
        Hot At(Point p) { return hots.LastOrDefault(h => h.R.Contains(p)); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Hot h = At(e.Location);
            ActiveControl = null;
            if (h == null) return;
            if (e.Button == MouseButtons.Right) { if (h.Menu != null) h.Menu(); }
            else if (e.Clicks > 1 && h.Double != null) h.Double();
            else if (h.Click != null) Arm(h.R, h.Click);
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Hot h = At(e.Location); string id = h == null ? "" : h.Id; if (id != hover) { hover = id; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != "") { hover = ""; Invalidate(); } }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            // the sidebar has no known end, as before: it only stops at the top
            if (e.X < Side) (sideSmooth ?? (sideSmooth = new SmoothScroll(this, () => sideScroll, v => sideScroll = (int)Math.Round(v), () => 100000, () => ClientSize.Height, Invalidate))).Wheel(e.Delta, S * 0.5f);
            else (smooth ?? (smooth = new SmoothScroll(this, () => scroll, v => scroll = (int)Math.Round(v), () => content - (ClientSize.Height - P(120)), () => ClientSize.Height - P(120),
                () => { bar.Poke(); Invalidate(); }))).Wheel(e.Delta, S * 0.6f);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (keys == Keys.Enter && entry.Focused) { Add(); return true; }
            if (keys == Keys.Escape && (entry.Focused || search.Focused)) { entry.Text = search.Text = ""; ActiveControl = null; return true; }
            if (keys == (Keys.Control | Keys.N)) { entry.Focus(); return true; }
            if (keys == (Keys.Control | Keys.F)) { search.Focus(); return true; }
            if (keys == (Keys.Control | Keys.W)) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keys);
        }

        // ---------- painting ----------
        static Color Wash(int light, int dark) { return Theme.Light ? Color.FromArgb(light, 0, 0, 0) : Color.FromArgb(dark, 255, 255, 255); }
        void Pill(Graphics g, Rectangle r, Color c, float radius) { using (GraphicsPath p = Round(r, radius)) using (var b = new SolidBrush(c)) g.FillPath(b, p); }
        void Hit(string id, Rectangle r, Action click, Action menu = null, Action twice = null) { hots.Add(new Hot { Id = id, R = r, Click = click, Menu = menu, Double = twice }); }

        void Flag(Graphics g, float x, float y, Color c, bool solid)
        {
            var cloth = new[] { new PointF(x, y), new PointF(x + 10 * S, y), new PointF(x + 7 * S, y + 4 * S), new PointF(x + 10 * S, y + 8 * S), new PointF(x, y + 8 * S) };
            using (var pen = new Pen(c, 1.4f * S) { LineJoin = LineJoin.Round }) { g.DrawLine(pen, x, y, x, y + 13 * S); g.DrawPolygon(pen, cloth); }
            if (solid) using (var b = new SolidBrush(c)) g.FillPolygon(b, cloth);
        }

        // the white glyph inside a smart list's or a list's coloured disc
        void Disc(Graphics g, int kind, Rectangle r, Color c)
        {
            using (var b = new SolidBrush(c)) g.FillEllipse(b, r);
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, u = r.Width / 26f;
            using (var pen = new Pen(Color.White, 1.8f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (kind == 0 || kind == 1) // a calendar page
                {
                    g.DrawRectangle(pen, cx - 6 * u, cy - 5 * u, 12 * u, 11 * u);
                    g.DrawLine(pen, cx - 6 * u, cy - 1.5f * u, cx + 6 * u, cy - 1.5f * u);
                    if (kind == 0) g.DrawLine(pen, cx - 1 * u, cy + 2.5f * u, cx + 1 * u, cy + 2.5f * u);
                }
                else if (kind == 2) { g.DrawLine(pen, cx - 6 * u, cy - 1 * u, cx - 6 * u, cy + 5 * u); g.DrawLines(pen, new[] { new PointF(cx - 6 * u, cy + 5 * u), new PointF(cx + 6 * u, cy + 5 * u), new PointF(cx + 6 * u, cy - 1 * u) }); g.DrawLine(pen, cx - 6 * u, cy - 5 * u, cx + 6 * u, cy - 5 * u); }
                else if (kind == 3) { g.DrawLine(pen, cx - 4 * u, cy - 7 * u, cx - 4 * u, cy + 7 * u); g.DrawPolygon(pen, new[] { new PointF(cx - 4 * u, cy - 6 * u), new PointF(cx + 6 * u, cy - 6 * u), new PointF(cx + 3 * u, cy - 2.5f * u), new PointF(cx + 6 * u, cy + 1 * u), new PointF(cx - 4 * u, cy + 1 * u) }); }
                else if (kind == 4) g.DrawLines(pen, new[] { new PointF(cx - 6 * u, cy), new PointF(cx - 2 * u, cy + 4 * u), new PointF(cx + 6 * u, cy - 4 * u) });
                else for (int i = -1; i <= 1; i++) g.DrawLine(pen, cx - 5 * u, cy + i * 4.5f * u, cx + 5 * u, cy + i * 4.5f * u);
            }
        }

        static Color ListColor(int i)
        {
            Color[] c = { Color.FromArgb(0, 122, 255), Color.FromArgb(52, 199, 89), Color.FromArgb(255, 149, 0), Color.FromArgb(175, 82, 222), Color.FromArgb(255, 59, 48), Color.FromArgb(255, 204, 0), Color.FromArgb(162, 132, 94) };
            return c[i % c.Length];
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Back);
            hots.Clear();
            int w = ClientSize.Width, h = ClientSize.Height;
            Color soft = Theme.Light ? Color.FromArgb(120, 120, 126) : Color.FromArgb(150, 150, 156);
            using (var pen = new Pen(Wash(24, 28))) g.DrawLine(pen, Side, 0, Side, h);

            // sidebar: search, smart list tiles, My Lists
            Pill(g, new Rectangle(P(10), P(12), Side - P(20), P(28)), search.BackColor, P(8));
            using (var pen = new Pen(soft, 1.5f * S)) { g.DrawEllipse(pen, P(18), P(20), P(9), P(9)); g.DrawLine(pen, P(26), P(28), P(30), P(32)); }
            g.SetClip(new Rectangle(0, P(48), Side, h - P(96)));
            int tw = (Side - P(28)) / 2, y = P(50) - sideScroll;
            for (int i = 0; i < smart.Length; i++)
            {
                string name = smart[i];
                var r = i == 4 ? new Rectangle(P(10), y + P(132), Side - P(20), P(58)) : new Rectangle(P(10) + (i % 2) * (tw + P(8)), y + (i / 2) * P(66), tw, P(58));
                bool on = view == name;
                Pill(g, r, on ? smartColors[i] : Wash(16, 26), P(12));
                Disc(g, i, new Rectangle(r.X + P(8), r.Y + P(7), P(24), P(24)), on ? Color.FromArgb(70, 255, 255, 255) : smartColors[i]);
                if (name != "Completed") Say(g, In(name).Count(n => !n.Done).ToString(), Typography.Heading(), on ? Color.White : Ink, new Rectangle(r.X + P(34), r.Y + P(7), r.Width - P(44), P(24)), TextFormatFlags.Right);
                Say(g, name, Typography.Secondary(), on ? Color.White : soft, new Rectangle(r.X + P(8), r.Y + P(33), r.Width - P(16), P(20)));
                Hit(name, r, () => { view = name; scroll = 0; Invalidate(); });
            }
            y += P(200);
            Say(g, "My Lists", Typography.Label(), soft, new Rectangle(P(16), y, Side - P(32), P(22)));
            y += P(26);
            List<string> lists = Lists();
            for (int i = 0; i < lists.Count; i++, y += P(36))
            {
                string name = lists[i];
                var r = new Rectangle(P(10), y, Side - P(20), P(34));
                if (view == name) Pill(g, r, Wash(30, 40), P(8));
                Disc(g, 5, new Rectangle(r.X + P(6), r.Y + P(5), P(24), P(24)), ListColor(i));
                Say(g, name, Typography.Body(), Ink, new Rectangle(r.X + P(38), r.Y, r.Width - P(76), r.Height));
                Say(g, In(name).Count(n => !n.Done).ToString(), Typography.Secondary(), soft, new Rectangle(r.Right - P(38), r.Y, P(30), r.Height), TextFormatFlags.Right);
                Hit("l" + name, r, () => { view = name; scroll = 0; Invalidate(); }, name == Home ? (Action)null : () => ShowMenu(new List<MenuEntry> { Row("Delete List", () => DeleteList(name)) }, Cursor.Position));
            }
            var tags = IslandNotes.All.Where(n => !n.Done).SelectMany(n => System.Text.RegularExpressions.Regex.Matches(n.Text + " " + n.Notes, @"(?<![\w#])#[\p{L}\p{Nd}_-]+").Cast<System.Text.RegularExpressions.Match>().Select(t => t.Value.ToLowerInvariant())).Distinct().OrderBy(t => t).ToList();
            if (tags.Count > 0)
            {
                Say(g, "Tags", Typography.Label(), soft, new Rectangle(P(16), y + P(4), Side - P(32), P(22)));
                y += P(30);
                int tx = P(12);
                foreach (string name in tags)
                {
                    string tag = name;
                    int wide = Math.Min(Side - P(24), TextRenderer.MeasureText(tag, Typography.Secondary()).Width + P(16));
                    if (tx + wide > Side - P(8)) { tx = P(12); y += P(32); }
                    var r = new Rectangle(tx, y, wide, P(28));
                    Pill(g, r, view == tag ? Accent : Wash(16, 26), P(14));
                    Say(g, tag, Typography.Secondary(), view == tag ? Color.White : Ink, r, TextFormatFlags.HorizontalCenter);
                    Hit("g" + tag, r, () => { view = tag; scroll = 0; Invalidate(); });
                    tx += wide + P(6);
                }
            }
            g.ResetClip();
            var add = new Rectangle(P(10), h - P(42), Side - P(20), P(32));
            // plus.circle drawn, not typed: the "⊕" character comes from a fallback font and looks jagged and off-centre.
            int d = P(15), gx = add.X + P(8), gy = add.Y + (add.Height - d) / 2;
            float mx = gx + d / 2f, my = gy + d / 2f, arm = d * 0.26f;
            using (var pen = new Pen(soft, 1.3f * S) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
            {
                var was = g.PixelOffsetMode;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawEllipse(pen, gx, gy, d, d);
                g.DrawLine(pen, mx - arm, my, mx + arm, my);
                g.DrawLine(pen, mx, my - arm, mx, my + arm);
                g.PixelOffsetMode = was;
            }
            Say(g, "Add List", Typography.Secondary(), soft, new Rectangle(gx + d + P(6), add.Y, add.Right - gx - d - P(6), add.Height));
            Hit("addlist", add, NewList);

            // the list
            int x = Side + P(22), vi = Array.IndexOf(smart, view);
            Color tint = vi >= 0 ? smartColors[vi] : ListColor(Math.Max(0, lists.IndexOf(view)));
            if (view == "All") tint = Ink;
            string q = search.Text.Trim();
            List<IslandNote> items = q.Length > 0 ? IslandNotes.All.Where(n => n.Text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList() : In(view);
            using (Font big = Typography.Pixel(28 * S, FontStyle.Bold, view))
            using (var b = new SolidBrush(tint)) g.DrawStringAA(Typography.Safe(q.Length > 0 ? "Search" : view), big, b, x - P(4), P(14));
            using (Font big = Typography.Pixel(28 * S, FontStyle.Regular, "0"))
            using (var b = new SolidBrush(tint))
            using (var right = new StringFormat { Alignment = StringAlignment.Far }) g.DrawStringAA(items.Count(n => !n.Done).ToString(), big, b, w - P(20), P(14), right);

            g.SetClip(new Rectangle(Side + 1, P(64), w - Side - 1, h - P(118)));
            y = P(70) - scroll + (rubber == null ? 0 : rubber.Offset);
            int start = y;
            string group = null;
            foreach (IslandNote item in items)
            {
                IslandNote n = item;
                if (view == "Scheduled" && q.Length == 0)
                {
                    string day = n.Due.Date < DateTime.Today ? "Past Due" : n.Due.Date == DateTime.Today ? "Today" : n.Due.Date == DateTime.Today.AddDays(1) ? "Tomorrow" : n.Due.ToString("ddd d MMM");
                    if (day != group) { group = day; Say(g, day, Typography.Heading(), soft, new Rectangle(x, y, w - x - P(16), P(26))); y += P(28); }
                }
                bool timed = n.Due != DateTime.MinValue;
                string under = string.Join("  ·  ", new[] { timed ? n.When : "", n.Repeat > 0 ? "↻ " + repeats[Math.Min(4, n.Repeat)] : "", n.Notes }.Where(t => !string.IsNullOrEmpty(t)).ToArray());
                int rh = under.Length > 0 ? P(48) : P(34);
                var r = new Rectangle(Side + P(8), y, w - Side - P(16), rh);
                string id = "r" + n.GetHashCode();
                int inset = n.Sub && vi < 0 && q.Length == 0 ? P(28) : 0; // subtasks show only inside their list, as on the Mac
                var circle = new Rectangle(x - P(2) + inset, y + P(7), P(19), P(19));
                using (var pen = new Pen(n.Done ? tint : soft, 1.4f * S)) g.DrawEllipse(pen, circle);
                if (n.Done) using (var b = new SolidBrush(tint)) g.FillEllipse(b, Rectangle.Inflate(circle, -P(3), -P(3)));
                Say(g, (n.Priority > 0 ? new string('!', Math.Min(3, n.Priority)) + " " : "") + n.Text, Typography.Body(), n.Done ? soft : Ink, new Rectangle(x + P(28) + inset, y + P(4), w - x - P(76) - inset, P(26)));
                if (under.Length > 0) Say(g, under, Typography.Secondary(), n.Overdue ? Color.FromArgb(255, 69, 58) : soft, new Rectangle(x + P(28) + inset, y + P(26), w - x - P(76) - inset, P(20)));
                if (n.Flagged) Flag(g, w - P(34), y + P(10), Color.FromArgb(255, 149, 0), true);
                if (y + rh > P(64) && y < h - P(54))
                {
                    Hit(id, r, null, () => NoteMenu(n), () => Rename(n));
                    Hit(id, Rectangle.Inflate(circle, P(6), P(6)), () => { IslandNotes.Toggle(n); IslandForm.DeskRemindersChanged(); Invalidate(); }, () => NoteMenu(n));
                }
                using (var pen = new Pen(Wash(18, 22))) g.DrawLine(pen, x + P(28), y + rh, w - P(16), y + rh);
                y += rh + P(2);
            }
            content = y - start;
            if (items.Count == 0) Say(g, view == "Completed" ? "No Completed Reminders" : "No Reminders", Typography.Body(), soft, new Rectangle(Side, h / 2 - P(20), w - Side, P(30)), TextFormatFlags.HorizontalCenter);
            g.ResetClip();

            if (vi < 0 && q.Length == 0)
            {
                var toggle = new Rectangle(w - P(230), P(24), P(140), P(26));
                Say(g, showCompleted ? "Hide Completed" : "Show Completed", Typography.Secondary(), Accent, toggle, TextFormatFlags.HorizontalCenter);
                Hit("showdone", toggle, () => { showCompleted = !showCompleted; Invalidate(); });
            }

            PaintPress(g);
            Hot over = hover == "" ? null : At(PointToClient(Cursor.Position));
            Rectangle lit = over == null ? Rectangle.Empty : over.R;
            if (lit.X >= Side) { if (lit.Y >= P(50)) lit = Rectangle.Intersect(lit, new Rectangle(Side + 1, P(64), w - Side - 1, h - P(118))); } // rows stay inside the list
            else if (lit.Bottom <= h - P(44)) lit = Rectangle.Intersect(lit, new Rectangle(0, P(48), Side, h - P(96)));
            PaintHover(g, over == null ? null : over.Id, lit, over != null && over.Id.StartsWith("g") ? P(14) : Array.IndexOf(smart, over == null ? "" : over.Id) >= 0 ? P(12) : -1);
            bar.Sync();

            // new reminder
            Pill(g, new Rectangle(Side + P(16), h - P(46), w - Side - P(32), P(32)), entry.BackColor, P(10));
            using (var pen = new Pen(Accent, 1.8f * S) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, Side + P(28), h - P(30), Side + P(40), h - P(30));
                g.DrawLine(pen, Side + P(34), h - P(36), Side + P(34), h - P(24));
            }
            PaintCross(g);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SendMessage(entry.Handle, 0x1501, (IntPtr)1, "New Reminder, e.g. “Call Sam tomorrow 5pm”"); // EM_SETCUEBANNER
            SendMessage(search.Handle, 0x1501, (IntPtr)1, "Search");
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            tick.Dispose();
            if (inst == this) inst = null;
            base.OnFormClosed(e);
        }
    }
}
