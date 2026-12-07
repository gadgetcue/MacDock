// The expanded Now Playing card, laid out like iOS: large cover, title row with the lyrics switch, scrubber,
// favourite and transport, system volume, and a bottom row with shuffle, the sound output and repeat. Favourites
// are kept on this PC (DataDir\favorites.txt): the Windows media session has no way to like a track.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MacDock
{
    static class Favorites
    {
        static readonly string File_ = Path.Combine(AppPaths.DataDir, "favorites.txt");
        static HashSet<string> list; // one "title<tab>artist" per line

        static string Key(MediaInfo m) { return Clean(m.Title) + "\t" + Clean(m.Artist); }
        static string Clean(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }

        static HashSet<string> List
        {
            get
            {
                if (list != null) return list;
                list = new HashSet<string>();
                try { if (File.Exists(File_)) foreach (string line in File.ReadAllLines(File_, Encoding.UTF8)) if (line.Length > 0) list.Add(line); }
                catch (Exception e) { Program.Log("Favourites: " + e.Message); }
                return list;
            }
        }

        public static bool Has(MediaInfo m) { return List.Contains(Key(m)); }

        public static void Toggle(MediaInfo m)
        {
            string key = Key(m);
            if (!List.Remove(key)) List.Add(key);
            try { SettingsStore.WriteLines(File_, List.ToArray(), new UTF8Encoding(false)); }
            catch (Exception e) { Program.Log("Favourites: " + e.Message); }
        }
    }

    // The active sound outputs, read in the background.
    static class OutputList
    {
        public sealed class Snapshot { public List<KeyValuePair<string, string>> All; public string Default; }
        public static volatile Snapshot Current;
        static int readAt, reading;

        public static void Refresh(bool now)
        {
            if (!now && Current != null && unchecked(Environment.TickCount - readAt) < 3000) return;
            if (System.Threading.Interlocked.Exchange(ref reading, 1) == 1) return;
            Task.Run(() =>
            {
                try { string d; var all = Audio.Outputs(out d); Current = new Snapshot { All = all, Default = d }; }
                finally { readAt = Environment.TickCount; reading = 0; }
            });
        }

        public static void Choose(string id)
        {
            Snapshot s = Current;
            if (s != null) Current = new Snapshot { All = s.All, Default = id };
            readAt = Environment.TickCount;
            Task.Run(() => Audio.SetDefault(id));
        }
    }

    sealed partial class IslandForm
    {
        internal sealed partial class NowPlayingView
        {
            public override void Opened() { OutputList.Refresh(true); }

            Spring morph = new Spring(0); // 0: the large cover; 1: the lyrics layout
            bool morphPlaced, morphing;
            double morphT;
            Lyrics kept;     // stays on screen while it fades out
            string keptFor;

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                DrawMoving(g, p, a);
                DrawStill(g, p, a);
            }

            public override void DrawStill(Graphics g, RectangleF p, int a)
            {
                MediaInfo m = Feed.Media;
                if (m == null) { S.Button(g, new RectangleF(p.Left + p.Width / 2 - 70 * S.Ds, p.Top + p.Height / 2, 140 * S.Ds, 32 * S.Ds), "Play music", Color.White, a, MediaFeed.TogglePlayPause); return; }
                float s = S.Ds, left = p.Left + 28, w = p.Width - 56, cx = p.Left + p.Width / 2, bottom = p.Bottom;

                Scrubber(g, left, bottom - 166 * s, w, a);

                float ty = bottom - 102 * s;
                StarButton(g, cx - 150 * s, ty, m, a);
                Transport(g, cx - 80 * s, ty, "backward", 1.15f, a, MediaFeed.Previous);
                Transport(g, cx, ty, m.Playing ? "pause" : "play", 1.65f, a, MediaFeed.TogglePlayPause);
                Transport(g, cx + 80 * s, ty, "forward", 1.15f, a, MediaFeed.Next);

                Volume(g, left, bottom - 62 * s, w, a);
                ModeButtons(g, cx, bottom - 24 * s, a);
                OutputPill(g, cx, bottom - 24 * s, a);
            }

            void DrawMoving(Graphics g, RectangleF p, int a)
            {
                MediaInfo m = Feed.Media;
                Lyrics words = LyricsFeed.On ? LyricsFeed.For(m) : null;
                lyricArea = RectangleF.Empty;
                S.ScrollLimit(0);
                if (m == null) { kept = null; moving = morphing = false; S.Empty(g, p, "Nothing is playing", a); return; }
                OutputList.Refresh(false);
                bool has = words != null && words.Has && LayoutReady(g, words, p.Width - 56); // measured off the UI thread first
                if (has) { kept = words; keptFor = m.Title; }
                else if (keptFor != m.Title) kept = null;

                // The change between the two layouts, on a spring (about 350 ms, no bounce).
                double to = has ? 1 : 0, now = Clock, dt = morphing ? Math.Max(0.001, Math.Min(0.05, now - morphT)) : 0.008; // the first frame starts gently
                morphT = now;
                if (!morphPlaced) { morphPlaced = true; morph.Snap(to); }
                morph.Step(to, IslandTheme.PageSpring, 1.0, dt);
                morphing = !morph.IsSettled(to, 0.004);
                if (!morphing) morph.Snap(to);
                float k = (float)Math.Max(0, Math.Min(1, morph.Value));

                float s = S.Ds, left = p.Left + 28, w = p.Width - 56, cx = p.Left + p.Width / 2, bottom = p.Bottom;
                string note = has ? null : LyricNote(m);
                float titleTop = bottom - 222 * s, room = titleTop - 10 * s - (p.Top + 4 * s) - (note != null ? 20 * s : 0);
                float big = Math.Max(60 * s, Math.Min(w, room)), small = 52 * s;

                if (kept != null && k > 0.02f)
                {
                    // The list fades in and rises into place.
                    var area = RectangleF.FromLTRB(left, p.Top + 68 * s, left + w, bottom - 176 * s);
                    area.Y += (1 - k) * 14 * s; // a short rise, not a flight
                    bool settled = k > 0.999f;
                    DrawLines(g, area, kept, (int)(a * Late(k)), has && settled, !settled, 0.97f + 0.03f * k); // blits a cached bitmap while it moves
                }
                else moving = false;

                var box = Between(new RectangleF(cx - big / 2, p.Top + 4 * s, big, big), new RectangleF(left, p.Top + 6 * s, small, small), k);
                Cover(g, m, box, Mix(18 * s, 12 * s, k), a);
                S.AddHit(Rectangle.Round(box), MediaFeed.OpenPlaying);
                if (note != null && k < 0.5f) S.Say(g, note, S.Caption, S.Gray((int)(a * (1 - 2 * k))), new RectangleF(left, p.Top + 8 * s + big, w, 18 * s), StringAlignment.Center);
                float beside = left + small + 12 * s;
                if (!morphing && m.Art != null) { CoverLayers(m.Art, (int)Math.Ceiling(big * S.PixelScale)); CornerLayers(); } // ready before the first tap
                TitleRow(g, m, Mix(left, beside, k), Mix(titleTop, p.Top + 9 * s, k), Mix(w, left + w - beside, k), a);
            }

            // The list stays clear until the title has moved off it, then fades in.
            static float Late(float k) { float f = Math.Max(0, Math.Min(1, (k - 0.35f) / 0.65f)); return f * f; }

            static float Mix(float from, float to, float k) { return from + (to - from) * k; }
            static RectangleF Between(RectangleF a, RectangleF b, float k) { return new RectangleF(Mix(a.X, b.X, k), Mix(a.Y, b.Y, k), Mix(a.Width, b.Width, k), Mix(a.Height, b.Height, k)); }

            // Title and artist on the left, the lyrics switch on the right.
            void TitleRow(Graphics g, MediaInfo m, float x, float y, float w, int a)
            {
                float s = S.Ds, button = 32 * s;
                TitleText(g, m, x, y, w - button - 8 * s, a);
                S.AddHit(Rectangle.Round(new RectangleF(x, y, w - button - 8 * s, 43 * s)), MediaFeed.OpenPlaying);
                LyricsButton(g, x + w - button / 2, y + 22 * s, a);
            }

            void TitleText(Graphics g, MediaInfo m, float x, float y, float tw, int a)
            {
                float s = S.Ds;
                S.Say(g, m.Title ?? "", S.TitleFont, S.White(a), new RectangleF(x - 2 * s, y, tw + 2 * s, 24 * s));
                S.Say(g, m.Artist ?? "", S.Row, S.Gray(a), new RectangleF(x, y + 25 * s, tw, 18 * s));
            }

            // A speech bubble with quote marks, struck through while lyrics are off.
            void LyricsButton(Graphics g, float cx, float cy, int a)
            {
                float s = S.Ds;
                bool on = LyricsFeed.On;
                var r = new RectangleF(cx - 16 * s, cy - 16 * s, 32 * s, 32 * s);
                ButtonFace(g, cx, cy, a, on, !PressFx.On && r.Contains(S.Pointer));
                S.AddRoundHit(Rectangle.Round(r), () => { SetCfg.SetBool(LyricsFeed.Key, !on); S.Changed(); });
            }

            void ButtonFace(Graphics g, float cx, float cy, int a, bool on, bool hover)
            {
                float s = S.Ds;
                if (on || hover) S.Dot(g, IslandSheet.A(Color.FromArgb(on ? hover ? 66 : 44 : 36, 255, 255, 255), a), cx, cy, 32 * s);
                Color c = on ? S.White(a) : S.Gray(a);
                var st = g.Save();
                g.TranslateTransform(cx, cy); g.ScaleTransform(s, s);
                using (var pen = new Pen(c, IslandTheme.GlyphStroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                using (var bubble = Layered.RoundedRect(new RectangleF(-9, -8, 18, 13.5f), 4f))
                using (var fill = new SolidBrush(c))
                {
                    g.DrawPath(pen, bubble);
                    g.DrawLines(pen, new[] { new PointF(-4.5f, 5.5f), new PointF(-4.5f, 9), new PointF(-0.5f, 5.5f) });
                    foreach (float qx in new[] { -3.4f, 2.4f })
                    {
                        g.FillEllipse(fill, qx - 1.8f, -3.8f, 3.6f, 3.6f);
                        g.DrawLine(pen, qx + 1.2f, -1.6f, qx - 0.8f, 1.6f);
                    }
                    if (!on)
                        using (var gap = new Pen(Color.FromArgb(a, 0, 0, 0), 4f))
                        {
                            g.DrawLine(gap, -9.5f, -9.5f, 9.5f, 9.5f);
                            g.DrawLine(pen, -10, -9, 9, 10);
                        }
                }
                g.Restore(st);
            }

            void StarButton(Graphics g, float cx, float cy, MediaInfo m, int a)
            {
                float s = S.Ds;
                var r = new RectangleF(cx - 18 * s, cy - 18 * s, 36 * s, 36 * s);
                if (!PressFx.On && r.Contains(S.Pointer)) S.Dot(g, IslandSheet.A(Color.FromArgb(36, 255, 255, 255), a), cx, cy, 36 * s);
                bool on = Favorites.Has(m);
                var points = new PointF[10];
                for (int i = 0; i < 10; i++)
                {
                    double angle = -Math.PI / 2 + i * Math.PI / 5;
                    float radius = (i % 2 == 0 ? 10.5f : 4.6f) * s;
                    points[i] = new PointF(cx + (float)Math.Cos(angle) * radius, cy + 0.8f * s + (float)Math.Sin(angle) * radius);
                }
                if (on)
                    using (var b = new SolidBrush(IslandSheet.A(Tint, a))) g.FillPolygon(b, points);
                using (var pen = new Pen(on ? IslandSheet.A(Tint, a) : S.White(a), IslandTheme.GlyphStroke * s) { LineJoin = LineJoin.Round })
                    g.DrawPolygon(pen, points);
                S.AddRoundHit(Rectangle.Round(r), () => { Favorites.Toggle(m); S.Changed(); });
            }

            // The current output device; a tap lists the others.
            void OutputPill(Graphics g, float cx, float cy, int a)
            {
                OutputList.Snapshot o = OutputList.Current;
                if (o == null || o.All.Count == 0) return;
                string name = o.All.Where(d => d.Key == o.Default).Select(d => d.Value).FirstOrDefault() ?? "Sound output";
                float s = S.Ds, tw = Math.Min(150 * s, g.MeasureString(Typography.Safe(name), S.Caption).Width + 2), pw = tw + 46 * s;
                var r = new RectangleF(cx - pw / 2, cy - 15 * s, pw, 30 * s);
                S.Round(g, r, r.Height / 2, IslandSheet.A(Color.FromArgb(!PressFx.On && r.Contains(S.Pointer) ? 66 : 36, 255, 255, 255), a));
                IslandSharp.Cc(g, "speakerwave", r.Left + 20 * s, cy, 0.75f * s, S.White(a));
                S.Say(g, name, S.Caption, S.White(a), new RectangleF(r.Left + 33 * s, r.Top, tw + 4 * s, r.Height));
                S.AddRoundHit(Rectangle.Round(r), () => S.Show(new SoundOutputView()));
            }
        }

        internal sealed class SoundOutputView : SheetView
        {
            public override string Title { get { return "Sound Output"; } }
            public override string Symbol { get { return "music"; } }
            public override Color Tint { get { return SysPink; } }
            public override int RefreshMs { get { return 500; } }
            public override void Opened() { OutputList.Refresh(true); }
            public override void Back() { S.Show(new NowPlayingView()); }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                OutputList.Refresh(false);
                OutputList.Snapshot o = OutputList.Current;
                if (o == null) return;
                float s = S.Ds, left = p.Left + IslandTheme.CardInset, w = p.Width - 2 * IslandTheme.CardInset, rowH = 44 * s;
                float top = p.Top + 6 * s, y = top - S.Scroll;
                S.ScrollLimit((o.All.Count + 1) * (rowH + 6 * s) - (p.Height - 12 * s));
                var st = g.Save();
                g.SetClip(new RectangleF(left, top, w, p.Bottom - top - 4 * s), CombineMode.Intersect);
                foreach (var d in o.All)
                {
                    var r = new RectangleF(left, y, w, rowH);
                    bool current = d.Key == o.Default;
                    S.Round(g, r, IslandTheme.CardRadius * s / 1.6f, IslandSheet.A(Color.FromArgb(!PressFx.On && r.Contains(S.Pointer) ? 44 : 22, 255, 255, 255), a));
                    S.Say(g, d.Value, S.Row, S.White(a), new RectangleF(r.Left + 14 * s, r.Top, r.Width - 52 * s, r.Height));
                    if (current)
                        using (var pen = new Pen(IslandSheet.A(Tint, a), 2.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        {
                            float x = r.Right - 22 * s, cy = r.Top + r.Height / 2;
                            g.DrawLines(pen, new[] { new PointF(x - 6 * s, cy), new PointF(x - 2 * s, cy + 4.5f * s), new PointF(x + 6 * s, cy - 5 * s) });
                        }
                    string id = d.Key;
                    if (y >= top - 1 && y + rowH <= p.Bottom) S.AddHit(Rectangle.Round(r), () => { OutputList.Choose(id); S.Changed(); });
                    y += rowH + 6 * s;
                }
                var more = new RectangleF(left, y, w, rowH);
                S.Say(g, "Sound settings…", S.Caption, S.Gray(a), more, StringAlignment.Center);
                if (y >= top - 1 && y + rowH <= p.Bottom) S.AddHit(Rectangle.Round(more), () => S.CloseThen(() => SetUi.OpenTarget("ms-settings:sound")));
                g.Restore(st);
            }
        }
    }
}
