// The macOS sheet of MacDock's own apps: confirmations and one-line prompts that slide down from the window's title bar.
// (Their menus are MenuPopup, the same frosted menu as the dock and the menu bar.)

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed class MacSheet : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        readonly string title, message, primary;
        readonly bool destructive;
        readonly TextBox field;
        readonly float s;
        FrameTimer anim; // steps once per refresh of the monitor it is on
        readonly Stopwatch clock = new Stopwatch();
        Rectangle cancelR, okR, fieldR;
        int hover, pressed; // 1 cancel, 2 primary
        bool opening = true, accepted;
        Point rest;

        // Password prompt only: a "Show password" box, a status line, and a check that runs while the sheet stays open.
        Func<string, string> submit; // null = done, otherwise the error to show
        string status = "";
        bool failed, busy;
        Rectangle checkR;
        int titleH;
        const int MinPassword = 8;
        bool Ready { get { return submit == null || (!busy && field.TextLength >= MinPassword); } }

        int P(float v) { return (int)Math.Round(v * s); }

        // The field's text (or "" when there is no field) once the primary button is chosen; null when cancelled.
        public static string Show(Form owner, string title, string message, string primary, string text = null, bool destructive = false)
        {
            using (var sheet = new MacSheet(owner, title, message, primary, text, destructive))
            {
                sheet.ShowDialog(owner);
                return sheet.accepted ? (sheet.field == null ? "" : sheet.field.Text) : null;
            }
        }

        // Modeless, as it stays up while the password is tried.
        public static MacSheet Password(string title, string primary, string error, Func<string, string> submit)
        {
            var sheet = new MacSheet(null, title, "", primary, "", false, submit);
            sheet.status = error ?? ""; sheet.failed = true;
            sheet.FormClosed += (o, e) => sheet.Dispose();
            sheet.Show();
            return sheet;
        }

        MacSheet(Form owner, string title, string message, string primary, string text, bool destructive, Func<string, string> submit = null)
        {
            this.submit = submit;
            this.title = title; this.message = message ?? ""; this.primary = primary; this.destructive = destructive;
            Screen screen = owner != null ? Screen.FromControl(owner) : Screen.FromPoint(Cursor.Position);
            s = Dpi.Of(screen);
            TopMost = owner == null;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; AutoScaleMode = AutoScaleMode.None; KeyPreview = true;
            StartPosition = FormStartPosition.Manual; Opacity = 0; Text = title;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = Theme.Light ? Color.FromArgb(246, 246, 248) : Color.FromArgb(44, 44, 48);
            int w = P(300);
            using (var probe = Graphics.FromHwnd(IntPtr.Zero))
            using (var wrap = Centered(true))
            {
                string safe = Typography.Safe(title);
                Typography.Prepare(probe);
                float line = probe.MeasureString("Ag", Typography.FontFor(Typography.Heading(), safe), w, wrap).Height;
                float all = probe.MeasureString(safe, Typography.FontFor(Typography.Heading(), safe), w - P(32), wrap).Height;
                titleH = Math.Max(P(24), (int)Math.Ceiling(Math.Min(all, line * 3)));
            }
            int y = P(18 + 6) + titleH;
            if (this.message.Length > 0) y += P(40);
            if (text != null)
            {
                fieldR = new Rectangle(P(20), y + P(4), w - P(40), P(30));
                field = new TextBox { BorderStyle = BorderStyle.None, Text = text, Font = Typography.Secondary() };
                field.BackColor = Theme.Light ? Color.White : Color.FromArgb(64, 64, 70);
                field.ForeColor = Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 242);
                Controls.Add(field);
                MacWindow.MacText(this, field); SearchCaret.Attach(field);
                field.SetBounds(fieldR.X + P(10), fieldR.Y + (fieldR.Height - field.PreferredHeight) / 2, fieldR.Width - P(20), field.PreferredHeight);
                y = fieldR.Bottom;
                if (submit != null)
                {
                    field.PasswordChar = '\u2022'; field.MaxLength = 64;
                    field.TextChanged += (o, e) => Invalidate();
                    checkR = new Rectangle(P(20), y + P(10), P(150), P(18));
                    y = checkR.Bottom + P(4 + 34); // two status lines under the box
                }
            }
            y += P(16);
            int half = (w - P(40) - P(8)) / 2;
            cancelR = new Rectangle(P(20), y, half, P(32));
            okR = new Rectangle(cancelR.Right + P(8), y, half, P(32));
            Size = new Size(w, y + P(32 + 16));
            // under the title bar, centred on the window
            // (without a window, in the upper part of the screen)
            Rectangle wa = screen.WorkingArea;
            Point top = owner != null ? owner.PointToScreen(Point.Empty) : new Point(wa.Left, wa.Top + wa.Height / 4);
            rest = new Point(top.X + ((owner != null ? owner.ClientSize.Width : wa.Width) - w) / 2, top.Y);
            Location = new Point(rest.X, rest.Y - P(20));
            (anim = new FrameTimer(this)).Tick += (o, e) => Step();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int off = 1; DwmSetWindowAttribute(Handle, 3, ref off, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (TopMost) { WinUtil.Focus(Handle); Activate(); } // no owner window to take the focus from
            if (field != null) { field.Focus(); field.SelectAll(); } else Focus();
            anim.Start();
        }

        void Step()
        {
            if (!clock.IsRunning) clock.Start();
            double dur = (opening ? 220 : 130) * Math.Max(0.01, Motion.Scale), t = Math.Min(1, clock.Elapsed.TotalMilliseconds / dur);
            double shown = Motion.Scale <= 0 ? (opening ? 1 : 0) : opening ? Tokens.EaseOut(t) : 1 - Tokens.EaseIn(t);
            Location = new Point(rest.X, rest.Y - (int)(P(20) * (1 - shown)));
            Opacity = 0.97 * shown;
            if (t < 1 && Motion.Scale > 0) return;
            anim.Stop(); clock.Reset();
            if (opening) return;
            if (Modal) DialogResult = accepted ? DialogResult.OK : DialogResult.Cancel; else Close();
        }

        void Leave_(bool ok)
        {
            if (!opening) return;
            if (ok && submit != null) { Submit(); return; }
            accepted = ok; opening = false; clock.Reset(); anim.Start();
        }

        void Submit()
        {
            if (!Ready) return;
            string key = field.Text;
            busy = true; failed = false; status = "Connecting..."; Invalidate();
            System.Threading.Tasks.Task.Run(() =>
            {
                string result = submit(key);
                try
                {
                    if (IsDisposed) return;
                    BeginInvoke(new Action(() =>
                    {
                        busy = false;
                        if (result == null) { submit = null; Leave_(true); return; }
                        failed = true; status = result; field.Focus(); field.SelectAll(); Invalidate();
                    }));
                }
                catch (InvalidOperationException) { }   // closed while connecting
            });
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (keys == Keys.Escape) { Leave_(false); return true; }
            if (keys == Keys.Enter) { Leave_(!destructive); return true; } // Return never destroys anything
            return base.ProcessCmdKey(ref msg, keys);
        }

        int At(Point p) { return cancelR.Contains(p) ? 1 : okR.Contains(p) ? 2 : 0; }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = At(e.Location); if (h != hover) { hover = h; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = 0; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = At(e.Location); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int p = pressed; pressed = 0; Invalidate();
            if (submit != null && e.Button == MouseButtons.Left && checkR.Contains(e.Location))
            {
                field.PasswordChar = field.PasswordChar == '\0' ? '\u2022' : '\0'; field.Focus(); return;
            }
            if (p != 0 && p == At(e.Location)) Leave_(p == 2);
        }

        static StringFormat Centered(bool wrap)
        {
            var f = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
            if (!wrap) f.FormatFlags = StringFormatFlags.NoWrap;
            return f;
        }

        // GDI+ grayscale anti-aliasing: ClearType from TextRenderer turns jagged on this see-through window.
        void Say(Graphics g, string text, Font f, Color c, Rectangle r, bool wrap, bool left = false)
        {
            string safe = Typography.Safe(text);
            using (var b = new SolidBrush(c))
            using (var format = Centered(wrap))
            {
                if (left) format.Alignment = StringAlignment.Near;
                Typography.Prepare(g);
                g.DrawStringAA(safe, Typography.FontFor(f, safe), b, r, format);
            }
        }

        void PasswordExtras(Graphics g, Color ink, Color soft)
        {
            bool on = field.PasswordChar == '\0';
            var box = new Rectangle(checkR.X, checkR.Y + (checkR.Height - P(14)) / 2, P(14), P(14));
            using (GraphicsPath p = Layered.RoundedRect(box, P(4)))
            {
                using (var b = new SolidBrush(on ? Color.FromArgb(10, 132, 255) : field.BackColor)) g.FillPath(b, p);
                if (!on) using (var pen = new Pen(Color.FromArgb(70, ink), Math.Max(1f, s))) g.DrawPath(pen, p);
            }
            if (on)
                using (var pen = new Pen(Color.White, 1.8f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, new[] { new PointF(box.X + 3.2f * s, box.Y + 7.4f * s), new PointF(box.X + 5.9f * s, box.Y + 10.2f * s), new PointF(box.X + 10.8f * s, box.Y + 3.9f * s) });
            Say(g, "Show password", Typography.Secondary(), ink, new Rectangle(box.Right + P(7), checkR.Y, checkR.Width, checkR.Height), false, true);
            if (status.Length > 0) Say(g, status, Typography.Secondary(), failed ? Color.FromArgb(255, 69, 58) : soft, new Rectangle(P(16), checkR.Bottom + P(4), Width - P(32), P(34)), true);
        }

        void Button_(Graphics g, Rectangle r, string label, Color fill, Color ink, int id)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, r.Height / 2f))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                if (hover == id) using (var b = new SolidBrush(Color.FromArgb(pressed == id ? 45 : 20, Theme.Light ? Color.Black : Color.White))) g.FillPath(b, p);
            }
            Say(g, label, Typography.Heading(), ink, r, false);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            Color ink = Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 242);
            Color soft = Theme.Light ? Color.FromArgb(110, 110, 116) : Color.FromArgb(165, 165, 172);
            Say(g, title, Typography.Heading(), ink, new Rectangle(P(16), P(18), Width - P(32), titleH), true);
            if (message.Length > 0) Say(g, message, Typography.Secondary(), soft, new Rectangle(P(16), P(22) + titleH, Width - P(32), P(40)), true);
            if (field != null)
                using (GraphicsPath p = Layered.RoundedRect(fieldR, P(8)))
                using (var b = new SolidBrush(field.BackColor))
                using (var ring = new Pen(Color.FromArgb(150, 10, 132, 255), 2f * s)) { g.FillPath(b, p); g.DrawPath(ring, p); }
            if (submit != null) PasswordExtras(g, ink, soft);
            Color grey = Color.FromArgb(Theme.Light ? 22 : 38, Theme.Light ? Color.Black : Color.White), blue = Color.FromArgb(10, 132, 255);
            Button_(g, cancelR, "Cancel", destructive ? blue : grey, destructive ? Color.White : ink, 1);
            Button_(g, okR, primary, destructive ? grey : Ready ? blue : Color.FromArgb(110, blue), destructive ? Color.FromArgb(255, 69, 58) : Color.FromArgb(Ready ? 255 : 150, Color.White), 2);
            if (GlassRim.On) GlassRim.Draw(g, new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), P(8), s, false, null, GlassRim.Soft);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { anim.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
