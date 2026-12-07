// The macOS date picker popover: a small month with a time stepper. Every change is handed back at once; a click
// elsewhere, Return or Esc closes it.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed class MacDatePicker : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        DateTime value, month;
        readonly bool withTime;
        readonly Action<DateTime> changed;
        readonly float s;
        Point mouse;

        int P(float v) { return (int)Math.Round(v * s); }

        public static void Show(Form owner, Point at, DateTime value, bool withTime, Action<DateTime> changed)
        {
            var p = new MacDatePicker(owner, at, value, withTime, changed);
            p.Show(owner);
            p.Activate();
        }

        MacDatePicker(Form owner, Point at, DateTime value, bool withTime, Action<DateTime> changed)
        {
            this.value = value; month = new DateTime(value.Year, value.Month, 1); this.withTime = withTime; this.changed = changed;
            s = Dpi.Of(Screen.FromPoint(at));
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; AutoScaleMode = AutoScaleMode.None; KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Size = new Size(P(232), P(withTime ? 262 : 222));
            Rectangle wa = Screen.FromPoint(at).WorkingArea;
            Location = new Point(Math.Max(wa.X, Math.Min(at.X, wa.Right - Width)), Math.Max(wa.Y, Math.Min(at.Y, wa.Bottom - Height)));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (IsHandleCreated) BeginInvoke((Action)Close); }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (keys == Keys.Escape || keys == Keys.Enter) { Close(); return true; }
            if (keys == Keys.Left) { Set(value.AddDays(-1)); return true; }
            if (keys == Keys.Right) { Set(value.AddDays(1)); return true; }
            if (keys == Keys.Up) { Set(value.AddDays(-7)); return true; }
            if (keys == Keys.Down) { Set(value.AddDays(7)); return true; }
            return base.ProcessCmdKey(ref msg, keys);
        }

        void Set(DateTime to)
        {
            value = to; month = new DateTime(to.Year, to.Month, 1);
            changed(value); Invalidate();
        }

        DateTime First
        {
            get { return month.AddDays(-(((int)month.DayOfWeek - (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek + 7) % 7)); }
        }

        Rectangle Day(int n) { return new Rectangle(P(11) + (n % 7) * P(30), P(58) + (n / 7) * P(26), P(30), P(26)); }
        Rectangle Prev { get { return new Rectangle(Width - P(62), P(8), P(24), P(24)); } }
        Rectangle Next { get { return new Rectangle(Width - P(34), P(8), P(24), P(24)); } }
        // time steppers: hour -, hour +, minute -, minute +
        Rectangle Step(int i) { return new Rectangle(P(i < 2 ? 14 + i * 52 : 122 + (i - 2) * 52), P(224), P(i % 2 == 0 ? 24 : 24), P(24)); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (Prev.Contains(e.Location)) { month = month.AddMonths(-1); Invalidate(); return; }
            if (Next.Contains(e.Location)) { month = month.AddMonths(1); Invalidate(); return; }
            for (int n = 0; n < 42; n++) if (Day(n).Contains(e.Location)) { Set(First.AddDays(n).Add(value.TimeOfDay)); return; }
            if (!withTime) return;
            for (int i = 0; i < 4; i++)
                if (Step(i).Contains(e.Location)) { Set(i < 2 ? value.AddHours(i == 0 ? -1 : 1) : value.AddMinutes(i == 2 ? -5 : 5)); return; }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int by = e.Delta > 0 ? 1 : -1;
            if (withTime && e.Y > P(216)) Set(e.X < Width / 2 ? value.AddHours(by) : value.AddMinutes(by));
            else { month = month.AddMonths(-by); Invalidate(); }
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); mouse = e.Location; Invalidate(); }

        void Say(Graphics g, string text, Font f, Color c, Rectangle r)
        {
            TextRenderer.DrawText(g, Typography.Safe(text), f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color back = Theme.Light ? Color.FromArgb(246, 246, 248) : Color.FromArgb(44, 44, 48);
            Color ink = Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 242);
            Color soft = Theme.Light ? Color.FromArgb(120, 120, 126) : Color.FromArgb(150, 150, 156);
            Color wash = Color.FromArgb(Theme.Light ? 20 : 32, Theme.Light ? Color.Black : Color.White);
            g.Clear(back);
            TextRenderer.DrawText(g, month.ToString("MMMM yyyy"), Typography.Heading(), new Point(P(14), P(11)), ink);
            foreach (var arrow in new[] { Prev, Next })
            {
                if (arrow.Contains(mouse)) using (var b = new SolidBrush(wash)) g.FillEllipse(b, arrow);
                Say(g, arrow == Prev ? "‹" : "›", Typography.Heading(), ink, arrow);
            }
            DateTime first = First;
            for (int i = 0; i < 7; i++) Say(g, first.AddDays(i).ToString("ddd").Substring(0, 1), Typography.Label(), soft, new Rectangle(Day(i).X, P(36), P(30), P(20)));
            for (int n = 0; n < 42; n++)
            {
                DateTime d = first.AddDays(n);
                Rectangle r = Day(n);
                var dot = new Rectangle(r.X + P(3), r.Y + P(1), P(24), P(24));
                bool chosen = d == value.Date;
                if (chosen) using (var b = new SolidBrush(Color.FromArgb(10, 132, 255))) g.FillEllipse(b, dot);
                else if (r.Contains(mouse)) using (var b = new SolidBrush(wash)) g.FillEllipse(b, dot);
                Say(g, d.Day.ToString(), Typography.Secondary(), chosen ? Color.White : d == DateTime.Today ? Color.FromArgb(10, 132, 255) : d.Month == month.Month ? ink : soft, r);
            }
            if (withTime)
            {
                for (int i = 0; i < 4; i++)
                {
                    using (var b = new SolidBrush(wash)) g.FillEllipse(b, Step(i));
                    if (Step(i).Contains(mouse)) using (var b = new SolidBrush(wash)) g.FillEllipse(b, Step(i));
                    Say(g, i % 2 == 0 ? "−" : "+", Typography.Heading(), ink, Step(i));
                }
                Say(g, value.ToString("HH"), Typography.Heading(), ink, new Rectangle(P(38), P(224), P(28), P(24)));
                Say(g, ":", Typography.Heading(), soft, new Rectangle(P(104), P(224), P(12), P(24)));
                Say(g, value.ToString("mm"), Typography.Heading(), ink, new Rectangle(P(146), P(224), P(28), P(24)));
            }
            if (GlassRim.On) GlassRim.Draw(g, new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), P(8), s, false);
        }
    }
}
