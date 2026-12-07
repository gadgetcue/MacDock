// AI assistants in the dock: one "AI Apps" widget with an ask panel, and an optional tile per assistant.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed class AiAppsWidget : DockWidget, IWidgetMenu
    {
        public override string Id { get { return "ai-apps"; } }
        public override string Name { get { return "AI Apps"; } }
        public override string Category { get { return "AI"; } }
        public override string Desc { get { return "Your AI assistants and a box to ask one a question."; } }
        public override string Sig() { return string.Join(",", AiApps.List().Take(4).Select(e => e.Id).ToArray()); }
        public override bool HasPanel { get { return false; } }
        public override bool Click() { AiPanel.Toggle(null, Widgets.LastAnchor); return true; }

        public void Menu(List<MenuEntry> list)
        {
            Point at = Widgets.LastAnchor;
            list.Add(MenuEntry.Item("Open AI Apps", null, () => AiPanel.Toggle(null, at)));
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(70, 70, 82), Color.FromArgb(28, 28, 34));
        }

        // The small app tiles carry the App icon style themselves, so they go on after the plate has it.
        public override void DrawOver(Graphics g, int s)
        {
            List<AiEntry> l = AiApps.List();
            float d = s * 0.34f, gap = s * 0.06f, x0 = (s - 2 * d - gap) / 2f;
            for (int i = 0; i < Math.Min(4, l.Count); i++)
                AiApps.StyledTile(g, l[i], new RectangleF(x0 + (i % 2) * (d + gap), x0 + (i / 2) * (d + gap), d, d));
        }
    }

    // One assistant as its own tile: a click opens it, the menu asks it something.
    sealed class AiTileWidget : DockWidget, IWidgetMenu
    {
        readonly AiEntry e;
        AiTileWidget(AiEntry e) { this.e = e; }
        public static IEnumerable<DockWidget> All() { return AiApps.BuiltIn.Select(x => (DockWidget)new AiTileWidget(x)).ToArray(); }

        public override string Id { get { return "ai-" + e.Id; } }
        public override string Name { get { return e.Name; } }
        public override string Category { get { return "AI"; } }
        public override string Desc { get { return "Opens " + e.Name + (e.AppName != null ? " (its desktop app when installed, otherwise the website)." : " in your browser."); } }
        public override bool HasPanel { get { return false; } }
        public override bool Click() { Widgets.ClosePopover(); AiApps.Open(e); return true; }

        public void Menu(List<MenuEntry> list)
        {
            Point at = Widgets.LastAnchor;
            list.Add(MenuEntry.Item("Ask " + e.Name + "...", null, () => AiPanel.Toggle(e.Id, at)));
        }

        public override bool KeepLook { get { return true; } } // StyledTile already applies the App icon style
        public override void DrawTile(Graphics g, int s) { AiApps.StyledTile(g, e, new RectangleF(2, 2, s - 4, s - 4)); }
    }

    // The panel above the dock. Unlike the other widget panels it takes the keyboard, for the ask box.
    sealed class AiPanel : Form
    {
        static AiPanel open;
        static string closedFor = ""; static DateTime closedAt = DateTime.MinValue;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);

        readonly float sc;
        readonly string key;
        readonly TextBox box = new TextBox();
        readonly Font font, small, title;
        readonly List<KeyValuePair<RectangleF, AiEntry>> hits = new List<KeyValuePair<RectangleF, AiEntry>>();
        readonly Timer poll = new Timer { Interval = 40 };
        AiEntry chosen, hover;
        static readonly Color Back = Color.FromArgb(30, 30, 34), Field = Color.FromArgb(55, 55, 60);

        public static void Toggle(string id, Point anchor)
        {
            string key = id ?? "";
            Widgets.ClosePopover();
            if (open != null) { string was = open.key; open.Close(); if (was == key) return; }
            if (closedFor == key && (DateTime.UtcNow - closedAt).TotalMilliseconds < 300) return; // the press that closed it was this click
            open = new AiPanel(id, anchor);
            open.Show();
        }

        AiPanel(string id, Point anchor)
        {
            key = id ?? "";
            chosen = (id != null ? AiApps.Find(id) : null) ?? AiApps.Default;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) sc = Math.Max(1f, g.DpiX / 96f);
            font = Typography.Text(10.5f); small = Typography.Text(8.5f); title = Typography.Text(10f, Weight.Semibold);
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true;
            Text = "MacDock AI Apps";
            BackColor = Back; DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            int rows = Math.Max(1, (AiApps.List().Count + 3) / 4);
            int w = (int)(344 * sc), h = (int)((118 + rows * 76 + 8) * sc);
            Screen scr = Screen.FromPoint(anchor);
            int x = Math.Max(scr.WorkingArea.Left + 8, Math.Min(scr.WorkingArea.Right - w - 8, anchor.X - w / 2));
            int y = Math.Max(scr.WorkingArea.Top + 8, anchor.Y - (int)(8 * sc) - h);
            Bounds = new Rectangle(x, y, w, h);
            using (var p = Layered.RoundedRect(new RectangleF(0, 0, w, h), 18 * sc)) Region = new Region(p);

            box.Font = font; box.BorderStyle = BorderStyle.None; box.BackColor = Field; box.ForeColor = Color.White; box.MaxLength = 6000;
            box.Bounds = new Rectangle((int)(30 * sc), (int)(52 * sc), w - (int)(60 * sc), (int)(22 * sc));
            box.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Go(chosen, box.Text); }
                else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Close(); }
            };
            box.HandleCreated += (s, e) => Cue();
            Controls.Add(box);

            Shown += (s, e) => { Activate(); Native.SetForegroundWindow(Handle); box.Focus(); };
            // Also closes on a click elsewhere when Windows did not give the panel the focus.
            poll.Tick += (s, e) => { if (Control.MouseButtons != MouseButtons.None && !Bounds.Contains(Cursor.Position)) Close(); };
            poll.Start();
        }

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8; return cp; } }

        void Cue()
        {
            if (box.IsHandleCreated) SendMessage(box.Handle, 0x1501, (IntPtr)1, chosen == null ? "" : "Ask " + Typography.Safe(chosen.Name) + "..."); // EM_SETCUEBANNER
        }

        void Go(AiEntry e, string prompt)
        {
            AiApps.Ask(e, prompt);
            Close();
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!IsDisposed) BeginInvoke((Action)Close); }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            poll.Stop(); poll.Dispose();
            if (open == this) open = null;
            closedFor = key; closedAt = DateTime.UtcNow;
            base.OnFormClosed(e);
        }

        void Say(Graphics g, string t, Font f, Color c, RectangleF r, StringAlignment h)
        {
            t = Typography.Safe(t);
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = h, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(t, Typography.FontFor(f, t), b, r, sf);
        }

        PressFx fx;
        PressFx Fx
        {
            get
            {
                if (fx == null)
                {
                    fx = new PressFx(this, p => { foreach (var h in hits) if (h.Key.Contains(p)) return h.Key; return null; }, Invalidate) { AlwaysHand = true };
                    Disposed += (s, e) => fx.Dispose();
                }
                return fx;
            }
        }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Fx.Down(e.Location); }

        protected override void OnPaint(PaintEventArgs e) { Fx.Paint(e, ClientSize, Draw); }

        void Draw(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Back);
            using (var p = Layered.RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 18 * sc))
            using (var pen = new Pen(Color.FromArgb(46, 255, 255, 255))) g.DrawPath(pen, p);
            Color dim = Color.FromArgb(150, 255, 255, 255);
            Say(g, "AI Apps", title, Color.White, new RectangleF(16 * sc, 14 * sc, Width - 32 * sc, 22 * sc), StringAlignment.Near);
            var field = new RectangleF(16 * sc, 44 * sc, Width - 32 * sc, 36 * sc);
            using (var p = Layered.RoundedRect(field, 12 * sc))
            using (var b = new SolidBrush(Field)) g.FillPath(b, p);
            Say(g, AiApps.Hint(chosen), small, dim, new RectangleF(16 * sc, 84 * sc, Width - 32 * sc, 20 * sc), StringAlignment.Near);
            hits.Clear();
            List<AiEntry> l = AiApps.List();
            float cw = (Width - 24 * sc) / 4f, ch = 76 * sc, d = 44 * sc;
            for (int i = 0; i < l.Count; i++)
            {
                var cell = new RectangleF(12 * sc + (i % 4) * cw, 110 * sc + (i / 4) * ch, cw, ch);
                bool on = chosen != null && l[i].Id == chosen.Id, over = hover != null && l[i].Id == hover.Id;
                if (on || over)
                    using (var p = Layered.RoundedRect(RectangleF.Inflate(cell, -3 * sc, -1 * sc), 14 * sc))
                    using (var b = new SolidBrush(Color.FromArgb(on ? 42 : 22, 255, 255, 255))) g.FillPath(b, p);
                AiApps.StyledTile(g, l[i], new RectangleF(cell.X + (cw - d) / 2, cell.Y + 6 * sc, d, d));
                Say(g, l[i].Name, small, Color.White, new RectangleF(cell.X + 2, cell.Y + 52 * sc, cw - 4, 18 * sc), StringAlignment.Center);
                hits.Add(new KeyValuePair<RectangleF, AiEntry>(cell, l[i]));
            }
        }

        AiEntry At(Point p) { foreach (var h in hits) if (h.Key.Contains(p)) return h.Value; return null; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Fx.Move(e.Location);
            AiEntry at = At(e.Location);
            if (at != hover) { hover = at; Cursor = at != null ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Fx.Leave(); hover = null; Invalidate(); }

        // A tile opens its assistant; with something typed, it asks that assistant.
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            Fx.Up();
            AiEntry at = At(e.Location);
            if (at != null && e.Button == MouseButtons.Left) Go(at, box.Text);
            else if (at != null && e.Button == MouseButtons.Right) { chosen = at; Cue(); Invalidate(); box.Focus(); } // right-click: choose who Enter asks
        }
    }
}
