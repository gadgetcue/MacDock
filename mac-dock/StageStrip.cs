// Stage Manager's card strip on the left edge, and the pictures that fly between a card and the stage.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Windows.UI.Composition;

namespace MacDock
{
    sealed class StageStrip : Form
    {
        public event Action<StageManager.Group, Rectangle> Picked;

        static float scale;
        static float S { get { if (scale == 0) using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f; return scale; } }
        public static int WidthFor() { return (int)(184 * S); }

        List<StageManager.Group> cards = new List<StageManager.Group>();
        readonly List<Rectangle> slots = new List<Rectangle>(); // strip coordinates
        readonly VsyncDriver driver;
        readonly Font font = Typography.Caption(); // shared: never disposed
        readonly GenieGpu gpu; // null where the graphics card can't do it: windows then change places without a flight
        readonly System.Windows.Forms.Timer landing = new System.Windows.Forms.Timer { Interval = FlightMs + 130 };
        sealed class Motion { public float Y, Alpha, Hover; }
        readonly Dictionary<StageManager.Group, Motion> motions = new Dictionary<StageManager.Group, Motion>();
        bool moving;
        float step = 0.016f;
        Surface surface;
        int hover = -1;
        float shown;          // 0 off the left edge, 1 fully in
        bool want, dirty = true, peeking;
        int lastX = int.MinValue;
        DateTime lastStep = DateTime.UtcNow;

        public StageStrip()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
            Rectangle w = Screen.PrimaryScreen.WorkingArea;
            Bounds = new Rectangle(w.X, w.Y, WidthFor(), w.Height);
            CreateHandle();
            driver = new VsyncDriver(this, Step);
            gpu = GenieGpu.Create(Screen.PrimaryScreen.Bounds);
            landing.Tick += (s, e) => { landing.Stop(); try { if (gpu != null) gpu.EndGlide(); } catch (Exception ex) { Program.Log(ex); } };
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x8; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public void Invalid() { dirty = true; driver.Wake(); }

        // Called ten times a second with the cards to show and the frames of the windows on stage.
        public void Update(List<StageManager.Group> list, List<Rectangle> onStage)
        {
            if (!list.SequenceEqual(cards)) { cards = list; hover = -1; dirty = true; }
            Rectangle w = Screen.PrimaryScreen.WorkingArea;
            if (w.Height != Height || w.Y != Top) { Bounds = new Rectangle(w.X, w.Y, WidthFor(), w.Height); dirty = true; }
            Point p = Cursor.Position;
            // Out of the way of a window that covers it (or with recent apps off) until the pointer touches the left edge.
            bool covered = !StageManager.ShowRecents || onStage.Any(r => r.Left < w.X + WidthFor() - (int)(24 * S));
            bool inside = p.X < w.X + WidthFor() && p.Y >= w.Y && p.Y < w.Bottom;
            if (p.X <= w.X + 1 && inside) peeking = true;
            if (!inside) peeking = false;
            bool now = !Fullscreen.Active && cards.Count > 0 && (!covered || peeking);
            if (now != want) { want = now; dirty = true; }
            if (Fullscreen.Active) { shown = 0; if (Visible) Hide(); return; }
            if (want && !Visible) { Show(); dirty = true; }
            if (dirty || moving || Math.Abs(shown - (want ? 1 : 0)) > 0.001f) { lastStep = DateTime.UtcNow; driver.Wake(); }
        }

        void Step()
        {
            if (IsDisposed) return;
            DateTime t = DateTime.UtcNow;
            float dt = (float)Math.Min(0.05, Math.Max(0.001, (t - lastStep).TotalSeconds)); lastStep = t;
            float goal = want ? 1 : 0;
            shown += (goal - shown) * (1 - (float)Math.Exp(-dt * 16));
            if (Math.Abs(goal - shown) < 0.004f) shown = goal;
            step = dt;
            bool drawn = dirty || moving;
            if (drawn) Render();
            if (surface != null)
            {
                int x = Screen.PrimaryScreen.WorkingArea.X - (int)Math.Round((1 - shown) * Width);
                if (x != lastX || drawn) surface.Present(Handle, x, Top, (byte)(255 * shown));
                lastX = x;
            }
            dirty = false;
            if (shown == goal && !moving) { if (shown == 0 && Visible) { Hide(); lastX = int.MinValue; } driver.Sleep(); }
        }

        void Render()
        {
            if (surface == null || surface.Width != Width || surface.Height != Height)
            {
                if (surface != null) surface.Dispose();
                surface = new Surface(Width, Height);
            }
            slots.Clear();
            int cw = (int)(150 * S), ch = (int)(104 * S), gap = (int)(22 * S);
            int total = cards.Count * ch + Math.Max(0, cards.Count - 1) * gap;
            int y = Math.Max((int)(8 * S), (Height - total) / 2);
            var shapes = new List<GlassShape>();
            moving = false;
            foreach (var gone in motions.Keys.Where(k => !cards.Contains(k)).ToList()) motions.Remove(gone);
            using (Graphics g = surface.Begin())
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < cards.Count; i++, y += ch + gap)
                {
                    var slot = new Rectangle((int)(16 * S), y, cw, ch);
                    slots.Add(slot);
                    StageManager.Group c = cards[i];
                    if (c.Card == null) c.Card = DrawCard(c, cw, ch);
                    Motion m;
                    if (!motions.TryGetValue(c, out m)) motions[c] = m = new Motion { Y = y };
                    bool waiting = unchecked(Environment.TickCount - c.HiddenUntil) < 0;
                    float hot = i == hover ? 1 : 0;
                    m.Y = Near(m.Y, y, 1 - (float)Math.Exp(-step * 14), 0.5f);
                    m.Alpha = waiting ? 0 : Near(m.Alpha, 1, 1 - (float)Math.Exp(-step * 18), 0.01f);
                    m.Hover = Near(m.Hover, hot, 1 - (float)Math.Exp(-step * 20), 0.01f);
                    if (waiting || m.Y != y || m.Alpha != 1 || m.Hover != hot) moving = true;
                    var r = new RectangleF(slot.X - 6 * S * m.Hover, m.Y - 4 * S * m.Hover, cw + 12 * S * m.Hover, ch + 8 * S * m.Hover);
                    if (m.Alpha >= 1) g.DrawImage(c.Card, r);
                    else if (m.Alpha > 0)
                        using (var fade = new ImageAttributes())
                        {
                            fade.SetColorMatrix(new ColorMatrix { Matrix33 = m.Alpha });
                            g.DrawImage(c.Card, new[] { new PointF(r.Left, r.Top), new PointF(r.Right, r.Top), new PointF(r.Left, r.Bottom) }, new RectangleF(0, 0, c.Card.Width, c.Card.Height), GraphicsUnit.Pixel, fade);
                        }
                }
                if (hover >= 0 && hover < cards.Count)
                {
                    string name = Typography.Safe(cards[hover].Name ?? "");
                    Font f = Typography.FontFor(font, name);
                    float w = Math.Min(Width - 12 * S, g.MeasureString(name, f, 4000).Width + 16 * S), h = 22 * S;
                    var pill = new RectangleF((int)(16 * S), slots[hover].Bottom + 1, w, h);
                    using (GraphicsPath path = Layered.RoundedRect(pill, h / 2))
                    using (var b = new SolidBrush(Color.FromArgb(LiveBlur.On ? 90 : 215, 28, 28, 32))) g.FillPath(b, path);
                    shapes.Add(new GlassShape(pill, h / 2));
                    using (var b = new SolidBrush(Color.White))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawStringAA(name, f, b, pill, sf);
                }
            }
            LiveBlur.Set(this, shapes.ToArray());
        }

        static float Near(float now, float goal, float k, float snap) { now += (goal - now) * k; return Math.Abs(goal - now) < snap ? goal : now; }

        // Up to three of the group's windows stacked, each turned slightly away from the viewer, with the app's icon.
        static Bitmap DrawCard(StageManager.Group c, int w, int h)
        {
            var card = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(card))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                int n = Math.Min(3, c.Windows.Count);
                float step = 7 * S;
                for (int i = n - 1; i >= 0; i--)
                {
                    Bitmap shot;
                    lock (StageManager.Shots)
                    {
                        StageManager.Shots.TryGetValue(c.Windows[i], out shot);
                        var box = new RectangleF(i * step, (n - 1 - i) * step, w - (n - 1) * step - 6 * S, h - (n - 1) * step - 8 * S);
                        Tilted(g, shot, box);
                    }
                }
                if (c.Icon != null) { int s = (int)(34 * S); g.DrawImage(c.Icon, new Rectangle(0, h - s, s, s)); }
            }
            return card;
        }

        static void Tilted(Graphics g, Bitmap shot, RectangleF box)
        {
            if (shot != null)
            {
                float fit = Math.Min(box.Width / shot.Width, box.Height / shot.Height);
                var f = new SizeF(shot.Width * fit, shot.Height * fit);
                box = new RectangleF(box.X + (box.Width - f.Width) / 2, box.Y + (box.Height - f.Height) / 2, f.Width, f.Height);
            }
            float drop = box.Height * 0.07f; // the far (right) edge is shorter
            var quad = new[] { new PointF(box.Left, box.Top), new PointF(box.Right, box.Top + drop), new PointF(box.Right, box.Bottom - drop), new PointF(box.Left, box.Bottom) };
            for (int k = 3; k >= 1; k--) // soft shadow
                using (var p = new Pen(Color.FromArgb(14 * (4 - k), 0, 0, 0), k * 2.5f * S) { LineJoin = LineJoin.Round })
                    g.DrawPolygon(p, quad.Select(q => new PointF(q.X, q.Y + 2 * S)).ToArray());
            if (shot == null) { using (var b = new SolidBrush(Color.FromArgb(220, 60, 60, 66))) g.FillPolygon(b, quad); }
            else
            {
                // The picture in narrow columns, each a little shorter than the one before: perspective without a 3D pipeline.
                const int cols = 48;
                for (int i = 0; i < cols; i++)
                {
                    float a = i / (float)cols, x = box.Left + box.Width * a, wd = box.Width / cols;
                    float d = drop * a;
                    g.DrawImage(shot, new RectangleF(x, box.Top + d, wd + 0.6f, box.Height - 2 * d), new RectangleF(shot.Width * a, 0, shot.Width / (float)cols, shot.Height), GraphicsUnit.Pixel);
                }
            }
            using (var p = new Pen(Color.FromArgb(70, 255, 255, 255), Math.Max(1f, S))) g.DrawPolygon(p, quad);
        }

        int Hit(Point p) { for (int i = 0; i < slots.Count; i++) if (slots[i].Contains(p)) return i; return -1; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalid(); }
        }
        protected override void OnMouseLeave(EventArgs e) { if (hover != -1) { hover = -1; Invalid(); } }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (e.Button != MouseButtons.Left || h < 0 || h >= cards.Count || Picked == null) return;
            Rectangle r = slots[h]; r.Offset(Left, Top);
            peeking = false;
            try { Picked(cards[h], r); } catch (Exception ex) { Program.Log(ex); }
        }

        public const int FlightMs = 420;
        public bool CanFly { get { return gpu != null; } }

        public void FlyIn(Bitmap shot, Rectangle from, Rectangle to) { Fly(0, shot, from, to, false); }

        public void FlyOut(Bitmap shot, Rectangle from, int cardCount)
        {
            int cw = (int)(150 * S), ch = (int)(104 * S), gap = (int)(22 * S);
            int total = cardCount * ch + Math.Max(0, cardCount - 1) * gap;
            // the newest card is the top one; the picture keeps its shape inside it
            var slot = new Rectangle(Screen.PrimaryScreen.WorkingArea.X + (int)(16 * S), Top + Math.Max((int)(8 * S), (Height - total) / 2), cw, ch);
            float fit = Math.Min((float)slot.Width / from.Width, (float)slot.Height / from.Height);
            var size = new Size(Math.Max(1, (int)(from.Width * fit)), Math.Max(1, (int)(from.Height * fit)));
            Fly(1, shot, from, new Rectangle(slot.X + (slot.Width - size.Width) / 2, slot.Y + (slot.Height - size.Height) / 2, size.Width, size.Height), true);
        }

        void Fly(int which, Bitmap shot, Rectangle from, Rectangle to, bool fadeOut)
        {
            if (gpu == null || from.Width < 1 || from.Height < 1 || to.Width < 1 || to.Height < 1) return;
            try
            {
                gpu.Glide(which, shot, Screen.PrimaryScreen.Bounds, from, to, FlightMs, fadeOut);
                landing.Stop(); landing.Start();
            }
            catch (Exception ex) { Program.Log(ex); gpu.EndGlide(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                LiveBlur.Set(this, new GlassShape[0]);
                driver.Dispose(); landing.Dispose(); if (gpu != null) gpu.Dispose();
                if (surface != null) { surface.Dispose(); surface = null; }
            }
            base.Dispose(disposing);
        }
    }
}

namespace MacDock
{
    // Up to two window pictures gliding at once, moved by the compositor at the display's refresh rate (see GenieGpu.cs).
    sealed partial class GenieGpu
    {
        readonly CompositionDrawingSurface[] glides = new CompositionDrawingSurface[2];

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Glide(int which, Bitmap shot, Rectangle bounds, Rectangle from, Rectangle to, double ms, bool fadeOut)
        {
            if (bounds != screen)
            {
                screen = bounds;
                Native.SetWindowPos(window.Handle, IntPtr.Zero, screen.Left, screen.Top, screen.Width, screen.Height, 0x0010 | 0x0004);
            }
            flight++;
            Grow(2);
            if (!root.IsVisible) foreach (Strip x in strips) x.Visual.IsVisible = false;
            BitmapData data = shot.LockBits(new Rectangle(0, 0, shot.Width, shot.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            CompositionDrawingSurface was = glides[which];
            try { picture = null; Upload(data.Scan0, shot.Width, shot.Height); glides[which] = picture; }
            finally { picture = null; kept = null; shot.UnlockBits(data); }
            Strip s = strips[which];
            s.Visual.TransformMatrix = Matrix4x4.Identity;
            s.Brush.Stretch = CompositionStretch.Fill;
            s.Brush.TransformMatrix = Matrix3x2.Identity;
            s.Brush.Surface = glides[which];
            if (was != null) was.Dispose();
            var shadow = compositor.CreateDropShadow();
            shadow.BlurRadius = 40; shadow.Opacity = 0.35f; shadow.Offset = new Vector3(0, 12, 0);
            s.Visual.Shadow = shadow;
            s.Visual.Size = new Vector2(to.Width, to.Height);
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.3f, 0.05f), new Vector2(0.15f, 1.0f));
            var offset = compositor.CreateVector3KeyFrameAnimation();
            var scale = compositor.CreateVector3KeyFrameAnimation();
            var fade = compositor.CreateScalarKeyFrameAnimation();
            var a = new Vector3(from.Left - screen.Left, from.Top - screen.Top, 0);
            var grow = new Vector3((float)from.Width / to.Width, (float)from.Height / to.Height, 1);
            s.Visual.Offset = a; s.Visual.Scale = grow; s.Visual.Opacity = 1;
            offset.InsertKeyFrame(0, a);
            offset.InsertKeyFrame(1, new Vector3(to.Left - screen.Left, to.Top - screen.Top, 0), ease);
            scale.InsertKeyFrame(0, grow);
            scale.InsertKeyFrame(1, Vector3.One, ease);
            fade.InsertKeyFrame(0, 1);
            fade.InsertKeyFrame(0.7f, 1);
            fade.InsertKeyFrame(1, fadeOut ? 0 : 1);
            offset.Duration = scale.Duration = fade.Duration = TimeSpan.FromMilliseconds(ms);
            s.Visual.IsVisible = true;
            s.Visual.StartAnimation("Offset", offset);
            s.Visual.StartAnimation("Scale", scale);
            s.Visual.StartAnimation("Opacity", fade);
            root.IsVisible = true;
            Native.SetWindowPos(window.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0010 | 0x0002 | 0x0001);
            Cloak(false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void EndGlide()
        {
            if (compositor == null) return;
            Cloak(true);
            root.IsVisible = false;
            for (int i = 0; i < glides.Length && i < strips.Count; i++)
            {
                Strip s = strips[i];
                s.Visual.StopAnimation("Offset"); s.Visual.StopAnimation("Scale"); s.Visual.StopAnimation("Opacity");
                s.Brush.Surface = null; s.Visual.Shadow = null; s.Visual.IsVisible = false;
                if (glides[i] != null) { glides[i].Dispose(); glides[i] = null; }
            }
        }
    }
}
