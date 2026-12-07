// Lyrics drawing: the current line in the compact Now Playing pill, and the Apple Music-style list in the expanded
// Now Playing card. Data comes from LyricsFeed (Lyrics.cs).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MacDock
{
    static class LyricText
    {
        public const double Lead = 0.2, Slide = 0.45; // seconds: shown slightly early; length of a line change
        public const float Dim = 0.4f, Small = 0.86f; // opacity and size of the lines not being sung

        static readonly Dictionary<string, Font> script = new Dictionary<string, Font>();

        // A font that can draw s without GDI+ searching every installed font (slow on this PC).
        public static Font Fit(Font f, string s)
        {
            lock (script) return FitLocked(f, s);
        }

        static Font FitLocked(Font f, string s)
        {
            string face = null;
            foreach (char ch in s)
            {
                if (ch >= 0x0900 && ch <= 0x0DFF) face = "Nirmala UI";
                else if ((ch >= 0xAC00 && ch <= 0xD7AF) || (ch >= 0x1100 && ch <= 0x11FF)) face = "Malgun Gothic";
                else if (ch >= 0x3000 && ch <= 0x9FFF) face = "Microsoft YaHei";
                if (face != null) break;
            }
            if (face == null) return Typography.FontFor(f, s);
            string key = face + f.Size;
            Font t;
            if (!script.TryGetValue(key, out t))
            {
                try { t = new Font(Typography.SystemFamily(face), f.Size, FontStyle.Bold, f.Unit); }
                catch { t = f; }
                script[key] = t;
            }
            return t;
        }

        public static double Ease(double x) { x = Math.Max(0, Math.Min(1, x)); return x * x * (3 - 2 * x); } // gentle at both ends
        public static string Shown(string line) { return string.IsNullOrEmpty(line) ? "♪" : Typography.Safe(line); }
    }

    sealed partial class IslandForm
    {
        // Timed lyrics for the compact pill, or null.
        Lyrics PillLyrics
        {
            get
            {
                if (!MediaCardOn || !LyricsFeed.PillOn || Feed.Media == null || MediaFeed.Timeline == null) return null;
                Lyrics l = LyricsFeed.For(Feed.Media);
                return l != null && l.State == Lyrics.Kind.Synced ? l : null;
            }
        }

        readonly Font pillLyricFont = Typography.Text(9.5f, Weight.Semibold);

        // The current line between the cover and the bars. A new one rises from below, growing and brightening, as
        // the old one leaves upwards, shrinking and fading.
        void DrawPillLyric(Graphics g, RectangleF r, Lyrics l, int alpha)
        {
            MediaTimeline t = MediaFeed.Timeline;
            if (t == null) return;
            double pos = t.Now + LyricText.Lead;
            int i = l.LineAt(pos);
            double since = i < 0 ? 1 : pos - l.Lines[i].Time, p = LyricText.Ease(since / LyricText.Slide);
            var st = g.Save();
            g.SetClip(r, CombineMode.Intersect);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; // unhinted: scales and slides smoothly
            float k = (float)p;
            if (k < 1 && i > 0) PillLine(g, r, l, i - 1, -k * r.Height, 1e9, (int)(alpha * (1 - k)), 1 - (1 - LyricText.Small) * k);
            PillLine(g, r, l, i, (1 - k) * r.Height, since, (int)(alpha * (LyricText.Dim + (1 - LyricText.Dim) * k)), LyricText.Small + (1 - LyricText.Small) * k);
            g.Restore(st);
        }

        // A line too long for the pill pans across while it is sung.
        void PillLine(Graphics g, RectangleF r, Lyrics l, int i, float dy, double since, int alpha, float scale)
        {
            string s = LyricText.Shown(i < 0 ? "" : l.Lines[i].Text);
            Font f = LyricText.Fit(pillLyricFont, s);
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var b = new SolidBrush(A(Color.White, alpha)))
            {
                float w = g.MeasureString(s, f, new SizeF(4000, r.Height), fmt).Width + 2;
                float x = r.Left, over = w - r.Width;
                if (over <= 0) fmt.Alignment = StringAlignment.Center;
                else
                {
                    double length = i >= 0 && i + 1 < l.Lines.Length ? l.Lines[i + 1].Time - l.Lines[i].Time : 5;
                    x -= (float)(over * Math.Max(0, Math.Min(1, (since - 0.8) / Math.Max(1, length - 1.6))));
                }
                float cx = r.Left + r.Width / 2, cy = r.Top + dy + r.Height / 2;
                var st = g.Save();
                g.TranslateTransform(cx, cy); g.ScaleTransform(scale, scale); g.TranslateTransform(-cx, -cy);
                g.DrawStringAA(s, f, b, new RectangleF(x, r.Top + dy, Math.Max(w, r.Width), r.Height + 1), fmt);
                g.Restore(st);
            }
        }

        internal sealed partial class NowPlayingView
        {
            readonly Font lyricFont = Typography.Display(17f, Weight.Semibold);
            Spring lyricScroll = new Spring(0);
            readonly System.Diagnostics.Stopwatch lyricClock = System.Diagnostics.Stopwatch.StartNew();
            Lyrics measured;
            float measuredW;
            float[] tops; // each line's offset in the list; the last entry is the total height
            double lastStep;
            bool moving;

            public override bool Animating { get { return moving || morphing; } }

            // Under the transport buttons when there are no lyrics to show.
            static string LyricNote(MediaInfo m)
            {
                if (!LyricsFeed.On) return null;
                if (!NetCfg.Allowed) return NetCfg.Blocked;
                Lyrics l = LyricsFeed.For(m);
                if (l == null) return null;
                switch (l.State)
                {
                    case Lyrics.Kind.Loading: return "Searching…";
                    case Lyrics.Kind.None: return "No lyrics found for " + LyricsFeed.NameOf(m.Title);
                    case Lyrics.Kind.Instrumental: return "Instrumental";
                    case Lyrics.Kind.Error: return "Lyrics are unavailable right now";
                    default: return null;
                }
            }

            // Line heights are measured on a worker thread (measuring a whole song on the UI thread was the open-lag).
            sealed class Layout { public Lyrics L; public float W; public float[] Tops; }
            volatile Layout built;
            Lyrics building; float buildingW;

            // True once the list is measured for this width; otherwise starts measuring and returns false.
            bool LayoutReady(Graphics g, Lyrics l, float width)
            {
                if (measured == l && measuredW == width) return true;
                Layout b = built;
                if (b != null && b.L == l && b.W == width)
                {
                    measured = l; measuredW = width; tops = b.Tops;
                    placed = false; handAt = -100; fling = 0; held = dragging = false; // a new list starts at the song
                    return true;
                }
                if (building == l && buildingW == width) return false;
                building = l; buildingW = width;
                float dpx = g.DpiX, dpy = g.DpiY, gap = 14 * S.Ds;
                var sheet = S;
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        float[] t = new float[l.Lines.Length + 1];
                        using (var bmp = new Bitmap(1, 1))
                        {
                            bmp.SetResolution(dpx, dpy);
                            using (var mg = Graphics.FromImage(bmp))
                            using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisWord })
                            {
                                float y = 0;
                                for (int i = 0; i < l.Lines.Length; i++)
                                {
                                    t[i] = y;
                                    string line = LyricText.Shown(l.Lines[i].Text);
                                    y += (float)Math.Ceiling(mg.MeasureString(line, LyricText.Fit(lyricFont, line), (int)width, fmt).Height) + gap;
                                }
                                t[l.Lines.Length] = y;
                            }
                        }
                        built = new Layout { L = l, W = width, Tops = t };
                    }
                    catch { built = new Layout { L = l, W = width, Tops = new float[l.Lines.Length + 1] }; }
                    try { sheet.BeginInvoke((Action)(() => sheet.Changed())); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                });
                return false;
            }

            // The list drawn once at full strength; while it fades and slides it is only blitted.
            Surface listBmp;
            Lyrics bmpL; int bmpAt = -2, bmpOff = int.MinValue, bmpW, bmpH; float bmpScale;

            void DrawLines(Graphics g, RectangleF area, Lyrics l, int a, bool live, bool cache = false, float pop = 1)
            {
                if (!LayoutReady(g, l, area.Width)) return;
                using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisWord })
                {
                    MediaTimeline t = MediaFeed.Timeline;
                    bool synced = l.State == Lyrics.Kind.Synced && t != null;
                    double now = lyricClock.Elapsed.TotalSeconds, dt = Math.Max(0.001, Math.Min(0.05, now - lastStep)), pos = synced ? t.Now + LyricText.Lead : 0;
                    lastStep = now;
                    int at = synced ? l.LineAt(pos) : -1;
                    S.ScrollLimit(0);
                    double? follow = null;
                    bool lineMoving = false;
                    if (synced)
                    {
                        // The sung line rests in the upper third.
                        scrollMin = tops[0] - area.Height * 0.3;
                        scrollMax = tops[l.Lines.Length - 1] - area.Height * 0.3;
                        follow = tops[Math.Max(0, at)] - area.Height * 0.3;
                        // Frames start just before the next line is due, so its change is drawn from the beginning.
                        lineMoving = t.Playing && ((at >= 0 && pos - l.Lines[at].Time < LyricText.Slide)
                            || (at + 1 < l.Lines.Length && l.Lines[at + 1].Time - pos < 0.15));
                    }
                    else
                    {
                        scrollMin = 0;
                        scrollMax = Math.Max(0, tops[l.Lines.Length] - area.Height + 8 * S.Ds);
                    }
                    if (!placed) { placed = true; handTarget = scrollMin; lyricScroll.Snap(follow ?? scrollMin); }
                    float offset = (float)StepScroll(dt, follow);
                    moving = lineMoving || ScrollMoving(follow);
                    if (live) lyricArea = area;

                    if (cache)
                    {
                        float sc = Math.Max(1f, g.Transform.Elements[0]);
                        int bw = Math.Max(1, (int)Math.Ceiling(area.Width * sc)), bh = Math.Max(1, (int)Math.Ceiling(area.Height * sc)), off = (int)Math.Round(offset);
                        if (listBmp == null || bmpL != l || bmpAt != at || bmpOff != off || bmpW != bw || bmpH != bh || bmpScale != sc)
                        {
                            if (listBmp == null || bmpW != bw || bmpH != bh) { if (listBmp != null) listBmp.Dispose(); listBmp = new Surface(bw, bh); }
                            using (var bg = listBmp.Begin())
                            {
                                bg.SmoothingMode = SmoothingMode.AntiAlias;
                                bg.ScaleTransform(sc, sc);
                                PaintLines(bg, new RectangleF(0, 0, area.Width, area.Height), l, 255, false, synced, t, pos, at, off, fmt);
                            }
                            bmpL = l; bmpAt = at; bmpOff = off; bmpW = bw; bmpH = bh; bmpScale = sc;
                        }
                        float cx = area.Left + area.Width / 2, cy = area.Top + area.Height / 2;
                        S.Blit(g, listBmp, new RectangleF(cx - area.Width * pop / 2, cy - area.Height * pop / 2, area.Width * pop, area.Height * pop), a);
                        return;
                    }
                    PaintLines(g, area, l, a, live, synced, t, pos, at, offset, fmt);
                }
            }

            void PaintLines(Graphics g, RectangleF area, Lyrics l, int a, bool live, bool synced, MediaTimeline t, double pos, int at, float offset, StringFormat fmt)
            {
                {
                    var st = g.Save();
                    g.SetClip(area, CombineMode.Intersect);
                    if (synced || !live) g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    float fade = 28 * S.Ds;
                    for (int i = 0; i < l.Lines.Length; i++)
                    {
                        float y = area.Top + tops[i] - offset, h = tops[i + 1] - tops[i];
                        if (y + h < area.Top || y > area.Bottom) continue;
                        // Faint towards the edges, except where the list starts or ends.
                        float mid = y + h / 2, edge = 1;
                        if (offset > scrollMin + 1) edge = Math.Min(edge, (mid - area.Top) / fade);
                        if (tops[l.Lines.Length] - offset > area.Height + 1) edge = Math.Min(edge, (area.Bottom - mid) / fade);
                        // 0 = resting, 1 = being sung; the change eases between the two.
                        float lit = 0;
                        if (synced && (i == at || i == at - 1))
                        {
                            float k = (float)LyricText.Ease((pos - l.Lines[at].Time) / LyricText.Slide);
                            lit = i == at ? k : 1 - k;
                        }
                        float level = synced ? LyricText.Dim + (1 - LyricText.Dim) * lit : 0.85f;
                        float scale = synced ? LyricText.Small + (1 - LyricText.Small) * lit : 1;
                        string line = synced ? LyricText.Shown(l.Lines[i].Text) : Typography.Safe(l.Lines[i].Text);
                        int la = (int)(a * level * Math.Max(0, Math.Min(1, edge)));
                        var one = g.Save();
                        g.TranslateTransform(area.Left, mid); g.ScaleTransform(scale, scale); g.TranslateTransform(-area.Left, -mid); // grows from its left edge
                        using (var b = new SolidBrush(IslandSheet.A(Color.White, la)))
                            g.DrawStringAA(line, LyricText.Fit(lyricFont, line), b, new RectangleF(area.Left, y, area.Width, h), fmt);
                        g.Restore(one);
                        // Tap a line to jump to it.
                        if (live && synced && t.CanSeek && y >= area.Top && y + h <= area.Bottom)
                        {
                            double time = l.Lines[i].Time;
                            S.AddHit(Rectangle.Round(new RectangleF(area.Left, y, area.Width, h)), () => { MediaFeed.Seek(time); handAt = -100; S.Changed(); });
                        }
                    }
                    g.Restore(st);
                }
            }
        }
    }
}
