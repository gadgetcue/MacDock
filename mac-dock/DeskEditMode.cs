// Desktop widget edit mode: widgets carry a "−" badge, "+" and "Done" pills sit at the top of
// the screen, a dragged widget lifts, the one it is over lights up and the two become a stack; a picked-up stack shows
// its two round switches underneath.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // A small glass control floating over the desktop (a pill, or the stack's switches).
    sealed class DeskChip : Form
    {
        readonly Surface surface;
        readonly float scale;
        readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
        readonly Action<Graphics, DeskChip> paint;
        readonly GlassShape[] glass;
        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } }

        public DeskChip(Point at, Size logical, float scale, bool pill, Action<Graphics, DeskChip> paint)
        {
            this.scale = scale; this.paint = paint;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; TopMost = true; Text = "";
            Bounds = new Rectangle(at.X, at.Y, (int)(logical.Width * scale), (int)(logical.Height * scale));
            surface = new Surface(Width, Height);
            glass = pill ? new[] { new GlassShape(new RectangleF(0, 0, Width, Height), Height / 2f) } : new GlassShape[0];
            Show(); Redraw();
        }

        public void Hit(RectangleF r, Action a) { hits.Add(new KeyValuePair<RectangleF, Action>(r, a)); }

        public void Redraw()
        {
            hits.Clear();
            using (Graphics g = surface.Begin())
            {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                paint(g, this);
            }
            LiveBlur.Set(this, glass);
            surface.Present(Handle, Left, Top);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            var at = new PointF(e.X / scale, e.Y / scale);
            try { for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Key.Contains(at)) { hits[i].Value(); return; } }
            catch (Exception ex) { Program.Log("Widget control: " + ex); }
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void Dispose(bool disposing) { if (disposing) surface.Dispose(); base.Dispose(disposing); }
    }

    static class DeskEditMode
    {
        public static bool On { get; private set; }
        static readonly List<DeskChip> pills = new List<DeskChip>();
        static System.Windows.Forms.Timer watch;
        static DeskChip chips;
        static System.Windows.Forms.Timer chipsAway;

        public static void Enter()
        {
            if (On) return;
            On = true; resting = false; wasDown = true;
            DeskExpand.Shut(); DeskStackEdit.Shut();
            foreach (Screen s in DeskWidgets.Windows.Select(w => Screen.FromControl(w).DeviceName).Distinct().Select(n => Screen.AllScreens.First(s => s.DeviceName == n)))
            {
                float k = Dpi.Of(s);
                Rectangle a = s.WorkingArea;
                int top = a.Top + (int)(34 * k);
                pills.Add(new DeskChip(new Point(a.Left + (int)(16 * k), top), new Size(44, 32), k, true, (g, c) =>
                {
                    Backing(g, new RectangleF(0, 0, 44, 32));
                    using (var p = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) { g.DrawLine(p, 15, 16, 29, 16); g.DrawLine(p, 22, 9, 22, 23); }
                    c.Hit(new RectangleF(0, 0, 44, 32), () => DeskWidgets.OpenGallery());
                }));
                pills.Add(new DeskChip(new Point(a.Right - (int)(104 * k), top), new Size(88, 32), k, true, (g, c) =>
                {
                    Backing(g, new RectangleF(0, 0, 88, 32));
                    WxArt.Text(g, "Done", 14, true, Color.White, 16, 0, 44, 32);
                    using (var p = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(p, new[] { new PointF(60, 16), new PointF(65, 21), new PointF(73, 11) });
                    c.Hit(new RectangleF(0, 0, 88, 32), Leave);
                }));
            }
            foreach (DeskWindow w in DeskWidgets.Windows.ToList()) w.Refresh(true);
            watch = new System.Windows.Forms.Timer { Interval = 200 };
            watch.Tick += (s, e) => { try { Watch(); } catch (Exception ex) { Program.Log("Widget edit mode: " + ex); Leave(); } };
            watch.Start();
            Program.Log("Widget edit mode on");
        }

        public static void Leave()
        {
            if (!On) return;
            On = false;
            if (watch != null) { watch.Dispose(); watch = null; }
            foreach (DeskChip c in pills) c.Close();
            pills.Clear(); HideSwitches();
            foreach (DeskWindow w in DeskWidgets.Windows) w.Refresh(true);
            Program.Log("Widget edit mode off");
        }

        static void Backing(Graphics g, RectangleF r)
        {
            using (GraphicsPath p = Layered.RoundedRect(r, r.Height / 2)) using (var b = new SolidBrush(Color.FromArgb(150, 40, 40, 44))) g.FillPath(b, p);
        }

        // Done, Escape or a click on the empty desktop ends it. While another program is in front it only rests: the
        // moving pictures and pills are above everything, so they step out of the way.
        static bool resting, wasDown = true;
        static void Watch()
        {
            if ((Native.GetAsyncKeyState(0x1B) & 0x8000) != 0) { Leave(); return; }
            IntPtr w = Win32.GetForegroundWindow();
            uint front; Native.GetWindowThreadProcessId(w, out front);
            bool ours = front == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            bool desktop = ours || w == IntPtr.Zero || IsDesktop(w);
            bool down = (Native.GetAsyncKeyState(1) & 0x8000) != 0;
            if (down && !wasDown && IsDesktop(WindowFromPoint(Cursor.Position))) { wasDown = down; Leave(); return; }
            wasDown = down;
            if (resting != !desktop)
            {
                resting = !desktop;
                foreach (DeskChip c in pills) c.Visible = !resting;
                if (resting) HideSwitches();
            }
        }

        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
        static bool IsDesktop(IntPtr h)
        {
            var name = new System.Text.StringBuilder(64); NativeMethods.GetClassName(h, name, 64);
            string c = name.ToString();
            return c == "Progman" || c == "WorkerW" || c == "SysListView32" || c == "SHELLDLL_DefView";
        }

        // ---------- a picked-up stack's switches ----------

        public static void ShowSwitches(DeskWindow w)
        {
            HideSwitches();
            if (w.Item.Cards == null) return;
            float k = w.Zoom;
            Screen s = Screen.FromControl(w);
            int wide = (int)(260 * k), high = (int)(100 * k);
            int y = w.Bottom + (int)(8 * k) + high > s.WorkingArea.Bottom ? w.Top - high - (int)(8 * k) : w.Bottom + (int)(8 * k);
            chips = new DeskChip(new Point(w.Left + (w.Width - wide) / 2, y), new Size(260, 100), k, false, (g, c) =>
            {
                DeskItem item = w.Item;
                Round(g, c, 65, "Smart Rotate", item.Smart, false, () => { item.Smart = !item.Smart; });
                Round(g, c, 195, "Suggestions", item.Suggest, true, () => { item.Suggest = !item.Suggest; });
            });
            Linger();
        }

        static void Round(Graphics g, DeskChip c, float x, string label, bool on, bool star, Action flip)
        {
            using (var b = new SolidBrush(on ? Color.FromArgb(10, 132, 255) : Color.FromArgb(230, 72, 72, 74))) g.FillEllipse(b, x - 24, 4, 48, 48);
            using (var p = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (!on) { p.DashStyle = DashStyle.Dash; g.DrawEllipse(p, x - 10, 18, 20, 20); }
                else if (star) for (int i = 0; i < 4; i++) { double a = i * Math.PI / 4; float cx = (float)Math.Cos(a) * 11, cy = (float)Math.Sin(a) * 11; g.DrawLine(p, x - cx, 28 - cy, x + cx, 28 + cy); }
                else { g.DrawArc(p, x - 10, 18, 20, 20, 200, 140); g.DrawArc(p, x - 10, 18, 20, 20, 20, 140); }
            }
            using (var back = new SolidBrush(Color.FromArgb(150, 30, 30, 34))) using (GraphicsPath p = Layered.RoundedRect(new RectangleF(x - 60, 58, 120, 38), 10)) g.FillPath(back, p);
            WxArt.Text(g, label, 11.5f, true, Color.White, x - 60, 60, 120, 17, StringAlignment.Center);
            WxArt.Text(g, on ? "On" : "Off", 11, false, Color.FromArgb(200, 255, 255, 255), x - 60, 77, 120, 16, StringAlignment.Center);
            c.Hit(new RectangleF(x - 60, 0, 120, 100), () => { flip(); DeskWidgets.Save(); c.Redraw(); Linger(); });
        }

        static void Linger()
        {
            if (chipsAway != null) chipsAway.Dispose();
            chipsAway = new System.Windows.Forms.Timer { Interval = 5000 };
            chipsAway.Tick += (s, e) => HideSwitches();
            chipsAway.Start();
        }

        public static void HideSwitches()
        {
            if (chipsAway != null) { chipsAway.Dispose(); chipsAway = null; }
            if (chips != null) { chips.Close(); chips = null; }
        }
    }

    sealed partial class DeskWindow
    {
        bool lifted, soft, lit;      // being dragged; over a stack target (content softens); is that target
        DeskWindow over;

        public bool Resting { get { return !lifted && !paging && under == null && !settling && !vanishing && shown >= 1 && surface != null; } }

        // picked up: a little larger, about its own centre
        void Lift()
        {
            if (lifted) return;
            lifted = true;
            float k = 1.05f;
            var now = Bounds;
            scale *= k;
            int w = (int)Math.Round(now.Width * k), h = (int)Math.Round(now.Height * k);
            var next = new Rectangle(now.X - (w - now.Width) / 2, now.Y - (h - now.Height) / 2, w, h);
            surface.Dispose(); surface = new Surface(w, h); if (moving != null) { moving.Dispose(); moving = null; }
            start = new Point(start.X + next.X - now.X, start.Y + next.Y - now.Y);
            Bounds = next;
            LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, w, h), DeskArt.Radius * scale));
            Refresh(true);
            if (Item.Cards != null) DeskEditMode.ShowSwitches(this);
        }

        void Hover()
        {
            DeskWindow t = DeskWidgets.StacksOn ? DeskWidgets.Under(this) : null;
            if (t == over) return;
            if (over != null && !over.IsDisposed) over.Light(false);
            over = t; soft = t != null;
            if (t != null) { t.Light(true); DeskEditMode.HideSwitches(); }
            Refresh(true);
        }

        public void Light(bool on) { if (lit == on) return; lit = on; Refresh(true); }

        // set down again at its own size (the place is chosen by the caller)
        void Land()
        {
            if (over != null && !over.IsDisposed) over.Light(false);
            over = null; soft = false;
            if (!lifted) return;
            lifted = false;
            Point middle = new Point(Left + Width / 2, Top + Height / 2);
            scale = Dpi.Of(Screen.FromPoint(middle));
            Size z = DeskWidgets.Logical(Item.Size);
            int w = (int)Math.Round(z.Width * scale), h = (int)Math.Round(z.Height * scale);
            surface.Dispose(); surface = new Surface(w, h); if (moving != null) { moving.Dispose(); moving = null; }
            Bounds = new Rectangle(middle.X - w / 2, middle.Y - h / 2, w, h);
            LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, w, h), DeskArt.Radius * scale));
            Refresh(true);
        }

        // what edit mode and dragging add on top of the widget's own picture (called at the end of Render)
        void Decorate()
        {
            if (soft)
                using (var small = new Bitmap(Math.Max(1, Width / 14), Math.Max(1, Height / 14)))
                {
                    using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(surface.Bitmap, 0, 0, small.Width, small.Height); }
                    using (Graphics g = surface.Begin())
                    using (var a = new System.Drawing.Imaging.ImageAttributes())
                    {
                        a.SetWrapMode(WrapMode.TileFlipXY);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        using (GraphicsPath clip = Layered.RoundedRect(new RectangleF(0, 0, Width, Height), DeskArt.Radius * scale)) g.SetClip(clip);
                        g.DrawImage(small, new Rectangle(0, 0, Width, Height), 0, 0, small.Width, small.Height, GraphicsUnit.Pixel, a);
                    }
                }
            if (!lit && !DeskEditMode.On) return;
            // draw over what is there
            using (Graphics g = Graphics.FromImage(surface.Bitmap))
            {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Size z = DeskWidgets.Logical(Item.Size);
                if (lit)
                    using (GraphicsPath p = Layered.RoundedRect(new RectangleF(2, 2, z.Width - 4, z.Height - 4), DeskArt.Radius - 2))
                    using (var wash = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
                    using (var rim = new Pen(Color.FromArgb(230, 255, 255, 255), 3)) { g.FillPath(wash, p); g.DrawPath(rim, p); }
                if (!DeskEditMode.On) return;
                if (Item.Cards != null) // vertical page dots
                    for (int i = 0; i < Item.Cards.Count; i++)
                        using (var b = new SolidBrush(Color.FromArgb(i == Item.Front ? 240 : 100, 255, 255, 255))) g.FillEllipse(b, z.Width - 9, z.Height / 2f - Item.Cards.Count * 4.5f + i * 9, 5, 5);
                using (var b = new SolidBrush(Color.FromArgb(240, 142, 142, 147))) g.FillEllipse(b, 3, 3, 24, 24); // minus.circle.fill
                using (var p = new Pen(Color.White, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, 9.5f, 15, 20.5f, 15);
            }
        }

        // a tap while editing: the badge removes, a stack opens its editor
        void EditTap(PointF at)
        {
            if (at.X <= 32 && at.Y <= 32)
            {
                if (Item.Cards != null) DeskWidgets.EditStack(this, list => list.RemoveAt(Math.Max(0, Math.Min(list.Count - 1, Item.Front))));
                else DeskWidgets.Remove(this);
            }
            else if (Item.Cards != null) { DeskEditMode.Leave(); DeskStackEdit.Open(this); }
        }

        // ---------- Smart Rotate and Widget Suggestions (both local) ----------

        int rotated = Environment.TickCount;
        public void SmartAgain() { band = -1; rotated = Environment.TickCount; SmartTurn(); }
    }
}
