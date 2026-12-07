// Now Playing: album art, scrubber, transport buttons and an audio visualizer for whatever app owns the Windows
// media session (SMTC). The visualizer follows the real output peak level (Core Audio meter).

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    sealed class MediaTimeline
    {
        public double Position, Duration, Start; // seconds
        public DateTime UpdatedUtc;
        public bool Playing, CanSeek;

        public double Now
        {
            get
            {
                double p = Position;
                if (Playing) p += Math.Max(0, (DateTime.UtcNow - UpdatedUtc).TotalSeconds);
                return Math.Max(0, Math.Min(Duration, p));
            }
        }
    }

    static partial class MediaFeed
    {
        public static volatile MediaTimeline Timeline;
        static volatile MediaTimeline seeked; // shown until the app reports a position newer than our seek

        // Called from Poll (background thread) with the current session.
        static MediaTimeline ReadTimeline(object s, bool playing)
        {
            try
            {
                object t = Rt.Call(s, "GetTimelineProperties");
                TimeSpan start = (TimeSpan)Rt.Get(t, "StartTime"), end = (TimeSpan)Rt.Get(t, "EndTime"), pos = (TimeSpan)Rt.Get(t, "Position");
                var updated = (DateTimeOffset)Rt.Get(t, "LastUpdatedTime");
                double dur = (end - start).TotalSeconds;
                if (dur < 1) return null; // live streams and apps that report no timeline
                bool seek = false;
                try { seek = (bool)Rt.Get(Rt.Get(Rt.Call(s, "GetPlaybackInfo"), "Controls"), "IsPlaybackPositionEnabled"); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                DateTime u = updated.UtcDateTime;
                if (u.Year < 2000 || u > DateTime.UtcNow) u = DateTime.UtcNow;
                MediaTimeline k = seeked;
                if (k != null && u < k.UpdatedUtc && (DateTime.UtcNow - k.UpdatedUtc).TotalSeconds < 8)
                    return new MediaTimeline { Position = k.Position, Duration = dur, Start = start.TotalSeconds, UpdatedUtc = k.UpdatedUtc, Playing = playing, CanSeek = seek };
                return new MediaTimeline { Position = (pos - start).TotalSeconds, Duration = dur, Start = start.TotalSeconds, UpdatedUtc = u, Playing = playing, CanSeek = seek };
            }
            catch { return null; }
        }

        public static void Seek(double secondsFromStart)
        {
            object s = session;
            MediaTimeline t = Timeline;
            if (s == null || t == null) return;
            long ticks = TimeSpan.FromSeconds(t.Start + secondsFromStart).Ticks;
            Timeline = seeked = new MediaTimeline { Position = secondsFromStart, Duration = t.Duration, Start = t.Start, UpdatedUtc = DateTime.UtcNow, Playing = t.Playing, CanSeek = t.CanSeek };
            Task.Run(() => { try { Rt.Call(s, "TryChangePlaybackPositionAsync", ticks); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
        }
    }

    // Peak level of the default output device, 0..1.
    static class OutputMeter
    {
        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMeter { [PreserveSig] int GetPeakValue(out float peak); }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnum { [PreserveSig] int EnumAudioEndpoints(int f, int m, out IntPtr d); [PreserveSig] int GetDefaultAudioEndpoint(int f, int r, out IDev d); }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDev { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }

        static IMeter meter;
        static DateTime fetched = DateTime.MinValue;

        public static float Peak()
        {
            try
            {
                if (meter == null || (DateTime.Now - fetched).TotalSeconds > 5)
                {
                    if (meter == null && (DateTime.Now - fetched).TotalSeconds < 2) return -1;
                    meter = null; fetched = DateTime.Now;
                    var en = (IEnum)CoreAudio.NewEnumerator();
                    IDev dev;
                    if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev == null) return -1;
                    Guid iid = typeof(IMeter).GUID;
                    object o;
                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return -1;
                    meter = (IMeter)o;
                }
                float p;
                if (meter.GetPeakValue(out p) != 0) { meter = null; return -1; }
                return p;
            }
            catch { meter = null; return -1; }
        }
    }

    sealed partial class IslandForm
    {
        const int VisBars = 5;
        readonly float[] vis = new float[VisBars];
        double visAt, peakAt;
        float visPeak;
        Bitmap tintFor;
        Color tint = Color.White;
        Rectangle scrubRect;
        bool scrubbing;
        double scrubAt; // 0..1 while dragging
        bool dragDirty; // a slider value changed: repaint on the next frame

        int MediaCardH { get { MediaTimeline t = MediaFeed.Timeline; return (int)((t != null ? 90 : 74) * Ds) + 6; } }

        // The bars take their colour from the album art, as on iOS.
        Color ArtTint()
        {
            Bitmap art = Feed.Media == null ? null : Feed.Media.Art;
            if (art == tintFor) return tint;
            tintFor = art; tint = Color.White;
            if (art == null) return tint;
            try
            {
                using (var small = new Bitmap(8, 8))
                {
                    using (var g = Graphics.FromImage(small)) g.DrawImage(art, 0, 0, 8, 8);
                    double r = 0, gr = 0, b = 0, w = 0;
                    for (int y = 0; y < 8; y++)
                        for (int x = 0; x < 8; x++)
                        {
                            Color c = small.GetPixel(x, y);
                            double k = 0.05 + c.GetSaturation() * c.GetBrightness();
                            r += c.R * k; gr += c.G * k; b += c.B * k; w += k;
                        }
                    r /= w; gr /= w; b /= w;
                    double max = Math.Max(1, Math.Max(r, Math.Max(gr, b))), lift = 245 / max;
                    tint = Color.FromArgb((int)Math.Min(255, r * lift), (int)Math.Min(255, gr * lift), (int)Math.Min(255, b * lift));
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return tint;
        }

        void DrawVisualizer(Graphics g, RectangleF r, int alpha)
        {
            bool playing = Feed.Media != null && Feed.Media.Playing;
            double t = IslandTime.Now, step = Math.Max(0, Math.Min(0.05, t - visAt));
            visAt = t;
            if (t - peakAt >= 0.025) { peakAt = t; visPeak = playing ? OutputMeter.Peak() : 0; }
            float peak = visPeak < 0 ? 0.5f : visPeak; // no meter: plain animation
            double level = playing ? 0.35 + 0.65 * Math.Pow(Math.Min(1, peak), 0.5) : 0; // quiet passages still move
            // The same attack and release per 25 ms, spread over however many frames fit in it.
            float rise = (float)(1 - Math.Pow(0.4, step / 0.025)), fall = (float)(1 - Math.Pow(0.75, step / 0.025));
            for (int i = 0; i < VisBars; i++)
            {
                double wob = 0.35 + 0.65 * Math.Abs(Math.Sin(t * (5.3 + i * 1.7) + i * 2.1));
                double mid = 1 - Math.Abs(i - (VisBars - 1) / 2.0) * 0.16;
                float target = (float)(level * wob * mid);
                vis[i] += (target - vis[i]) * (target > vis[i] ? rise : fall);
                if (playing || vis[i] > 0.01f) loopDrawn = true;
            }
            float slot = r.Width / VisBars, bw = Math.Max(2f, slot * 0.58f);
            using (var b = new SolidBrush(A(ArtTint(), alpha)))
                for (int i = 0; i < VisBars; i++)
                {
                    float h = Math.Max(bw, vis[i] * r.Height);
                    var bar = new RectangleF(r.Left + i * slot, r.Top + (r.Height - h) / 2f, bw, h);
                    using (var path = Layered.RoundedRect(bar, bw / 2f)) g.FillPath(b, path);
                }
        }

        void DrawArt(Graphics g, RectangleF r, float radius, int alpha)
        {
            Bitmap bmp = Feed.Media == null ? null : Feed.Media.Art;
            using (var path = Layered.RoundedRect(r, radius))
            {
                if (bmp != null)
                {
                    // A texture brush gives anti-aliased rounded corners (a clip would not).
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetColorMatrix(new ColorMatrix { Matrix33 = alpha / 255f });
                        int side = Math.Min(bmp.Width, bmp.Height);
                        using (var scaled = new Bitmap(Math.Max(1, (int)(r.Width * IslandCfg.Scale) + 1), Math.Max(1, (int)(r.Height * IslandCfg.Scale) + 1), PixelFormat.Format32bppPArgb))
                        {
                            using (var sg = Graphics.FromImage(scaled))
                            {
                                sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                ia.SetWrapMode(WrapMode.TileFlipXY);
                                sg.DrawImage(bmp, new Rectangle(0, 0, scaled.Width, scaled.Height), (bmp.Width - side) / 2, (bmp.Height - side) / 2, side, side, GraphicsUnit.Pixel, ia);
                            }
                            using (var tb = new TextureBrush(scaled))
                            {
                                tb.TranslateTransform(r.Left, r.Top);
                                tb.ScaleTransform(1 / IslandCfg.Scale, 1 / IslandCfg.Scale);
                                g.FillPath(tb, path);
                            }
                        }
                    }
                }
                else
                {
                    using (var fb = new SolidBrush(A(Color.FromArgb(46, 255, 255, 255), alpha))) g.FillPath(fb, path);
                    var cen = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    using (var wb = new SolidBrush(A(Color.White, alpha))) g.DrawStringAA("♫", bodyFont, wb, new RectangleF(r.X, r.Y, r.Width, r.Height + 1), cen);
                }
            }
        }

        void DrawMediaCard(Graphics g, RectangleF pill, float y, Brush white, Brush gray, StringFormat left, int alpha)
        {
            MediaInfo m = Feed.Media;
            MediaTimeline t = MediaFeed.Timeline;
            var card = new RectangleF(pill.Left + IslandTheme.CardInset, pill.Top + y + 2, pill.Width - 2 * IslandTheme.CardInset, MediaCardH - 8);
            DrawCard(g, card, alpha);

            float art = 36 * Ds, ax = card.Left + 10, ay = card.Top + 6 * Ds;
            DrawArt(g, new RectangleF(ax, ay, art, art), 9 * Ds, alpha);
            float tx = ax + art + 10 * Ds, visW = 28 * Ds, tw = card.Right - tx - visW - 18;
            DrawRich(g, Typography.Safe(m.Title ?? ""), Typography.FontFor(boldFont, Typography.Safe(m.Title ?? "")), white, new RectangleF(tx, ay, tw, 20 * Ds), left);
            DrawRich(g, Typography.Safe(m.Artist ?? ""), Typography.FontFor(nameFont, Typography.Safe(m.Artist ?? "")), gray, new RectangleF(tx, ay + 18 * Ds, tw, 18 * Ds), left);
            hits.Add(new Hit { Rect = Rectangle.Round(new RectangleF(ax, ay, tx + tw - ax, art)), Click = () => ExpandCard("media"), Expands = "media" }); // the full view's cover opens the app
            DrawVisualizer(g, new RectangleF(card.Right - 10 - visW, ay + art / 2f - 10 * Ds, visW, 20 * Ds), alpha);

            float cy = ay + art + 2 * Ds;
            scrubRect = Rectangle.Empty;
            if (t != null)
            {
                float lab = Math.Max(42 * Ds, (float)Math.Ceiling(g.MeasureString("-" + Elapsed(t.Duration), nameFont).Width) + 2), lh = 18 * Ds, bx = card.Left + 10 + lab, bw = card.Width - 20 - 2 * lab, mid = cy + lh / 2f;
                double pos = scrubbing ? scrubAt * t.Duration : t.Now, frac = Math.Max(0, Math.Min(1, pos / t.Duration));
                var fmtL = new StringFormat(left);
                var fmtR = new StringFormat(left) { Alignment = StringAlignment.Far };
                g.DrawStringAA(Elapsed(pos), nameFont, gray, new RectangleF(card.Left + 10, cy, lab, lh), fmtL);
                g.DrawStringAA("-" + Elapsed(t.Duration - pos), nameFont, gray, new RectangleF(card.Right - 10 - lab, cy, lab, lh), fmtR);
                float th = (scrubbing ? 9 : 5) * Ds;
                var track = new RectangleF(bx, mid - th / 2f, bw, th);
                using (var path = Layered.RoundedRect(track, th / 2f))
                using (var tb = new SolidBrush(A(Color.FromArgb(56, 255, 255, 255), alpha))) g.FillPath(tb, path);
                float fw = (float)(bw * frac);
                if (fw > 1)
                    using (var path = Layered.RoundedRect(new RectangleF(bx, track.Top, Math.Max(th, fw), th), th / 2f))
                    using (var fb = new SolidBrush(A(Color.FromArgb(scrubbing ? 255 : 210, 255, 255, 255), alpha))) g.FillPath(fb, path);
                if (t.CanSeek) scrubRect = new Rectangle((int)bx, (int)(mid - 10 * Ds), (int)bw, (int)(20 * Ds));
                cy += lh - 2 * Ds;
            }

            float by = cy + 14 * Ds, mx = card.Left + card.Width / 2f;
            MediaButton(g, mx - 52 * Ds, by, "backward", 0.8f, alpha, MediaFeed.Previous);
            MediaButton(g, mx, by, m.Playing ? "pause" : "play", 0.95f, alpha, MediaFeed.TogglePlayPause);
            MediaButton(g, mx + 52 * Ds, by, "forward", 0.8f, alpha, MediaFeed.Next);
        }

        void MediaButton(Graphics g, float cx, float cy, string glyph, float scale, int alpha, Action click)
        {
            var r = new Rectangle((int)(cx - 20 * Ds), (int)(cy - 15 * Ds), (int)(40 * Ds), (int)(30 * Ds));
            hits.Add(new Hit { Rect = r, Click = click });
            if (!PressFx.On && r.Contains(PointToClient(Cursor.Position))) // else PressFx lays the one highlight
                using (var path = Layered.RoundedRect(r, 10 * Ds))
                using (var b = new SolidBrush(A(Color.FromArgb(34, 255, 255, 255), alpha))) g.FillPath(b, path);
            IslandGlyphs.DrawSharp(g, glyph, cx, cy, scale * Ds * 0.85f, A(Color.White, alpha));
        }

        // ---------- scrubbing ----------

        bool ScrubMouseDown(MouseEventArgs e)
        {
            if (mode != Mode.Panel || scrubRect.IsEmpty || !scrubRect.Contains(e.Location) || MediaFeed.Timeline == null) return false;
            scrubbing = true;
            ScrubTo(e.X);
            Wake();
            return true;
        }

        bool ScrubMouseMove(MouseEventArgs e)
        {
            return scrubbing; // Step() follows the pointer once per frame
        }

        bool ScrubMouseUp(MouseEventArgs e)
        {
            if (!scrubbing) return false;
            scrubbing = false;
            MediaTimeline t = MediaFeed.Timeline;
            if (t != null) MediaFeed.Seek(scrubAt * t.Duration);
            Redraw();
            return true;
        }

        void ScrubTo(int x)
        {
            if (scrubRect.Width <= 0) return;
            lastHover = DateTime.Now;
            double at = Math.Max(0, Math.Min(1, (x - scrubRect.Left) / (double)scrubRect.Width));
            if (at == scrubAt) return;
            scrubAt = at;
            dragDirty = true;
        }
    }
}
