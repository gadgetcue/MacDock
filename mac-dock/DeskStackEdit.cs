// "Edit Stack", as on iOS: the desktop dims and blurs, the stack grows into a glass panel with its widgets as a
// vertical, looping list of cards (the focused one in the middle, neighbours peeking), "−" on a card removes it,
// "+" opens the widget gallery, hold and drag a card to reorder, and two round switches sit underneath.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    static partial class DeskWidgets
    {
        // Changes what a stack holds; the tile crosses over to its new face. One card left makes it an ordinary widget.
        public static void EditStack(DeskWindow w, Action<List<DeskItem>> change)
        {
            DeskItem h = w.Item;
            if (h.Cards == null) return;
            DeskItem front = h.Cards[Math.Max(0, Math.Min(h.Cards.Count - 1, h.Front))];
            w.Crossfade(() =>
            {
                change(h.Cards);
                if (h.Cards.Count == 1)
                {
                    DeskItem last = h.Cards[0];
                    h.Id = last.Id; h.Type = last.Type; h.Data = last.Data; h.Cards = null; h.Smart = h.Suggest = false; h.Front = 0;
                }
                else { int at = h.Cards.IndexOf(front); h.Front = at >= 0 ? at : Math.Max(0, Math.Min(h.Cards.Count - 1, h.Front)); }
            });
            Save();
        }

        public static DeskItem NewCard(DeskItem host, string type)
        {
            return new DeskItem { Id = Guid.NewGuid().ToString("N").Substring(0, 8), Type = type, Size = host.Size, Screen = host.Screen, Monitor = host.Monitor };
        }
    }

    sealed partial class DeskWindow
    {
        System.Windows.Forms.Timer hold;

        // Holding a stack still opens its menu.
        void HoldStart()
        {
            HoldEnd();
            if (DeskEditMode.On || Item.Cards == null) return;
            hold = new System.Windows.Forms.Timer { Interval = 550 };
            hold.Tick += (s, e) =>
            {
                HoldEnd();
                if (!pressed || dragged || IsDisposed) return;
                pressed = false; Capture = false;
                Menu(Cursor.Position);
            };
            hold.Start();
        }

        void HoldEnd() { if (hold != null) { hold.Dispose(); hold = null; } }

        public void Crossfade(Action change)
        {
            EndPaging(); EndFade();
            Bitmap was = new Bitmap(surface.Bitmap);
            change();
            Render();
            if (Motion.Reduced) { was.Dispose(); Push(); return; }
            under = was; cross = 0; clock.Reset(); frames.Start();
        }
    }

    // The dimmed, blurred desktop behind the editor.
    sealed class DeskDim : Form
    {
        readonly Surface surface;
        public event Action Pressed;
        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } }

        public DeskDim(Rectangle screen)
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; TopMost = true; Text = "";
            Bounds = screen;
            surface = Picture(screen.Size);
        }

        // the screen-sized shade is drawn once and kept: making it costs more than a refresh
        static Surface kept;
        static Surface Picture(Size size)
        {
            if (kept != null && kept.Width == size.Width && kept.Height == size.Height) return kept;
            if (kept != null) kept.Dispose();
            kept = new Surface(size.Width, size.Height);
            using (Graphics g = kept.Begin()) g.Clear(Color.FromArgb(105, 0, 0, 0));
            return kept;
        }

        public static void Warm() { Picture(Screen.PrimaryScreen.Bounds.Size); }

        public double Shade;
        bool drawn;
        // the picture is sent once; fading only changes the window's opacity
        public void Fade(double t)
        {
            byte a = (byte)Math.Max(1, Math.Min(255, (int)(255 * t)));
            if (!Visible) { Show(); LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, Width, Height), 0)); }
            if (drawn && Surface.Fade(Handle, a)) { LiveBlur.Presented(Handle, a); return; }
            surface.Present(Handle, Left, Top, a); drawn = true;
        }

        protected override void OnMouseDown(MouseEventArgs e) { if (Pressed != null) Pressed(); }
        protected override void OnPaintBackground(PaintEventArgs e) { }
    }

    sealed partial class DeskStackEdit : Form
    {
        const int W = 520, Panel = 620, H = 756, Middle = 330;
        const double OpenMs = 320, CloseMs = 260;
        static DeskStackEdit open;

        public static void Open(DeskWindow host)
        {
            Shut();
            if (host == null || host.IsDisposed || host.Item.Cards == null) return;
            DeskExpand.Shut();
            try { open = new DeskStackEdit(host); open.Begin(); }
            catch (Exception e) { Program.Log("Stack editor: " + e); if (open != null) open.Dispose(); open = null; }
        }

        public static void Shut() { if (open != null && !open.IsDisposed) open.Dismiss(); }
        public static Rectangle Area { get { return open == null ? Rectangle.Empty : open.Bounds; } }
        public static void SavePicture(string path) { if (open != null && open.surface != null) open.surface.Bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png); }

        readonly DeskWindow host;
        readonly float scale;
        readonly Surface surface;
        readonly DeskDim dim;
        readonly FrameTimer frames;
        readonly FrameClock clock = new FrameClock();
        readonly System.Windows.Forms.Timer press = new System.Windows.Forms.Timer { Interval = 380 };
        readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
        readonly Dictionary<DeskItem, Surface> faces = new Dictionary<DeskItem, Surface>();
        readonly Dictionary<string, Surface> thumbs = new Dictionary<string, Surface>(); // scaled once to their size
        double shown, target, gallery, galleryTo; bool closing;
        Spring pos, grow = new Spring(1), page = new Spring(0);
        DeskItem fresh, held;             // just added; picked up to be moved
        bool down, dragging; PointF from; double fromPos; float heldY, scroll, scrollTo, scrollMax;
        readonly Surface layer;            // the panel's content and the switches, faded over the glass
        FanGpu gpu;
        double content, chips;             // how far they are in
        bool landed, leaving;

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80; return cp; } }

        DeskStackEdit(DeskWindow owner)
        {
            host = owner;
            Screen s = DeskWidgets.ScreenOf(owner.Item);
            Rectangle a = s.WorkingArea;
            scale = Math.Min(Dpi.Of(s), Math.Min((a.Width - 16f) / W, (a.Height - 16f) / H));
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; TopMost = true; KeyPreview = true; Text = "";
            int w = (int)(W * scale), h = (int)(H * scale);
            Bounds = new Rectangle(a.Left + (a.Width - w) / 2, a.Top + (a.Height - h) / 2, w, h);
            surface = new Surface(w, h); layer = new Surface(w, h);
            dim = new DeskDim(s.Bounds);
            dim.Pressed += () => Safe(Dismiss);
            target = owner.Item.Front; pos = new Spring(target);
            frames = new FrameTimer(this);
            frames.Tick += (o, e) => Safe(Frame);
            press.Tick += (o, e) => Safe(PickUp);
        }

        // Nothing here may ever take the dock down: a fault is logged and the editor goes away.
        void Safe(Action work)
        {
            try { work(); }
            catch (Exception e) { Program.Log("Stack editor: " + e); Gone(); }
        }

        void Later(int ms, Action work)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (o, e) => { t.Dispose(); if (!IsDisposed) Safe(work); };
            t.Start();
        }

        // Never closed from inside one of its own callbacks.
        void Gone()
        {
            closing = true;
            if (open == this) open = null;
            press.Stop(); frames.Stop();
            DeskGlide.Hold(this, true);
            if (IsHandleCreated) BeginInvoke((Action)Close);
        }

        Rectangle PanelOnScreen { get { return new Rectangle(Left, Top, (int)(W * scale), (int)(Panel * scale)); } }

        // the panel's bare glass, as the motion carries it
        Bitmap Plate() { return surface.Bitmap.Clone(new Rectangle(0, 0, (int)(W * scale), (int)(Panel * scale)), System.Drawing.Imaging.PixelFormat.Format32bppPArgb); }

        bool Glide(bool back)
        {
            if (Motion.Reduced || host.IsDisposed) return false;
            gpu = FanGpu.Take();
            if (gpu == null) return false;
            using (Bitmap plate = Plate())
                DeskGlide.Run(gpu, host.Bounds, host.Picture, DeskArt.Radius * host.Zoom, PanelOnScreen, plate, DeskArt.PanelRadius * scale, back, back ? CloseMs : OpenMs);
            return true;
        }

        void Drop() { if (gpu != null) { gpu.Release(); gpu = null; } }

        void Begin()
        {
            dim.Fade(0.01);                 // the desktop starts to dim and blur first
            content = 1; chips = 1; Render(); // panel, cards and switches drawn once; nothing is redrawn after landing
            IntPtr made = Handle;           // the window must exist to be held
            DeskGlide.Hold(this, true);     // drawn in full, off screen, while the motion runs
            Show();
            Blur(); surface.Present(Handle, Left, Top);
            clock.Reset(); frames.Start();
            Program.Log("Stack editor " + host.Item.Id + " at " + Bounds);
            DeckBuild();
            if (!Glide(false)) { Arrive(); return; }
            FanGpu first = gpu;
            Later(DeskGlide.Lead, () => { if (!closing && gpu == first) DeskGlide.Swap(first, true, host); });
            Later(DeskGlide.Start + (int)OpenMs + 16, Arrive);
        }

        void Arrive()
        {
            if (closing) return;
            if (gpu != null) DeskGlide.Swap(gpu, false, this); else { content = 1; Compose(); surface.Present(Handle, Left, Top); DeskGlide.Hold(this, false); DeskGlide.Hold(host, true); }
            landed = true;
            FanGpu shownBy = gpu;
            Later(50, () => { if (gpu == shownBy) Drop(); }); // a close that has already begun has its own
            Activate(); Native.SetForegroundWindow(Handle);
            DeckStart();
            Wake();
        }

        void Dismiss()
        {
            if (closing) return;
            closing = true; held = null; press.Stop();
            if (open == this) open = null;
            clock.Reset(); frames.Start();
        }

        // the content has faded: back into the stack, faster than it came
        void Leave()
        {
            leaving = true;
            if (!landed || host.IsDisposed) { Gone(); return; }
            host.Refresh(true);
            bool hadDeck = deckOn; deckOn = false;
            content = 1; chips = 0; Render(); surface.Present(Handle, Left, Top);
            if (hadDeck) DeskGlide.Settle();
            DeckStop();
            Drop();
            if (!Glide(true)) { Gone(); return; }
            FanGpu g = gpu;
            Later(DeskGlide.Lead, () => { if (gpu == g) DeskGlide.Swap(g, true, this); });
            Later(DeskGlide.Start + (int)CloseMs + 16, () => { if (gpu == g) DeskGlide.Swap(g, false, host); Later(50, Gone); });
        }

        List<DeskItem> Cards { get { return host.IsDisposed ? null : host.Item.Cards; } }

        static double Rubber(double at, int n) { double last = n - 1, over = at < 0 ? -at : at > last ? at - last : 0; if (over <= 0) return at; double give = 0.45 * (1 - 1 / (over * 1.6 + 1)); return at < 0 ? -give : last + give; }
        double Clamped(double at) { return Cards == null ? 0 : Math.Max(0, Math.Min(Cards.Count - 1, at)); }

        void Frame()
        {
            double dt = clock.Next();
            PopAnim.Touch();
            if (!closing && Cards == null) Dismiss();
            // a snap with nothing else changing is handed to the compositor whole: this thread draws nothing for it
            if (deckOn && landed && !closing && !down && !dirty && held == null && galleryTo <= 0 && Math.Abs(page.Value) < 0.002 && Math.Abs(grow.Value - 1) < 0.002 && chips >= 1 && dim.Shade >= 1
                && (Flying || Math.Abs(pos.Value - target) >= 0.002))
            {
                if (!Flying || flightTo != target) Fly(target);
                else if (flight.Elapsed.TotalSeconds >= FlightSeconds) { Halt(); settleOwed = true; }
                return;
            }
            if (Flying) Halt();
            if (!dragging) pos.Step(target, IslandTheme.PageSpring, 0.86, dt);
            grow.Step(1, 14, 0.72, dt);
            page.Step(galleryTo, IslandTheme.PageSpring, 0.9, dt);
            if (wheeling && galleryTo > 0 && !down) { wheeling = galleryKin.Step(dt); scroll = scrollTo = (float)galleryKin.Value; }
            else { wheeling = false; scroll += (scrollTo - scroll) * (float)Math.Min(1, dt * 16); }
            if (closing)
            {
                if (!leaving) Leave();
                dim.Shade = Math.Max(0, dim.Shade - dt / (CloseMs / 1000)); dim.Fade(dim.Shade);
                return;
            }
            if (dim.Shade < 1) dim.Fade(dim.Shade = Math.Min(1, dim.Shade + dt / 0.16));
            if (!landed) return;
            bool moving = down || Math.Abs(pos.Value - target) >= 0.002 || Math.Abs(pos.Velocity) >= 0.02 || Math.Abs(grow.Value - 1) >= 0.002
                || Math.Abs(page.Value - galleryTo) >= 0.002 || Math.Abs(scroll - scrollTo) >= 0.3 || wheeling;
            bool fading = chips < 1;
            chips = Math.Min(1, chips + dt / 0.14);
            if (deckOn && moving && !dirty && Math.Abs(page.Value - galleryTo) < 0.002 && galleryTo <= 0) { PlaceDeck(); settleOwed = true; }
            else if (moving || dirty || settleOwed) { dirty = false; settleOwed = false; if (deckOn) { SyncDeck(); PlaceDeck(); } Render(); surface.Present(Handle, Left, Top); }
            else if (fading) { Compose(); surface.Present(Handle, Left, Top); }
            else if (dim.Shade >= 1) frames.Stop();
            Pace(moving);
        }

        void Blur() { LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, W * scale, Panel * scale), DeskArt.PanelRadius * scale)); }

        // frame times while the list moves, for the log
        readonly System.Diagnostics.Stopwatch gap = new System.Diagnostics.Stopwatch();
        int paced; double paceSum, paceMax;
        void Pace(bool moving)
        {
            if (moving)
            {
                if (gap.IsRunning) { double ms = gap.Elapsed.TotalMilliseconds; paced++; paceSum += ms; paceMax = Math.Max(paceMax, ms); }
                gap.Restart();
                return;
            }
            gap.Reset();
            if (paced > 5) Program.Log(string.Format("Stack editor frames: {0}, interval avg {1:0.0} ms max {2:0.0} ms", paced, paceSum / paced, paceMax));
            paced = 0; paceSum = paceMax = 0;
        }

        bool dirty, settleOwed;
        void Wake() { if (!closing) { dirty = true; clock.Reset(); frames.Start(); Frame(); } }

        static string Name(string type) { string[] t = Array.Find(DeskArt.Types, x => x[0] == type); return t == null ? type : t[1]; }
        void Hit(RectangleF r, Action a) { hits.Add(new KeyValuePair<RectangleF, Action>(r, a)); }

        Surface Face(DeskItem c)
        {
            Surface s;
            if (faces.TryGetValue(c, out s)) return s;
            SizeF z = CardSize();
            faces[c] = s = new Surface(Math.Max(1, (int)Math.Round(z.Width * scale)), Math.Max(1, (int)Math.Round(z.Height * scale)));
            using (Bitmap b = host.Preview(c, s.Width, s.Height)) // at exactly these pixels, never enlarged
            using (Graphics g = s.Begin()) { g.CompositingMode = CompositingMode.SourceCopy; g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.Half; g.DrawImage(b, new Rectangle(0, 0, s.Width, s.Height), 0, 0, b.Width, b.Height, GraphicsUnit.Pixel); }
            return s;
        }

        // the card's size in the list: the widget's shape, as large as fits
        SizeF CardSize() { Size z = DeskWidgets.Logical(host.Item.Size); float k = Math.Min(404f / z.Width, 360f / z.Height); return new SizeF(z.Width * k, z.Height * k); }
        float Step() { return CardSize().Height + 52; }

        static void Round(Graphics g, RectangleF r, float radius, Color c) { using (GraphicsPath p = Layered.RoundedRect(r, radius)) using (var b = new SolidBrush(c)) g.FillPath(b, p); }

        void Render()
        {
            hits.Clear();
            var cards = Cards;
            using (Graphics g = layer.Begin())
            {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                var panel = new RectangleF(0, 0, W, Panel);
                if (cards != null)
                {
                var state = g.Save();
                g.SetClip(new RectangleF(2, 66, W - 4, Panel - 74), CombineMode.Intersect);
                float away = (float)Math.Max(0, Math.Min(1, page.Value));
                if (away < 0.98f) List(g, cards, -away * W);
                if (away > 0.02f) Gallery(g, (1 - away) * W);
                g.Restore(state);
                Bar(g);
                Switches(g);
                }
            }
            Compose();
        }

        // the glass, with the drawn content and switches over it
        void Compose()
        {
            using (Graphics g = surface.Begin())
            {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var panel = new RectangleF(0, 0, W, Panel);
                using (GraphicsPath p = Layered.RoundedRect(panel, DeskArt.PanelRadius)) DeskArt.Glass(g, p, panel, false, true);
                DeskArt.Rim(g, panel, DeskArt.PanelRadius);
            }
            int split = (int)(Panel * scale);
            if (content > 0) surface.BlendScaled(layer, new Rectangle(0, 0, Width, Height), new Rectangle(0, 0, Width, split), (byte)(255 * content));
            if (chips > 0) surface.BlendScaled(layer, new Rectangle(0, 0, Width, Height), new Rectangle(0, split, Width, Height - split), (byte)(255 * chips));
        }

        void Bar(Graphics g)
        {
            Color quiet = Color.FromArgb(48, 255, 255, 255);
            var plus = new RectangleF(20, 18, 36, 36);
            Round(g, plus, 18, quiet);
            using (var p = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (galleryTo > 0) g.DrawLines(p, new[] { new PointF(40, 28), new PointF(33, 36), new PointF(40, 44) }); // chevron.left
                else { g.DrawLine(p, 30, 36, 46, 36); g.DrawLine(p, 38, 28, 38, 44); }
            }
            Hit(plus, () => { galleryTo = galleryTo > 0 ? 0 : 1; scroll = scrollTo = 0; wheeling = false; });
            var done = new RectangleF(W - 110, 18, 90, 36);
            Round(g, done, 18, quiet);
            WxArt.Text(g, "Done", 14, true, Color.White, done.X + 17, done.Y, 46, done.Height);
            using (var p = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) // checkmark
                g.DrawLines(p, new[] { new PointF(done.Right - 29, 36), new PointF(done.Right - 24, 41), new PointF(done.Right - 16, 31) });
            Hit(done, Dismiss);
            if (galleryTo > 0) WxArt.Text(g, "Add Widget", 16, true, DeskArt.Ink, W / 2 - 48, 18, 120, 36);
        }

        void List(Graphics g, List<DeskItem> cards, float dx)
        {
            int n = cards.Count;
            SizeF size = CardSize();
            float step = Step();
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            foreach (int i in Enumerable.Range(0, n).OrderBy(i => cards[i] == held ? 1 : 0))
            {
                DeskItem c = cards[i];
                double d = i - pos.Value;
                if (Math.Abs(d) > 1.6 && c != held) continue;
                float near = (float)Math.Min(1, Math.Abs(d)), k = 1 - 0.12f * near, alpha = 1 - 0.45f * near;
                float cy = Middle + (float)d * step;
                if (c == held) { cy = heldY; k = 1.05f; alpha = 1; }
                if (c == fresh) { float u = (float)Math.Max(0, grow.Value); k *= 0.4f + 0.6f * u; alpha *= Math.Min(1, u); }
                var r = new RectangleF(dx + W / 2 - size.Width * k / 2, cy - size.Height * k / 2 - 10, size.Width * k, size.Height * k);
                if (!deckOn)
                {
                g.Flush(FlushIntention.Sync);
                Surface face = Face(c);
                int clipTop = (int)(66 * scale);
                int fw = (int)Math.Round(face.Width * k), fh = (int)Math.Round(face.Height * k);
                layer.BlendScaled(face, new Rectangle((int)Math.Round((r.X + r.Width / 2) * scale - fw / 2f), (int)Math.Round((r.Y + r.Height / 2) * scale - fh / 2f), fw, fh), new Rectangle(0, clipTop, layer.Width, (int)((Panel - 8) * scale) - clipTop), (byte)(255 * Math.Max(0, Math.Min(1, alpha))));
                }
                if (!deckOn) WxArt.Text(g, Name(c.Type), 12.5f, false, Color.FromArgb((int)(220 * alpha), 255, 255, 255), r.X, r.Bottom + 4, r.Width, 18, StringAlignment.Center);
                if (near < 0.5f || c == held)
                {
                    float bx = r.X + 4, by = r.Y + 4; // minus.circle.fill
                    if (!deckOn)
                    {
                    using (var b = new SolidBrush(Color.FromArgb(235, 120, 120, 128))) g.FillEllipse(b, bx - 13, by - 13, 26, 26);
                    using (var p = new Pen(Color.White, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, bx - 6, by, bx + 6, by);
                    }
                    DeskItem gone = c;
                    Hit(new RectangleF(bx - 16, by - 16, 32, 32), () => { DeskWidgets.EditStack(host, list => list.Remove(gone)); if (Cards != null) target = Clamped(Math.Round(pos.Value)); });
                }
            }
            int at = (int)Clamped(Math.Round(pos.Value));
            float top = Middle - (n - 1) * 6;
            for (int i = 0; i < n && !deckOn; i++)
                using (var b = new SolidBrush(Color.FromArgb(i == at ? 245 : 90, 255, 255, 255)))
                    g.FillEllipse(b, dx + W - 18 - (i == at ? 0.5f : 0), top + i * 12 - (i == at ? 0.5f : 0), i == at ? 7 : 6, i == at ? 7 : 6);
        }

        static readonly string[][] groups =
        {
            new[] { "Time", "clock", "digital", "worldclock", "timer", "calendar", "agenda" },
            new[] { "Productivity", "reminders", "notes", "stickies", "journal", "tips", "actions", "shortcuts", "browser", "calculator", "quicklook", "mail", "contacts" },
            new[] { "This PC", "screentime", "activity", "battery", "system", "netdisk", "pcmanager", "activitymon", "switches", "findmy", "home", "phone" },
            new[] { "Media", "photos", "music", "applemusic", "podcasts", "books", "tv", "games" },
            new[] { "Information", "weather", "news", "stocks", "gold", "cricket", "funds", "maps", "islandcard" },
        };

        // every widget, by group, drawn as it will look at the stack's size
        void Gallery(Graphics g, float dx)
        {
            DeskItem item = host.Item;
            SizeF size = CardSize();
            float tw = 230, th = tw * size.Height / size.Width, y = 74 - scroll;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            foreach (string[] group in groups)
            {
                var types = group.Skip(1).Where(t => DeskArt.Known(t) && (item.Size > 0 || t != "islandcard")).ToList();
                if (y > -30 && y < Panel) WxArt.Text(g, group[0], 14, true, DeskArt.Ink, dx + 24, y, 200, 24);
                y += 30;
                for (int i = 0; i < types.Count; i++)
                {
                    var r = new RectangleF(dx + 22 + i % 2 * (tw + 16), y + i / 2 * (th + 30), tw, th);
                    if (r.Bottom < 60 || r.Top > Panel) continue;
                    string type = types[i];
                    Surface small;
                    var at = Rectangle.Round(new RectangleF(r.X * scale, r.Y * scale, r.Width * scale, r.Height * scale));
                    if (!thumbs.TryGetValue(type, out small))
                    {
                        thumbs[type] = small = new Surface(at.Width, at.Height);
                        using (Bitmap b = host.Preview(DeskWidgets.NewCard(item, type), at.Width, at.Height))
                        using (Graphics s = small.Begin()) { s.CompositingMode = CompositingMode.SourceCopy; s.InterpolationMode = InterpolationMode.NearestNeighbor; s.PixelOffsetMode = PixelOffsetMode.Half; s.DrawImage(b, new Rectangle(0, 0, at.Width, at.Height), 0, 0, b.Width, b.Height, GraphicsUnit.Pixel); }
                    }
                    g.Flush(FlushIntention.Sync);
                    int top = (int)(66 * scale);
                    layer.BlendScaled(small, at, new Rectangle(0, top, layer.Width, (int)((Panel - 8) * scale) - top), 255);
                    WxArt.Text(g, Name(type), 11.5f, false, DeskArt.Dim, r.X, r.Bottom + 3, r.Width, 18, StringAlignment.Center);
                    if (r.Top > 50) Hit(r, () => Add(type));
                }
                y += (types.Count + 1) / 2 * (th + 30) + 8;
            }
            scrollMax = Math.Max(0, y + scroll - Panel + 12);
        }

        void Add(string type)
        {
            DeskItem card = DeskWidgets.NewCard(host.Item, type);
            int at = (int)Clamped(Math.Round(pos.Value)) + 1;
            DeskWidgets.EditStack(host, list => list.Insert(at, card));
            pos = new Spring(at - 0.45); target = at;
            fresh = card; grow = new Spring(0);
            galleryTo = 0;
        }

        void Switches(Graphics g)
        {
            DeskItem item = host.Item;
            Switch(g, W * 0.30f, "Smart Rotate", item.Smart, false, () => { item.Smart = !item.Smart; DeskWidgets.Save(); host.SmartAgain(); });
            Switch(g, W * 0.70f, "Widget Suggestions", item.Suggest, true, () => { item.Suggest = !item.Suggest; DeskWidgets.Save(); host.SmartAgain(); });
        }

        void Switch(Graphics g, float x, string label, bool on, bool stars, Action flip)
        {
            var r = new RectangleF(x - 28, Panel + 14, 56, 56);
            using (var b = new SolidBrush(on ? Color.FromArgb(10, 132, 255) : Color.FromArgb(225, 72, 72, 74))) g.FillEllipse(b, r);
            float cx = x, cy = r.Y + 28;
            using (var p = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (!on) { p.DashStyle = DashStyle.Dash; g.DrawEllipse(p, cx - 12, cy - 12, 24, 24); }
                else if (stars) // sparkles
                    foreach (var s in new[] { new[] { -4f, 3f, 10f }, new[] { 8f, -7f, 6f } })
                        using (var ink = new SolidBrush(Color.White))
                            g.FillClosedCurve(ink, new[] { new PointF(cx + s[0], cy + s[1] - s[2]), new PointF(cx + s[0] + s[2] * 0.22f, cy + s[1] - s[2] * 0.22f), new PointF(cx + s[0] + s[2], cy + s[1]), new PointF(cx + s[0] + s[2] * 0.22f, cy + s[1] + s[2] * 0.22f),
                                new PointF(cx + s[0], cy + s[1] + s[2]), new PointF(cx + s[0] - s[2] * 0.22f, cy + s[1] + s[2] * 0.22f), new PointF(cx + s[0] - s[2], cy + s[1]), new PointF(cx + s[0] - s[2] * 0.22f, cy + s[1] - s[2] * 0.22f) }, FillMode.Winding, 0.15f);
                else // arrow.triangle.2.circlepath
                {
                    g.DrawArc(p, cx - 11, cy - 11, 22, 22, 200, 130); g.DrawArc(p, cx - 11, cy - 11, 22, 22, 20, 130);
                    g.DrawLines(p, new[] { new PointF(cx + 11, cy - 11), new PointF(cx + 10, cy - 4), new PointF(cx + 3, cy - 5) });
                    g.DrawLines(p, new[] { new PointF(cx - 11, cy + 11), new PointF(cx - 10, cy + 4), new PointF(cx - 3, cy + 5) });
                }
            }
            WxArt.Text(g, label, 12, true, Color.White, x - 90, r.Bottom + 5, 180, 17, StringAlignment.Center);
            WxArt.Text(g, on ? "On" : "Off", 11.5f, false, Color.FromArgb(190, 255, 255, 255), x - 90, r.Bottom + 21, 180, 16, StringAlignment.Center);
            Hit(new RectangleF(x - 70, r.Y, 140, 94), flip);
        }

        // ---------- the mouse: tap, swipe the list, or hold a card and move it ----------

        PointF Logical(Point p) { return new PointF(p.X / scale, p.Y / scale); }

        protected override void OnMouseDown(MouseEventArgs e) { Safe(() => Pressed(e)); }
        void Pressed(MouseEventArgs e)
        {
            if (deckOn) { Halt(); deck.Show(DeckArea); }
            if (e.Button != MouseButtons.Left || closing || !landed || Cards == null) return;
            from = Logical(e.Location); fromPos = pos.Value; down = true; dragging = false; Capture = true;
            if (galleryTo > 0) fromPos = scrollTo;
            else if (Math.Abs(from.Y - Middle) < CardSize().Height / 2 && Math.Abs(from.X - W / 2) < CardSize().Width / 2) press.Start();
        }

        void PickUp()
        {
            press.Stop();
            var cards = Cards;
            if (!down || dragging || cards == null || galleryTo > 0) return;
            held = cards[(int)Clamped(Math.Round(pos.Value))];
            heldY = Logical(PointToClient(Cursor.Position)).Y;
            Wake();
        }

        protected override void OnMouseMove(MouseEventArgs e) { Safe(() => Moved(e)); }
        void Moved(MouseEventArgs e)
        {
            if (!down || Cards == null) return;
            PointF at = Logical(e.Location);
            if (held != null)
            {
                heldY = Math.Max(90, Math.Min(Panel - 60, at.Y));
                int n = Cards.Count, now = Cards.IndexOf(held), middle = (int)Clamped(Math.Round(pos.Value));
                int to = Math.Max(0, Math.Min(n - 1, middle + (int)Math.Round((heldY - Middle) / (Step() * 0.6f))));
                if (to != now) { DeskItem moved = held; DeskWidgets.EditStack(host, list => { list.Remove(moved); list.Insert(to, moved); }); }
                Wake(); return;
            }
            if (!dragging && Math.Abs(at.Y - from.Y) < 6) return;
            dragging = true; press.Stop();
            if (galleryTo > 0) { scrollTo = scroll = Math.Max(0, Math.Min(scrollMax, (float)fromPos - (at.Y - from.Y))); }
            else pos = new Spring(Rubber(fromPos - (at.Y - from.Y) / Step(), Cards.Count));
            Wake();
        }

        protected override void OnMouseUp(MouseEventArgs e) { Safe(() => Released(e)); }
        void Released(MouseEventArgs e)
        {
            press.Stop();
            if (!down) return;
            down = false; Capture = false;
            if (held != null) { int at = Cards == null ? 0 : Cards.IndexOf(held); held = null; pos = new Spring(target = at); Wake(); return; }
            PointF p = Logical(e.Location);
            if (dragging)
            {
                dragging = false;
                if (galleryTo <= 0) target = Clamped(Math.Round(pos.Value + Math.Max(-0.35, Math.Min(0.35, (from.Y - p.Y) / Step()))));
                Wake(); return;
            }
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].Key.Contains(p))
                {
                    try { hits[i].Value(); } catch (Exception ex) { Program.Log("Stack editor: " + ex); }
                    Wake(); return;
                }
            // a tap on a neighbour brings it to the middle
            if (galleryTo <= 0 && p.Y > 66 && p.Y < Panel && Math.Abs(p.Y - Middle) > CardSize().Height / 2) { target = Clamped(Math.Round(pos.Value) + Math.Sign(p.Y - Middle)); Wake(); }
        }

        int swipe, turned;
        KineticScroll galleryKin; bool wheeling;

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (galleryTo > 0)
            {
                if (galleryKin == null) galleryKin = new KineticScroll(() => scrollMax, () => Panel);
                if (!wheeling) galleryKin.Jump(scroll);
                if (scrollMax > 0 && e.Delta != 0) { galleryKin.Wheel(e.Delta, 0.8); wheeling = true; }
            }
            else
            {
                if (unchecked(Environment.TickCount - turned) > 220) { swipe += e.Delta; if (Math.Abs(swipe) >= 60) { double to = target - Math.Sign(swipe); if (to != Clamped(to)) pos.Velocity -= Math.Sign(swipe) * 3.5; target = Clamped(to); swipe = 0; turned = Environment.TickCount; } }
                else if (Math.Abs(e.Delta) < 120) turned = Environment.TickCount; // the rest of a touchpad swipe
            }
            if (galleryTo > 0 || !deckOn) Wake();
            else if (!closing) { clock.Reset(); frames.Start(); Frame(); }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { if (galleryTo > 0) { galleryTo = 0; Wake(); } else Dismiss(); }
            else if (e.KeyCode == Keys.Up) { target = Clamped(target - 1); Wake(); }
            else if (e.KeyCode == Keys.Down) { target = Clamped(target + 1); Wake(); }
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (open == this) open = null;
                Drop(); DeckStop(); DeskGlide.Hold(host, false);
                press.Dispose(); frames.Dispose(); surface.Dispose(); layer.Dispose(); dim.Dispose();
                foreach (Surface b in faces.Values) b.Dispose();
                foreach (Surface b in thumbs.Values) b.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
