// Smart Stack: one card slot in the expanded island that you swipe up and down between (wheel, two-finger swipe, drag, dots). Hold a card to edit (IslandEdit.cs).
// New cards: implement IIslandCard and call IslandStack.Register(card); it appears whenever card.Visible is true.
// Setting (dock.txt): island-stack.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MacDock
{
    interface IIslandCard
    {
        string Id { get; }
        int Order { get; }              // lower comes first
        bool Visible { get; }
        int Height(float scale);        // px at the island's DPI scale
        void Draw(IslandCardContext c, RectangleF r);
    }

    sealed class IslandCardContext
    {
        public Graphics G;
        public float Scale;
        public int Alpha;                       // 0..255, already includes the slide fade
        public Brush White, Gray;               // faded to Alpha
        public Point Cursor;                    // island client coordinates
        public Action<Rectangle, Action> AddHit; // clickable area; ignored while the card is sliding
        public Color Fade(Color c) { return Color.FromArgb(Math.Max(0, Math.Min(255, c.A * Alpha / 255)), c); }
    }

    // A card made of delegates.
    sealed class IslandCard : IIslandCard
    {
        readonly string id;
        readonly int order;
        readonly Func<bool> visible;
        readonly Func<float, int> height;
        readonly Action<IslandCardContext, RectangleF> draw;
        public IslandCard(string id, int order, Func<bool> visible, Func<float, int> height, Action<IslandCardContext, RectangleF> draw)
        { this.id = id; this.order = order; this.visible = visible; this.height = height; this.draw = draw; }
        public string Id { get { return id; } }
        public int Order { get { return order; } }
        public bool Visible { get { return visible(); } }
        public int Height(float scale) { return height(scale); }
        public void Draw(IslandCardContext c, RectangleF r) { draw(c, r); }
    }

    static class IslandStack
    {
        static readonly List<IIslandCard> cards = new List<IIslandCard>();
        public static bool On { get { return SetCfg.GetBool("island-stack", true); } }

        public static void Register(IIslandCard card)
        {
            IslandCardOrder.Know(card.Id);
            lock (cards)
            {
                cards.RemoveAll(x => x.Id == card.Id);
                int i = 0;
                while (i < cards.Count && cards[i].Order <= card.Order) i++;
                cards.Insert(i, card);
            }
        }

        // Every card that has something to show, switched on or not (the edit mode's gallery).
        public static List<IIslandCard> Available()
        {
            var l = new List<IIslandCard>();
            lock (cards)
                foreach (IIslandCard c in cards)
                {
                    try { if (c.Visible) l.Add(c); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                }
            return l;
        }

        // Every registered card, on or off.
        public static List<IIslandCard> Registered() { lock (cards) return new List<IIslandCard>(cards); }

        // Working out a row's cards costs ~0.6 ms and the panel's height asks many times a frame (6 ms with six rows,
        // every frame of an opening), so an answer is reused for 100 ms, like the settings it is built from.
        static readonly List<IIslandCard>[] memo = new List<IIslandCard>[IslandStackRows.Max];
        static readonly string[] memoKey = new string[IslandStackRows.Max];
        static readonly int[] memoAt = new int[IslandStackRows.Max];

        public static List<IIslandCard> Shown()
        {
            int row = IslandStackRows.Current, now = Environment.TickCount;
            string key = SetCfg.Version + "|" + cards.Count + "|" + IslandStackRows.Count + "|" + IslandForm.NowPlayingOnTop + "|" + Suggested;
            if (memo[row] == null || memoKey[row] != key || unchecked(now - memoAt[row]) >= 100) { memo[row] = Build(); memoKey[row] = key; memoAt[row] = now; }
            return new List<IIslandCard>(memo[row]);
        }

        static List<IIslandCard> Build()
        {
            var l = new List<IIslandCard>();
            lock (cards)
                foreach (IIslandCard c in cards)
                {
                    try { if (c.Visible) l.Add(c); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                }
            List<IIslandCard> shown = IslandCardOrder.Apply(l);
            if (IslandForm.NowPlayingOnTop) shown.RemoveAll(c => c.Id == "media"); // it has its own strip above the rows
            if (IslandStackRows.Count > 1) shown = shown.FindAll(c => IslandStackRows.RowOf(c.Id) == IslandStackRows.Current);
            string s = IslandStackRows.Current == 0 ? Suggested : null;
            if (s == "media" && IslandForm.NowPlayingOnTop) s = null;
            if (s != null && SetCfg.GetBool("island-suggestions", false) && !shown.Exists(c => c.Id == s))
            {
                IIslandCard extra = l.Find(c => c.Id == s);
                if (extra != null) shown.Insert(0, extra);
            }
            return shown;
        }

        public static volatile string Suggested; // set once a second by the island (SmartRotate)
    }

    sealed partial class IslandForm
    {
        string stackId;                         // the card being shown
        Spring stackPos = new Spring(0);        // in cards; animates toward the shown index
        Rectangle stackRect = Rectangle.Empty;
        bool stackDown, stackDragging;
        float stackDragY, stackDragFrom;
        long stackWheelT;
        int stackWheelSum;

        static int DotsH { get { return (int)(12 * Ds); } }

        int StackIndex(List<IIslandCard> l)
        {
            int i = l.FindIndex(c => c.Id == stackId);
            if (i >= 0)
            {
                // A card appearing or leaving ahead of this one moves its number, not what is on screen.
                if (stackId == stackAtId && i != stackAt) stackPos.Value += i - stackAt;
                stackAtId = stackId; stackAt = i;
                return i;
            }
            if (l.Count > 0) stackId = l[0].Id;
            stackPos.Snap(0);
            stackAtId = stackId; stackAt = 0;
            return 0;
        }

        string stackAtId;
        int stackAt;
        double stackVel, stackVelT, stackVelPos; // cards per second while a finger or the mouse holds the stack

        const double StackOmega = IslandTheme.PageSpring;

        // Follows the hand: this position now, stopping at either end.
        void StackTrack(double pos, int count)
        {
            pos = Math.Max(0, Math.Min(count - 1, pos));
            double t = IslandTime.Now, dt = t - stackVelT;
            if (dt > 0.1) stackVel = 0;
            else if (dt > 0.004) stackVel = stackVel * 0.4 + (pos - stackVelPos) / dt * 0.6;
            if (dt > 0.004) { stackVelT = t; stackVelPos = pos; }
            stackPos.Value = pos; stackPos.Velocity = 0;
        }

        // Let go: one card at most from where it was grabbed, and the spring takes over the hand's speed.
        void StackRelease(double from, double velocity)
        {
            List<IIslandCard> l = IslandStack.Shown();
            if (l.Count == 0) return;
            int start = (int)Math.Round(from);
            double pos = stackPos.Value;
            // Like iOS: where the momentum would carry the card decides which one it settles on.
            double carried = pos + velocity * IslandTheme.Carry;
            int to = start + (carried - start > 0.3 ? 1 : carried - start < -0.3 ? -1 : 0);
            to = Math.Max(0, Math.Min(l.Count - 1, Math.Max(start - 1, Math.Min(start + 1, to))));
            stackId = stackAtId = l[to].Id; stackAt = to;
            // Only speed toward the card, and no more than a critically damped spring can absorb without overshooting.
            double most = Math.Min(8, StackOmega * Math.Abs(to - pos));
            stackPos.Velocity = velocity * (to - pos) > 0 ? Math.Sign(velocity) * Math.Min(most, Math.Abs(velocity)) : 0;
            lastHover = DateTime.Now;
            StartFrames(); // not Wake(): a full repaint here would stall the glide
        }


        // All the room the notifications below leave.
        int StackRoom
        {
            get
            {
                int rows = FitRows(NotifRows()).Count;
                return BodyH - HubHomeHeight() - DotsH - 8 - (rows > 0 ? rows * RowH + FooterH + 6 : 0);
            }
        }

        // The same short, wide tile for every card (less only if notifications need the room).
        int StackSlot { get { int full = IslandCfg.CardSlot(Ds); return IslandStackRows.Count > 1 || IslandCfg.TileScale > 1 ? full : Math.Min(StackRoom, full); } } // two rows or large tiles grow the panel instead

        // What the shorter card takes off the panel.
        int StackSaved
        {
            get
            {
                if (!IslandStack.On || !HomeTab || IslandStack.Shown().Count == 0) return 0;
                // Also trims what would leave the last thing in the panel further from the bottom than it is from the sides.
                // PanelHeight leaves CardInset + 6 under the stack before this trim.
                int under = FitRows(NotifRows()).Count > 0 ? FooterH + 6 - (int)(24 * Ds) : 6;
                return StackRoom - (StackHeight() - StackFoot) + DotsH + Math.Max(0, under) - NowStripHeight; // negative with more rows or the strip: the panel grows
            }
        }

        void StackGo(int delta)
        {
            List<IIslandCard> l = IslandStack.Shown();
            if (l.Count < 2) return;
            int i = Math.Max(0, Math.Min(l.Count - 1, StackIndex(l) + delta));
            stackId = l[i].Id;
            lastHover = DateTime.Now;
            StartFrames();
        }

        bool StepStackRow(double dt)
        {
            if (mode != Mode.Panel || !IslandStack.On) { stackDown = stackDragging = false; return false; }
            if (stackDragging) return true; // held: the spring lets go the moment a hand takes the card
            // Pressed but not dragged: a card caught mid-slide stays put; one at rest is not "moving", or the motion
            // frames would strip its buttons' click areas before the release.
            if (stackDown) return stackPos.Value != Math.Round(stackPos.Value);
            List<IIslandCard> l = drawnCards ?? IslandStack.Shown();
            if (l.Count == 0) return false;
            double to = StackIndex(l);
            if (stackPos.IsSettled(to, 0.002))
            {
                if (stackPos.Value != to) { stackPos.Snap(to); dragDirty = true; } // paint the resting frame
                return false;
            }
            double before = stackPos.Value - to;
            bool depth = StackDepth;
            stackPos.Step(to, StackOmega, depth ? DepthDamping : 1.0, dt);
            if (!depth && before * (stackPos.Value - to) < 0) stackPos.Snap(to); // the flat slide: never past the card
            return true;
        }

        // Returns the height used.
        int DrawStackRow(Graphics g, RectangleF pill, float y, int alpha)
        {
            thumbRect = Rectangle.Empty;
            scrubRect = Rectangle.Empty; // set again only if the media card is drawn
            List<IIslandCard> l = IslandStack.Shown();
            if (l.Count == 0) { stackRect = Rectangle.Empty; drawnCards = null; return 0; }
            drawnCards = l; // the motion frames use this list: no per-frame rebuilding
            int at = StackIndex(l), total = StackSlot + StackFoot;
            int ch = StackSlot;
            float us = IslandCfg.Scale;
            var area = new RectangleF(pill.Left, pill.Top + y, pill.Width, ch);
            stackRect = new Rectangle((int)area.Left, (int)area.Top, (int)area.Width, ch + 4); // repainted band: stays clear of the panel's corners
            double pos = Math.Max(-0.35, Math.Min(l.Count - 0.65, stackPos.Value));
            Point cur = PointToClient(Cursor.Position);
            stackPill = pill; stackArea = area; stackAlpha = alpha;
            bool depth = StackDepth && l.Count > 1;

            for (int i = 0; i < l.Count; i++)
            {
                float pitch = ch + CardGap, off = (float)((i - pos) * pitch);
                if (Math.Abs(off) >= pitch - 0.5f) continue;
                float away = Math.Abs(off) / pitch;
                int a = (int)(alpha * Math.Max(0, 1 - 0.65f * away));
                if (a < 6) continue;
                off = StackShift(i, pos, pitch, us) / us; // whole device pixels: text doesn't shimmer as it slides
                bool still = Math.Abs(off) < 1 && !stackDragging;
                RectangleF tile = TileRect(pill, area.Top, ch, l.Count);
                float k = depth ? DepthScale(away) : 1;
                if (k < DepthSharp)
                {
                    CheckSlides(us, l.Count);
                    DrawDepthCard(g, l[i], k, i, pos, us, a); // in motion: nothing to click
                    continue;
                }
                var st = g.Save();
                g.SetClip(RectangleF.Inflate(area, -2, 0), CombineMode.Intersect);
                g.TranslateTransform(0, off); // never scaled: resampled text blurs and crawls
                DrawTile(g, tile, a);
                DrawTint(g, tile, l[i].Id, a);
                if (still) cardTile = tile;
                int hitCount = hits.Count;
                inTile = true;
                using (var wb = new SolidBrush(A(Color.White, a)))
                using (var gb = new SolidBrush(A(Color.FromArgb(150, 255, 255, 255), a)))
                {
                    var c = new IslandCardContext { G = g, Scale = Ds, Alpha = a, White = wb, Gray = gb, Cursor = cur, AddHit = (rc, click) => hits.Add(new Hit { Rect = rc, Click = click }) };
                    try { DrawOnTile(l[i], c, tile, l[i].Id == "media" ? (float)nudgeX.Value : 0); }
                    catch (Exception ex) { Program.Log("Island card " + l[i].Id + ": " + ex.Message); }
                }
                inTile = false;
                ExpandTap(l[i].Id, tile);
                if (!still && hits.Count > hitCount) hits.RemoveRange(hitCount, hits.Count - hitCount);
                g.Restore(st);
            }

            if (l.Count > 1)
            {
                float right = TileRect(pill, area.Top, ch, l.Count).Right, mid = area.Top + area.Height / 2f;
                double centre = DotCentre(l.Count, pos);
                for (int i = 0; i < l.Count; i++)
                {
                    if (Math.Abs(i - centre) > 3.5) continue;
                    int target = i - at;
                    hits.Add(new Hit { Rect = new Rectangle((int)right, (int)(mid + (float)(i - centre) * DotGap - DotGap / 2), (int)(pill.Right - right), (int)Math.Ceiling(DotGap)), Click = () => StackGo(target) });
                }
                if (!pageLayer) DrawDots(g, pill, area, l.Count, pos, alpha);
            }
            return total;
        }

        const int CardGap = IslandTheme.CardInset, StackFoot = IslandTheme.CardInset, DotGutter = IslandTheme.CardInset; // space between stacked cards; room for the page dots on the right
        // Card i's offset in device pixels. One rounded pitch and one rounded travel, so neighbouring cards step together.
        static int StackShift(int i, double pos, float pitch, float us)
        {
            int step = (int)Math.Round(pitch * us);
            return i * step - (int)Math.Round(pos * step);
        }
        static RectangleF TileRect(RectangleF pill, float top, float height, int count)
        {
            return new RectangleF(pill.Left + IslandTheme.CardInset, top, pill.Width - 2 * IslandTheme.CardInset, height);
        }

        static float DotStep(RectangleF area, int count) { return Math.Min(6.8f * Ds, area.Height / Math.Max(1, count)); }

        float StackPitch { get { return Math.Max(1, stackArea.Height + CardGap); } } // travel from one card to the next

        void DrawDots(Graphics g, RectangleF pill, RectangleF area, int count, double pos, int alpha)
        {
            DrawPageDots(g, TileRect(pill, area.Top, area.Height, count).Right + DotGutter / 2f, area.Top + area.Height / 2, count, pos, alpha);
        }

        const int DotsShown = 7;
        static float DotGap { get { return 7.5f * Ds; } }
        // The dot the window is centred on: it stops sliding near either end.
        static double DotCentre(int count, double pos) { return count <= DotsShown ? (count - 1) / 2.0 : Math.Max(3, Math.Min(count - 4, pos)); }

        // Like iOS: at most seven dots, the current one larger and bright, shrinking towards ends that have more beyond.
        void DrawPageDots(Graphics g, float x, float cy, int count, double pos, int alpha)
        {
            double centre = DotCentre(count, pos);
            for (int i = Math.Max(0, (int)centre - 4); i < Math.Min(count, (int)centre + 6); i++)
            {
                float from = (float)Math.Abs(i - centre), size = 1;
                if (count > DotsShown)
                {
                    bool more = i < centre ? centre > 3.01 : centre < count - 4.01;
                    if (more) size = Math.Max(0, Math.Min(1, 1 - (from - 1) * 0.32f));
                    if (from > 3) size *= Math.Max(0, 4 - from);
                }
                if (size < 0.05f) continue;
                float k = (float)Math.Max(0, 1 - Math.Abs(i - pos)), d = (3.6f + 1.4f * k) * Ds * size;
                using (var b = new SolidBrush(A(Color.FromArgb((int)(90 + 165 * k), 255, 255, 255), alpha)))
                    g.FillEllipse(b, x - d / 2, cy + (float)(i - centre) * DotGap - d / 2, d, d);
            }
        }

        // ---------- sliding: each card is drawn once, then only blitted, so a swipe holds the display's frame rate ----------

        RectangleF stackPill, stackArea; // where the last full paint put the stack
        int stackAlpha;
        Dictionary<string, Surface> slides = new Dictionary<string, Surface>();

        List<IIslandCard> drawnCards;
        Dictionary<string, double> slideAt = new Dictionary<string, double>(); // when each layer was drawn
        RectangleF slidesArea; float slidesScale; int slidesCount; // the layout the layers were drawn for
        double prewarmT;
        bool sliding; // the last frame was a layer composite

        // At rest on the open panel: draws one missing or old card layer per call, nearest cards first, so a swipe
        // never has to draw a card.
        void PrewarmSlides()
        {
            double now = IslandTime.Now;
            if (mode != Mode.Panel || !landed || !HomeTab || !IslandStack.On || stackDown || gesture != Gesture.None || now - prewarmT < 0.08) return;
            List<IIslandCard> l = drawnCards;
            if (l == null || l.Count < 2 || stackRect.IsEmpty) return;
            prewarmT = now;
            CheckSlides(IslandCfg.Scale, l.Count);
            int at = StackIndex(l);
            for (int d = 0; d < l.Count; d++)
                for (int side = d == 0 ? 1 : -1; side <= 1; side += 2)
                {
                    int i = at + d * side;
                    if (i < 0 || i >= l.Count) continue;
                    double age = slides.ContainsKey(l[i].Id) ? now - slideAt[l[i].Id] : double.MaxValue;
                    if (age <= (d <= 1 ? 1.0 : 10.0)) continue;
                    Surface old;
                    if (slides.TryGetValue(l[i].Id, out old)) { old.Dispose(); slides.Remove(l[i].Id); }
                    float us = IslandCfg.Scale;
                    Slide(l[i], us, (int)Math.Floor(stackArea.Left * us), (int)Math.Floor(stackArea.Top * us));
                    return;
                }
        }

        void CheckSlides(float us, int count)
        {
            if (slidesArea == stackArea && slidesScale == us && slidesCount == count) return;
            DropSlides();
            slidesArea = stackArea; slidesScale = us; slidesCount = count;
        }

        void DropSlidesRow()
        {
            slideAt.Clear();
            if (slides.Count == 0) return;
            foreach (Surface s in slides.Values) s.Dispose();
            slides.Clear();
        }

        Surface Slide(IIslandCard card, float us, int px, int py)
        {
            Surface s;
            if (slides.TryGetValue(card.Id, out s)) return s;
            RectangleF area = stackArea;
            s = IslandCfg.NewSurface((int)Math.Ceiling(area.Width * us) + 2, (int)Math.Ceiling(area.Height * us) + 2);
            int keep = hits.Count;
            Rectangle thumb = thumbRect, scrub = scrubRect;
            RectangleF rings = ringsBand, shots = shotsBand; bool loop = loopDrawn;
            using (Graphics g = s.Begin())
            {
                g.TranslateTransform(-px, -py);
                g.ScaleTransform(us, us);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                RectangleF tile = TileRect(stackPill, area.Top, area.Height, slidesCount);
                DrawTile(g, tile, 255);
                DrawTint(g, tile, card.Id, 255);
                using (var wb = new SolidBrush(Color.White))
                using (var gb = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
                {
                    var c = new IslandCardContext { G = g, Scale = Ds, Alpha = 255, White = wb, Gray = gb, Cursor = new Point(-1000, -1000), AddHit = (rc, click) => { } };
                    inTile = true;
                    try { DrawOnTile(card, c, tile, 0); }
                    catch (Exception ex) { Program.Log("Island card " + card.Id + ": " + ex.Message); }
                    finally { inTile = false; }
                }
            }
            if (hits.Count > keep) hits.RemoveRange(keep, hits.Count - keep);
            thumbRect = thumb; scrubRect = scrub;
            ringsBand = rings; shotsBand = shots; loopDrawn = loop;
            slides[card.Id] = s; slideAt[card.Id] = IslandTime.Now;
            return s;
        }

        // Repaints just the stack while it moves under a hand or its spring. False: paint the whole panel instead.
        bool PaintStackRow()
        {
            List<IIslandCard> l = drawnCards;
            if (!IslandStack.On || !HomeTab || l == null || l.Count < 2 || surface == null || stackRect.IsEmpty || stackAlpha < 255) return false;
            double start = IslandTime.Now;
            float us = IslandCfg.Scale;
            RectangleF area = stackArea;
            double pos = Math.Max(-0.35, Math.Min(l.Count - 0.65, stackPos.Value));
            Rectangle band = Rectangle.Ceiling(new RectangleF((area.Left + 2) * us, area.Top * us, (area.Width - 4) * us, stackRect.Height * us));
            Rectangle window = Rectangle.Ceiling(new RectangleF((area.Left + 2) * us, area.Top * us, (area.Width - 4) * us, area.Height * us));
            CheckSlides(us, l.Count);
            // Buttons of a card in motion can't be clicked. A press on a resting card keeps them: the release is the click.
            if (!(stackDown && !stackDragging && Math.Abs(pos - Math.Round(pos)) < 0.002))
            for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Rect.Top < area.Bottom && hits[i].Rect.Bottom > area.Top) hits.RemoveAt(i);
            using (Graphics g = Graphics.FromImage(surface.Bitmap))
            {
                g.ScaleTransform(us, us);
                // Only the stack's own band: well inside the pill, so its rounded corners are never touched.
                ClearPanelBand(g, new RectangleF(area.Left - 2, area.Top, area.Width + 4, stackRect.Height));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                DrawDots(g, stackPill, area, l.Count, pos, 255);
            }
            int px = (int)Math.Floor(area.Left * us), py = (int)Math.Floor(area.Top * us);
            bool depth = StackDepth;
            for (int i = 0; i < l.Count; i++)
            {
                float pitch = StackPitch, off = (float)((i - pos) * pitch);
                if (Math.Abs(off) >= pitch - 0.5f) continue;
                float away = Math.Abs(off) / pitch;
                int a = (int)(255 * Math.Max(0, 1 - 0.65f * away));
                if (a < 6) continue;
                Surface s = Slide(l[i], us, px, py);
                int y = py + StackShift(i, pos, pitch, us), opacity = a;
                float k = depth ? DepthScale(away) : 1;
                if (k < DepthSharp) { y -= DepthPull(i, pos, k, us); s = DepthLayer(s, k, us, px, py, y, a); opacity = 255; }
                BlendRounded(s, new Point(px, y), window, PanelInside(us), IslandTheme.CardRadius * us, (byte)opacity); // at rest a 1:1 copy
            }
            if (fx != null) fx.Apply(surface, us, band);
            if (!noPresent) surface.Present(Handle, Left, Top, 255, band);
            frameCost = IslandTime.Now - start;
            return true;
        }

        bool StackMouseDownRow(MouseEventArgs e)
        {
            if (ShotMouseDown(e)) return true;
            if (!HomeTab || !IslandStack.On || !stackRect.Contains(e.Location)) return false;
            stackDown = true; stackDragging = false;
            stackDragY = e.Y; stackDragFrom = (float)stackPos.Value; holdT = IslandTime.Now;
            stackPos.Velocity = 0; stackVel = 0;
            StartFrames(); // catching a moving card must not stall it with a full repaint
            return true;
        }

        bool StackMouseMoveRow(MouseEventArgs e)
        {
            if (ShotMouseMove(e)) return true;
            if (!stackDown) return false;
            if (e.Button != MouseButtons.Left) { stackDown = stackDragging = false; return false; }
            float dy = e.Y - stackDragY;
            if (!stackDragging && Math.Abs(dy) > 4)
            {
                // Take up the 4 px threshold, so the card doesn't jump (moves may arrive coalesced, far from the press).
                stackDragging = true; stackDragY += Math.Sign(dy) * 4; dy = e.Y - stackDragY;
            }
            if (stackDragging)
            {
                StackTrack(stackDragFrom - dy / StackPitch, IslandStack.Shown().Count);
                lastHover = DateTime.Now;
                StartFrames();
            }
            return true;
        }

        bool StackMouseUpRow(MouseEventArgs e)
        {
            if (ShotMouseUp(e)) return true;
            if (!stackDown) return false;
            bool dragged = stackDragging;
            stackDown = stackDragging = false;
            if (!dragged) { Wake(); return false; } // a plain click goes on to the card's buttons
            float last = (float)(stackDragFrom - (e.Y - stackDragY) / (double)StackPitch);
            if (Math.Abs(last - stackPos.Value) > 0.02) StackTrack(last, IslandStack.Shown().Count);
            StackRelease(stackDragFrom, IslandTime.Now - stackVelT > 0.08 ? 0 : stackVel);
            return true;
        }

        // Wheel or touchpad swipe over the stack: one card per gesture.
        bool StackWheelRow(int delta)
        {
            if (mode != Mode.Panel || !HomeTab || !IslandStack.On || delta == 0 || !stackRect.Contains(wheelAt)) return false;
            stackScrollT = IslandTime.Now;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double quiet = (now - stackWheelT) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (quiet > 0.25) stackWheelSum = 0;
            if (stackWheelSum == int.MaxValue) { stackWheelT = now; return true; } // this gesture already moved a card
            stackWheelSum += delta;
            stackWheelT = now;
            if (Math.Abs(stackWheelSum) >= 100)
            {
                StackGo(stackWheelSum > 0 ? 1 : -1);
                stackWheelSum = Math.Abs(delta) >= 120 ? 0 : int.MaxValue; // a notched wheel steps on every notch
            }
            return true;
        }
    }
}
