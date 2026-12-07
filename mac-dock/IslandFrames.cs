// Frame timing for the island's animations. Frames come from the shared VsyncDriver (one per display refresh);
// every looping effect reads one high-resolution clock, so it moves the same at any refresh rate.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MacDock
{
    static class IslandTime
    {
        static readonly Stopwatch watch = Stopwatch.StartNew();
        public static double Now { get { return watch.ElapsedTicks / (double)Stopwatch.Frequency; } } // seconds
    }

    sealed partial class IslandForm
    {
        // ---------- iOS shapes ----------

        // A rounded rectangle with continuous ("squircle") corners. While the shape is too short for the longer curve it
        // eases into a plain circular arc, so the idle dot stays an exact circle and morphs have no step.
        internal static GraphicsPath Continuous(RectangleF r, float radius)
        {
            float half = Math.Max(0.5f, Math.Min(r.Width, r.Height) / 2f);
            radius = Math.Max(0.5f, Math.Min(radius, half));
            float e = Math.Min(radius * 1.28f, half), t = Math.Max(0, Math.Min(1, (e / radius - 1) / 0.28f));
            float k = e * (0.4477f * (1 - t) + 0.30f * t); // distance of the curve handles from the corner
            var p = new GraphicsPath();
            p.AddBezier(r.Left, r.Top + e, r.Left, r.Top + k, r.Left + k, r.Top, r.Left + e, r.Top);
            p.AddBezier(r.Right - e, r.Top, r.Right - k, r.Top, r.Right, r.Top + k, r.Right, r.Top + e);
            p.AddBezier(r.Right, r.Bottom - e, r.Right, r.Bottom - k, r.Right - k, r.Bottom, r.Right - e, r.Bottom);
            p.AddBezier(r.Left + e, r.Bottom, r.Left + k, r.Bottom, r.Left, r.Bottom - k, r.Left, r.Bottom - e);
            p.CloseFigure();
            return p;
        }

        // The widget tile every card and tab body sits on.
        void DrawTile(Graphics g, RectangleF r, int alpha)
        {
            if (r.Width < 2 || r.Height < 2) return;
            using (GraphicsPath p = Continuous(r, IslandTheme.CardRadius))
            using (var b = new LinearGradientBrush(RectangleF.Inflate(r, 0, 1), A(IslandTheme.CardTop, alpha), A(IslandTheme.CardBottom, alpha), 90f))
            using (var edge = new Pen(A(IslandTheme.Rim, alpha), 1f))
            { g.FillPath(b, p); if (!GlassRim.Around(g, r, IslandTheme.CardRadius, alpha / 255f * GlassRim.Soft)) g.DrawPath(edge, p); } // soft material with the glass rim
        }

        // A list's tile (notification rows): a step fainter than a card, same corners.
        void DrawRowTile(Graphics g, RectangleF r, int alpha)
        {
            if (r.Width < 2 || r.Height < 2) return;
            using (GraphicsPath p = Continuous(r, IslandTheme.CardRadius))
            using (var b = new SolidBrush(A(IslandTheme.Row, alpha))) g.FillPath(b, p);
        }

        // Wipes one band of a landed panel back to its bare shape: transparent outside the rounded corners, black inside.
        // Clearing a rectangle to black left square corners where the band reached past the curve. Leaves g clipped to it.
        void ClearPanelBand(Graphics g, RectangleF band)
        {
            var pill = new RectangleF((CanvasW - (float)curW) / 2f, TopY + IdleYOff(), (float)curW, (float)curH);
            g.SetClip(band);
            g.Clear(Color.Transparent);
            var smoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath shape = Continuous(pill, Math.Min(pill.Height / 2f, IslandTheme.PanelRadius)))
            using (var fill = new SolidBrush(IslandTheme.Panel))
            g.FillPath(fill, shape);
            g.SmoothingMode = smoothing;
        }

        // The panel's shape in surface pixels, a little inside its edge: sliding layers are blended within it.
        RectangleF PanelInside(float us)
        {
            int gap = IslandTheme.CardInset;
            return new RectangleF(((CanvasW - (float)curW) / 2f + gap) * us, (TopY + IdleYOff()) * us, ((float)curW - 2 * gap) * us, ((float)curH - gap) * us);
        }

        bool inTile;          // a stack card is being drawn on its tile
        RectangleF cardTile;  // the tile of the card at rest (partial repaints redraw it)

        bool loopDrawn;   // the last repaint drew something that moves by itself: keep the frames coming
        volatile bool moving; // springs or a drag in motion (background pollers hold off)
        double lastPaint, paintCost, lastChores, lastPlace;

        // Window, power, volume and source polling doesn't need to run at the refresh rate.
        bool ChoresDue()
        {
            double t = IslandTime.Now;
            if (t - lastChores < 0.03) return false;
            lastChores = t;
            return true;
        }

        // Looping effects repaint every frame, unless painting is so slow that it would crowd the UI thread.
        bool LoopDue { get { return loopDrawn && IslandTime.Now - lastPaint >= paintCost * 4; } }

        // How often content that only changes now and then (clock text, countdowns) is repainted at rest.
        bool RestDue
        {
            get
            {
                double age = IslandTime.Now - lastPaint;
                if (PrivacyActive || HubLive) return age >= 0.24;
                if (CompactShown) return age >= 0.32;
                if (mode != Mode.Idle) return age >= 0.45;
                return PomoActive && age >= 1;
            }
        }

        // ---------- content cache: the open panel, drawn once and reused while the pill changes size ----------
        Surface content;
        int cacheTabs, cacheX;
        double cacheW, cacheH;
        float cacheScale;

        void ClearHits()
        {
            hits.Clear();
            rowRects.Clear();
            shelfRects.Clear();
            clipRects.Clear();
            togSlider = Rectangle.Empty;
            togBand = ringsBand = shotsBand = RectangleF.Empty;
        }

        // Draws the panel at its final size, unless it was already drawn for this size and tab. Data that arrives
        // during the motion shows when the pill lands (redrawing mid-way is what drops frames).
        void CacheContent(float us)
        {
            int tabs = (CurrentTab + "|" + string.Join(",", BarTabs().ToArray()) + IslandTabCfg.Labels + SetCfg.GetBool("island-note-pill", true)).GetHashCode();
            if (content != null && cacheTabs == tabs && cacheW == targetW && cacheH == targetH && cacheScale == us) return;
            var layout = new RectangleF((float)Math.Round((CanvasW - (float)targetW) / 2f), 0, (float)Math.Round((float)targetW), (float)Math.Round((float)targetH));
            int x = (int)Math.Floor(layout.X * us), w = (int)Math.Ceiling(layout.Width * us) + 2, h = (int)Math.Ceiling(layout.Height * us) + 2;
            if (content != null && (content.Width != w || content.Height != h)) DropContentCache();
            if (content == null) content = IslandCfg.NewSurface(w, h);
            cacheTabs = tabs; cacheW = targetW; cacheH = targetH; cacheScale = us; cacheX = x;
            ClearHits();
            using (Graphics g = content.Begin())
            {
                g.TranslateTransform(-x, 0);
                g.ScaleTransform(us, us);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                DrawContent(g, layout, 255);
            }
        }

        // "reveal" is the part of the window (pixels) the pill uncovers; "top" is where the content starts. "solid" is the
        // pill's inner block, where black and content are written in one pass. The content fades in as the pill reaches its size.
        void BlendContent(Rectangle reveal, Rectangle solid, int top, byte alpha, float grow)
        {
            float shown = Math.Max(0, Math.Min(1, (grow - 0.35f) / 0.6f));
            shown = shown * shown * (3 - 2 * shown);
            byte opacity = content == null || alpha < 6 ? (byte)0 : (byte)(alpha * shown);
            var at = new Point(cacheX, top);
            if (!solid.IsEmpty) surface.OverBlack(content, at, solid, opacity);
            if (opacity == 0) return;
            if (solid.IsEmpty) { surface.Blend(content, at, reveal, opacity); return; }
            surface.Blend(content, at, Rectangle.FromLTRB(reveal.Left, reveal.Top, reveal.Right, Math.Min(reveal.Bottom, solid.Top)), opacity);
            surface.Blend(content, at, Rectangle.FromLTRB(reveal.Left, Math.Max(reveal.Top, solid.Bottom), reveal.Right, reveal.Bottom), opacity);
            surface.Blend(content, at, Rectangle.FromLTRB(reveal.Left, solid.Top, Math.Min(reveal.Right, solid.Left), solid.Bottom), opacity);
            surface.Blend(content, at, Rectangle.FromLTRB(Math.Max(reveal.Left, solid.Right), solid.Top, reveal.Right, solid.Bottom), opacity);
        }

        void DropContentCache()
        {
            if (content == null) return;
            content.Dispose();
            content = null;
        }

        // ---------- partial repaint: the small effects of a panel that has landed ----------
        const int FxToggles = 1, FxRings = 2, FxShots = 4;
        bool landed; // the window shows the panel, in full, at its final size
        RectangleF togBand, ringsBand, shotsBand, panelLayout; // where each was last drawn (empty: not on screen)
        float togY;

        void PaintEffects(int fx)
        {
            double start = IslandTime.Now;
            DropContentCache();
            RectangleF a = (fx & FxToggles) != 0 ? togBand : RectangleF.Empty, b = (fx & FxRings) != 0 ? ringsBand : RectangleF.Empty,
                c = (fx & FxShots) != 0 ? shotsBand : RectangleF.Empty;
            if (!a.IsEmpty) PaintBand(a, FxToggles);
            if (!b.IsEmpty) PaintBand(b, FxRings);
            if (!c.IsEmpty) PaintBand(c, FxShots);
            frameCost = IslandTime.Now - start;
        }

        void PaintBand(RectangleF band, int which)
        {
            float us = IslandCfg.Scale;
            // Inset from the sides, so the pill's rim and glow are left alone.
            RectangleF inner = RectangleF.FromLTRB(band.Left + 8, band.Top, band.Right - 8, band.Bottom);
            Rectangle pixels = Rectangle.Ceiling(new RectangleF(inner.X * us, inner.Y * us, inner.Width * us, inner.Height * us));
            int keep = hits.Count; // the hit rects from the full paint stay as they are
            using (Graphics g = Graphics.FromImage(surface.Bitmap))
            {
                g.ScaleTransform(us, us);
                ClearPanelBand(g, inner);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                if (which != FxToggles && IslandStack.On) { DrawTile(g, cardTile, 255); inTile = true; }
                if (which == FxToggles) DrawToggles(g, panelLayout, togY, 255);
                else
                    using (var white = new SolidBrush(Color.White))
                    using (var gray = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
                    {
                        var card = new IslandCardContext { G = g, Scale = Ds, Alpha = 255, White = white, Gray = gray, Cursor = PointToClient(System.Windows.Forms.Cursor.Position), AddHit = (r, click) => { } };
                        // A scaled tile: the band is on screen, the card draws it at the default size.
                        float k = IslandStack.On ? IslandCfg.TileScale : 1;
                        PointF o = cardTile.Location;
                        if (k != 1)
                        {
                            g.TranslateTransform(o.X, o.Y); g.ScaleTransform(k, k); g.TranslateTransform(-o.X, -o.Y);
                            band = FromCard(band, o, 1 / k);
                            tileK = k; tileAt = o; card.Cursor = ToCard(card.Cursor);
                        }
                        try { if (which == FxRings) DrawRings(card, band); else DrawShots(card, band); }
                        finally { tileK = 1; }
                        if (k != 1)
                        {
                            if (which == FxRings) ringsBand = FromCard(ringsBand, o, k);
                            else
                            {
                                shotsBand = FromCard(shotsBand, o, k); thumbRect = FromCard(thumbRect, o, k);
                                for (int i = 0; i < shotRects.Length; i++) shotRects[i] = FromCard(shotRects[i], o, k);
                            }
                        }
                    }
            }
            inTile = false;
            if (hits.Count > keep) hits.RemoveRange(keep, hits.Count - keep);
            if (fx != null) fx.Apply(surface, us, pixels);
            if (!noPresent) surface.Present(Handle, Left, Top, 255, pixels);
        }

        // ---------- the closed pill with a song playing: only the bars move ----------
        RectangleF barsRect; // where the last full paint put them, once fully shown (canvas units)

        bool BarsOnly { get { return mode == Mode.Idle && landed && compact == Compact.Media && !barsRect.IsEmpty && surface != null && !PrivacyActive && PillLyrics == null; } }

        // Repaints the bars on the pill's black; everything else on the surface stays as the last full paint left it.
        void PaintBars()
        {
            double start = IslandTime.Now;
            float us = IslandCfg.Scale;
            Rectangle pixels = Rectangle.Ceiling(new RectangleF((barsRect.X - 1) * us, (barsRect.Y - 1) * us, (barsRect.Width + 2) * us, (barsRect.Height + 2) * us));
            loopDrawn = false;
            using (Graphics g = Graphics.FromImage(surface.Bitmap))
            {
                g.SetClip(pixels);
                g.Clear(Color.Black);
                g.ScaleTransform(us, us);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                DrawVisualizer(g, barsRect, 255);
            }
            if (!noPresent) surface.Present(Handle, Left, Top, 255, pixels);
            frameCost = IslandTime.Now - start;
        }

        // ---------- pacing log: one line per stretch of motion, for the first few after start ----------
        int paceLogs, paceFrames;
        double paceLast, paceSum, paceMax, pacePaint, paceWorstPaint, frameCost;
        string paceKind;
        readonly System.Collections.Generic.List<double> paceTimes = new System.Collections.Generic.List<double>(512);

        // kind: what is moving, or null at rest.
        void Pace(string kind)
        {
#if SELFTEST
            BenchFrame(); BenchKind(kind);
#endif
            if (paceLogs >= 200) return;
            double t = IslandTime.Now;
            if (kind != null && (paceKind == null || kind == paceKind))
            {
                paceKind = kind;
                if (paceLast > 0)
                {
                    double d = t - paceLast;
                    paceFrames++; paceSum += d; pacePaint += frameCost; paceTimes.Add(d);
                    if (d > paceMax) paceMax = d;
                    if (frameCost > paceWorstPaint) paceWorstPaint = frameCost;
                }
                paceLast = t;
                return;
            }
            if (paceFrames >= 10)
            {
                paceLogs++;
                paceTimes.Sort();
                Program.Log("Island pacing (" + paceKind + "): p50 " + (paceTimes[paceTimes.Count / 2] * 1000).ToString("0.00") +
                    " ms, p95 " + (paceTimes[(int)((paceTimes.Count - 1) * 0.95)] * 1000).ToString("0.00") + " ms, " + paceFrames + " frames, avg " + (paceSum / paceFrames * 1000).ToString("0.00") +
                    " ms, max " + (paceMax * 1000).ToString("0.00") + " ms, paint " + (pacePaint / paceFrames * 1000).ToString("0.00") +
                    " ms (worst " + (paceWorstPaint * 1000).ToString("0.00") + "), refresh " + (vsyncDt * 1000).ToString("0.00") + " ms");
            }
            paceFrames = 0; paceSum = paceMax = pacePaint = paceWorstPaint = 0; paceTimes.Clear();
            paceKind = kind; // a new kind of motion starts its own stretch
            paceLast = kind == null ? 0 : t;
        }
    }
}
