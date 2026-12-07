// Control Center's Now Playing card expanded in place: a click on the card body grows it over the other tiles into a full
// player (cover, scrubber, transport, volume, sound output). Same media session data as the collapsed card and the Island.
// The Sound card expands the same way into a macOS-style Sound panel (volume, output devices, Sound Settings).
// Everything that moves is cached: a frame blends ready surfaces and only redraws the card's glass and the cover.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // The playing app's name and icon, read once per app on its own STA thread.
    static class MediaSource
    {
        public sealed class App { public string Name; public Bitmap Icon; }
        static readonly Dictionary<string, App> known = new Dictionary<string, App>();

        public static App Get(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (Generic(id)) { string site = Site(); if (site != null) id = Web + site; } // a web app is named after its site
            lock (known)
            {
                App a;
                if (known.TryGetValue(id, out a)) return a;
                known[id] = a = new App { Name = Pretty(id) };
                var t = new System.Threading.Thread(() => Read(id)) { IsBackground = true };
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
                return a;
            }
        }

        // Browsers and web views report their own name, whatever site is playing; the window title says which it is.
        const string Web = "web:";
        static readonly string[] Browsers = { "msedgewebview2", "msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "aerobrowser", "aero browser" };
        static readonly string[] Sites = { "YouTube Music", "YouTube", "Spotify", "Apple Music", "SoundCloud", "Amazon Music", "JioSaavn", "Gaana", "Deezer", "TIDAL", "Netflix", "Prime Video", "Twitch", "Vimeo" };
        static string lastSite; static int siteAt = Environment.TickCount - 60000;

        static bool Generic(string id)
        {
            string s = id.ToLowerInvariant();
            return Browsers.Any(b => s == b || s == b + ".exe" || s.EndsWith("." + b));
        }

        // A browser or web view, which reports its own id for every site; and the site it is playing, if known.
        public static bool IsBrowser(string id) { return Generic(id); }
        public static string SiteNow() { return Site(); }

        // True when the Start menu's app list can open this id.
        public static bool Installed(string id)
        {
            try
            {
                Type type = Type.GetTypeFromProgID("Shell.Application");
                object folder = type.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, Activator.CreateInstance(type), new object[] { "shell:AppsFolder" });
                return folder.GetType().InvokeMember("ParseName", System.Reflection.BindingFlags.InvokeMethod, null, folder, new object[] { id }) != null;
            }
            catch { return false; }
        }

        delegate bool EachWindow(IntPtr window, IntPtr state);
        [DllImport("user32.dll")] static extern bool EnumWindows(EachWindow each, IntPtr state);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);

        // The known site in the title of the window showing the track; failing that, the only known site open. Kept while
        // that window is hidden or on another page.
        static string Site()
        {
            if (unchecked(Environment.TickCount - siteAt) < 1000) return lastSite;
            siteAt = Environment.TickCount;
            MediaInfo m = Feed.Media;
            string track = m == null ? null : m.Title, byTrack = null;
            var open = new List<string>();
            var text = new System.Text.StringBuilder(300);
            EnumWindows((h, p) =>
            {
                if (!IsWindowVisible(h)) return true;
                text.Length = 0;
                if (Win32.GetWindowText(h, text, text.Capacity) == 0) return true;
                string title = text.ToString();
                string[] parts = title.Split(new[] { " | ", " - ", " – ", " — " }, StringSplitOptions.RemoveEmptyEntries);
                string site = Sites.FirstOrDefault(n => parts.Any(x => x.Trim().Equals(n, StringComparison.OrdinalIgnoreCase)));
                if (site == null) return true;
                if (!open.Contains(site)) open.Add(site);
                if (!string.IsNullOrEmpty(track) && title.IndexOf(track, StringComparison.OrdinalIgnoreCase) >= 0) byTrack = site;
                return true;
            }, IntPtr.Zero);
            if (byTrack != null) lastSite = byTrack;
            else if (open.Count == 1) lastSite = open[0];
            return lastSite;
        }

        // The installed web app with the site's name, for its icon.
        static string AppIdByName(string name, Type type, object folder)
        {
            const System.Reflection.BindingFlags Get = System.Reflection.BindingFlags.GetProperty, Call = System.Reflection.BindingFlags.InvokeMethod;
            object items = folder.GetType().InvokeMember("Items", Call, null, folder, null);
            int count = (int)items.GetType().InvokeMember("Count", Get, null, items, null);
            for (int i = 0; i < count; i++)
            {
                object it = items.GetType().InvokeMember("Item", Call, null, items, new object[] { i });
                if (name.Equals(it.GetType().InvokeMember("Name", Get, null, it, null) as string, StringComparison.OrdinalIgnoreCase))
                    return it.GetType().InvokeMember("Path", Get, null, it, null) as string;
            }
            return null;
        }

        static string Pretty(string id)
        {
            if (id.StartsWith(Web)) return id.Substring(Web.Length);
            string s = id;
            int i = s.IndexOf('!'); if (i > 0) s = s.Substring(0, i);
            i = s.IndexOf('_'); if (i > 0) s = s.Substring(0, i);
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            i = s.LastIndexOf('.'); if (i >= 0 && i < s.Length - 1) s = s.Substring(i + 1);
            if (s.Equals("MSEdge", StringComparison.OrdinalIgnoreCase)) return "Microsoft Edge";
            if (s.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return "Google Chrome";
            if (s.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase)) return "Web Player";
            return s.Length == 0 ? "Media" : char.ToUpper(s[0]) + s.Substring(1);
        }

        static void Read(string id)
        {
            string name = null; Bitmap icon = null;
            try
            {
                Type type = Type.GetTypeFromProgID("Shell.Application");
                object shell = Activator.CreateInstance(type);
                object folder = type.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { "shell:AppsFolder" });
                string app = id.StartsWith(Web) ? AppIdByName(id.Substring(Web.Length), type, folder) : id;
                object item = app == null ? null : folder.GetType().InvokeMember("ParseName", System.Reflection.BindingFlags.InvokeMethod, null, folder, new object[] { app });
                if (item != null)
                {
                    name = (string)item.GetType().InvokeMember("Name", System.Reflection.BindingFlags.GetProperty, null, item, null);
                    icon = ShellIcons.Load(ShellIcons.AppsFolderPrefix + app, 64);
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            if (icon == null && id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                try
                {
                    Process[] running = Process.GetProcessesByName(id.Substring(0, id.Length - 4));
                    if (running.Length > 0)
                        using (Icon ic = Icon.ExtractAssociatedIcon(running[0].MainModule.FileName)) icon = ic.ToBitmap();
                    foreach (Process p in running) p.Dispose();
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            lock (known)
                known[id] = new App { Name = string.IsNullOrEmpty(name) ? Pretty(id) : name, Icon = icon };
        }
    }

    sealed partial class GlassPanel
    {
        sealed class MediaView
        {
            public PanelRow Row;
            public bool Sound;              // the Sound panel rather than the player
            public bool Display;            // the Display panel (CcDisplay.cs)
            public string Sheet;            // a tile's list (CcSheet.cs)
            public List<PanelRow> SheetRows, Pending;
            public int Scroll, ScrollMax;
            public bool Slides { get { return Sound || Display || Sheet != null; } } // not the player: no cover art
            public List<PanelRow> Screens;
            public readonly List<DisplayBar> Bars = new List<DisplayBar>();
            public int Dragging = -1, SwitchedAt = Environment.TickCount - 60000, Warmth = -1;
            public bool Dark, Light;
            public bool? Night;
            public Rectangle Card, Full;    // the collapsed card and the expanded one, in window pixels
            public int OldHeight;
            public Spring K = new Spring(0);
            public double Goal = 1, List, ListGoal;
            public bool Moving = true, Started;
            public Surface Others, Mini, Body, Devices, Cover, CoverHalf, Glass, Tint;
            public Bitmap ArtOf;
            public int ArtSide;
            public readonly List<KeyValuePair<Rectangle, Action>> Hits = new List<KeyValuePair<Rectangle, Action>>();
            public Rectangle Scrub, Volume, ArtBox;
            public bool Scrubbing, Voluming, WasDown = true, WasEscape;
            public double ScrubAt, Level;
            public int Hover = -1, PolledAt;
            public string Seen;
            // frame log of the running transition
            public long Last; public int Frames, Late; public double MaxGap, MaxDraw;

            public void Dispose()
            {
                foreach (Surface s in new[] { Others, Mini, Body, Devices, Cover, CoverHalf, Glass, Tint }) if (s != null) s.Dispose();
            }
        }

        MediaView media;
        bool mediaBare;   // DrawGlassMedia: text and buttons only (the glass and the cover move separately)
        bool mediaFlat;   // the panel is closing with the player open: "content" holds that picture

        readonly List<GlassShape> playerShapes = new List<GlassShape>();

        void MediaDispose()
        {
            if (media == null) return;
            if (media.Sheet == "share") ShareCard.Leave();
            media.Dispose(); media = null;
        }

        static bool IsSoundCard(PanelRow r) { return r.Card && r.Key == "sound"; }

        // The part of the Sound or Display card that opens its panel (the rest of it drags the slider).
        bool CardOpens(PanelRow r, Point p)
        {
            return (IsSoundCard(r) || IsDisplayCard(r)) && r.DragId == null && r.Rect.Contains(p) && (r.ExtraRect.Contains(p) || p.Y < Track(r).Top - Sx(8));
        }

        // Test hook ("@ccmedia:expand|outputs|sound|display|collapse" in click.trigger).
        internal static void MediaTrigger(string what)
        {
            GlassPanel p = Application.OpenForms.OfType<GlassPanel>().LastOrDefault(f => f.glass && !f.closing);
            if (p == null) { Program.Log("CC media: no Control Center open"); return; }
            if (what.StartsWith("sheet-")) { PanelRow r = p.rows.FirstOrDefault(x => SheetOf(x) == what.Substring(6)); if (r != null) p.ExpandSheet(r); else Program.Log("CC sheet: no tile for " + what); }
            else if (what == "expand") { PanelRow r = p.rows.FirstOrDefault(x => x.Kind == RowKind.Media); if (r != null) p.ExpandMedia(r); }
            else if (what == "sound") { PanelRow r = p.rows.FirstOrDefault(IsSoundCard); if (r != null) p.ExpandMedia(r); }
            else if (what == "display") { PanelRow r = p.rows.FirstOrDefault(IsDisplayCard); if (r != null) p.ExpandMedia(r); }
            else if (p.media == null) return;
            else if (what == "outputs") p.ShowOutputs(true);
            else p.CollapseMedia();
        }

        void ExpandMedia(PanelRow row, string sheet = null)
        {
            if (!glass || closing || Opening || CcEditor.Active || !IsHandleCreated) return;
            if (media != null) { media.Goal = 1; MediaMove(); return; }
            var v = media = new MediaView { Row = row, Card = row.Rect, OldHeight = Height, Sound = IsSoundCard(row), Display = IsDisplayCard(row), Sheet = sheet };
            if (sheet != null) v.SheetRows = Panels.SheetFirst(sheet, this);
            if (v.Display)
            {
                v.Screens = rows.Where(IsDisplayCard).ToList();
                v.Light = Theme.Light;
                DisplayRead();
                if (NightLight.NeedsRead) System.Threading.Tasks.Task.Run(() => NightLight.ReadActual());
            }
            int w = panelWidth, side = Math.Min(w - Sx(56), Sx(224));
            int devices = OutputList.Current == null ? 4 : Math.Max(1, Math.Min(8, OutputList.Current.All.Count));
            int h = sheet != null ? SheetHeight(v.SheetRows) : v.Display ? DisplayHeight(v.Screens.Count, v.Warmth >= 0) : v.Sound ? Sx(122) + devices * Sx(48) + Sx(52) : Sx(52) + side + Sx(212);
            v.Full = new Rectangle(Gutter, Gutter, w, h);
            v.ArtBox = new Rectangle(v.Full.Left + (w - side) / 2, v.Full.Top + Sx(52), side, side);
            v.ArtSide = side;
            OutputList.Refresh(true);

            // The other tiles, without this card.
            v.Mini = new Surface(v.Card.Width, v.Card.Height);
            mediaBare = true;
            using (Graphics g = v.Mini.Begin())
            {
                MediaPrepare(g);
                g.TranslateTransform(-v.Card.X, -v.Card.Y);
                if (sheet != null) { } else if (v.Slides) DrawGlassSlider(g, row, false); else DrawGlassMedia(g, row, false);
            }
            mediaBare = false;
            if (sheet != null) DrawSheetMini();
            hover = -1; RenderContent();
            int height = Math.Max(Height, v.Full.Bottom + Gutter);
            v.Others = new Surface(Width, Height);
            using (Graphics g = v.Others.Begin())
            {
                g.DrawImageUnscaled(content, 0, 0);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.FillRectangle(Brushes.Transparent, v.Card);
            }
            if (height != Height)
            {
                Height = height;
                if (surface != null) { surface.Dispose(); surface = null; }
                onSurface = null;
            }
            MediaGlass();
            MediaArt();
            MediaRender();
            MediaMove();
        }

        void CollapseMedia()
        {
            MediaView v = media;
            if (v == null || v.Goal == 0) return;
            v.Goal = 0; v.Scrubbing = v.Voluming = false; v.Dragging = -1; Capture = false;
            v.List = v.ListGoal = 0;
            v.Hover = -1;
            if (v.Sheet != null) { v.Pending = null; SheetMirror(); }
            if (v.Display || (v.Sound && v.Level >= 0)) // the small card shows the value chosen in the panel
            {
                if (v.Sound) v.Row.Value = v.Level;
                else // the other screens' cards and the switch tiles changed too
                {
                    RenderContent();
                    v.Others.Clear(new Rectangle(0, 0, v.Others.Width, v.Others.Height));
                    using (Graphics g = v.Others.Begin())
                    {
                        g.DrawImageUnscaled(content, 0, 0);
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.FillRectangle(Brushes.Transparent, v.Card);
                    }
                }
                v.Mini.Clear(new Rectangle(0, 0, v.Mini.Width, v.Mini.Height));
                mediaBare = true;
                using (Graphics g = v.Mini.Begin())
                {
                    MediaPrepare(g);
                    g.TranslateTransform(-v.Card.X, -v.Card.Y);
                    DrawGlassSlider(g, v.Row, false);
                }
                mediaBare = false;
            }
            MediaRender();
            MediaMove();
        }

        void MediaMove()
        {
            media.Moving = true; media.Started = false; media.Last = 0; media.Frames = media.Late = 0; media.MaxGap = media.MaxDraw = 0;
            PopAnim.Touch();
            clock.Reset();
            if (!vd.Active) { timer.Stop(); vd.Wake(); }
        }

        void ShowOutputs(bool on)
        {
            if (media == null || media.Goal == 0 || media.Slides) return;
            if (on) OutputList.Refresh(true);
            media.ListGoal = on ? 1 : 0;
            media.Hover = -1;
            MediaRender();
            MediaMove();
        }

        // One animation step; true while the card or the output list is still moving.
        bool StepMedia(double dt)
        {
            MediaView v = media;
            if (v == null || closing || !v.Moving) return false;
            long began = Stopwatch.GetTimestamp();
            double step = v.Started ? vd.Frame(dt) : vd.Dt;
            v.Started = true;
            PopAnim.Touch();
            v.K.Step(v.Goal, v.Goal > 0 ? 24 : 28, v.Goal > 0 ? 0.82 : 0.95, step);
            v.List += (v.ListGoal - v.List) * (1 - Math.Exp(-step * 18));
            bool listDone = Math.Abs(v.ListGoal - v.List) < 0.005;
            if (listDone) v.List = v.ListGoal;
            bool settled = (Motion.Reduced || v.K.IsSettled(v.Goal, 0.0015)) && listDone;
            if (settled || Motion.Reduced) { v.K.Snap(v.Goal); v.List = v.ListGoal; settled = true; }
            v.Moving = !settled;
            bool gone = settled && v.Goal == 0;
            if (!gone) Compose();
            long now = Stopwatch.GetTimestamp();
            double refresh = vd.Dt * 1000, draw = (now - began) * 1000.0 / Stopwatch.Frequency;
            v.MaxDraw = Math.Max(v.MaxDraw, draw);
            if (v.Last != 0)
            {
                double gap = (now - v.Last) * 1000.0 / Stopwatch.Frequency;
                v.MaxGap = Math.Max(v.MaxGap, gap);
                if (gap > refresh * 1.5) v.Late++;
            }
            v.Last = now; v.Frames++;
            if (settled)
                Program.Log(string.Format((v.Sheet != null ? "CC " + v.Sheet : v.Display ? "CC display" : v.Sound ? "CC sound" : "CC media") + " {0}: {1} frames, late {2}, longest gap {3:0.0} ms, slowest frame {4:0.0} ms, refresh {5:0.0} ms",
                    v.Goal == 0 ? "collapse" : v.ListGoal > 0 ? "outputs" : "expand", v.Frames, v.Late, v.MaxGap, v.MaxDraw, refresh));
            if (gone)
            {
                int old = v.OldHeight;
                MediaDispose();
                if (Height != old) { Height = old; if (surface != null) { surface.Dispose(); surface = null; } }
                onSurface = null;
                RenderContent(); Compose();
                return false;
            }
            if (settled && v.Pending != null && v.Goal > 0) SheetSet(v.Pending);
            return v.Moving;
        }

        // The panel is closing: freeze what is on screen so the usual close animation shows it.
        void MediaBeforeClose()
        {
            if (media == null) return;
            if (surface == null) surface = new Surface(Width, Height);
            ComposeMedia();
            glassShapes.Clear(); glassShapes.AddRange(playerShapes);
            var shot = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(shot)) g.DrawImageUnscaled(surface.Bitmap, 0, 0);
            if (content != null) content.Dispose();
            content = shot; onSurface = null; mediaFlat = true;
            MediaDispose();
        }

        // ---------- drawing ----------

        static void MediaPrepare(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            Typography.Prepare(g);
        }

        static float Unit01(double d) { return (float)Math.Max(0, Math.Min(1, d)); }
        static int Between(int a, int b, double k) { return (int)Math.Round(a + (b - a) * k); }
        static Rectangle Between(Rectangle a, Rectangle b, double k)
        {
            return new Rectangle(Between(a.X, b.X, k), Between(a.Y, b.Y, k), Between(a.Width, b.Width, k), Between(a.Height, b.Height, k));
        }

        void ComposeMedia()
        {
            MediaView v = media;
            double k = v.K.Value;
            float shown = Unit01(k);
            Rectangle card = Between(v.Card, v.Full, k);
            float radius = Sx(CcLayout.CardRadius);

            // The other tiles slide down a little and fade; their blur leaves once they are faint.
            float others = Unit01(1 - k * 1.8);
            List<GlassShape> shapes = playerShapes; shapes.Clear();
            if (others > 0.4f)
                foreach (GlassShape s in glassShapes)
                    if (Math.Abs(s.Rect.X - v.Card.X) > 2 || Math.Abs(s.Rect.Y - v.Card.Y) > 2) shapes.Add(s);
            shapes.Add(new GlassShape(RectangleF.Inflate(card, -0.5f, -0.5f), radius));
            LiveBlur.Set(this, shapes);
            LiveBlur.Transform(this, 1, 0, 0, 0);

            surface.Clear(new Rectangle(0, 0, Width, Height));
            if (others > 0.004f)
            {
                // Everything around the growing card (nothing is drawn under it).
                var at = new Point(0, (int)Math.Round(Sx(16) * shown));
                byte a = (byte)(255 * others);
                surface.Over(v.Others, at, Rectangle.FromLTRB(0, 0, Width, card.Top), a);
                surface.Over(v.Others, at, Rectangle.FromLTRB(0, card.Bottom, Width, Height), a);
                surface.Over(v.Others, at, Rectangle.FromLTRB(0, card.Top, card.Left, card.Bottom), a);
                surface.Over(v.Others, at, Rectangle.FromLTRB(card.Right, card.Top, Width, card.Bottom), a);
            }
            if (backdrop != null) // without the live blur the card shows its slice of the blurred snapshot
            {
                using (Graphics g = Graphics.FromImage(surface.Bitmap))
                using (GraphicsPath path = Layered.RoundedRect(card, radius))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPath(CcShadow.Backdrop(backdrop, new Point(backdropRect.X - Left, backdropRect.Y - Top)), path);
                }
            }
            surface.NineSlice(v.Glass, Rectangle.Inflate(card, ShadowPad, ShadowPad), ShadowPad + (int)radius + 4, 255);
            surface.NineSlice(v.Tint, card, (int)radius + 4, (byte)(255 * shown));

            Rectangle clip = Rectangle.Inflate(card, -2, -2);
            float mini = Unit01(1 - k * 3);
            if (mini > 0.004f) surface.Over(v.Mini, card.Location, clip, (byte)(255 * mini));
            float full = Unit01((k - 0.35) / 0.65);
            if (full > 0.004f)
            {
                var at = new Point(card.X + (card.Width - v.Full.Width) / 2, card.Y + (int)Math.Round(Sx(14) * (1 - shown)));
                float list = (float)v.List;
                if (list < 0.996f) surface.Over(v.Body, at, clip, (byte)(255 * full * (1 - list)));
                if (list > 0.004f && v.Devices != null) surface.Over(v.Devices, new Point(at.X + (int)Math.Round(Sx(24) * (1 - list)), at.Y), clip, (byte)(255 * full * list));
            }

            // The cover flies from its small place to the large one.
            if (v.Slides) { }
            else if (v.List > 0.004)
            {
                if (v.List < 0.996) surface.Over(v.Cover, v.ArtBox.Location, v.ArtBox, (byte)(255 * (1 - v.List)));
            }
            else if (!v.Moving && v.Goal > 0) surface.Over(v.Cover, v.ArtBox.Location, v.ArtBox, 255);
            else
            {
                var small = new RectangleF(v.Card.Left + 18, v.Card.Top + 16, 44, 44);
                float f = (float)k;
                var box = new RectangleF(small.X + (v.ArtBox.X - small.X) * f, small.Y + (v.ArtBox.Y - small.Y) * f,
                    small.Width + (v.ArtBox.Width - small.Width) * f, small.Height + (v.ArtBox.Height - small.Height) * f);
                surface.BlendBilinear(box.Width < v.ArtSide * 0.6f ? v.CoverHalf : v.Cover, box);
            }
            if (tileFx != null && full >= 0.999f && !v.Moving) tileFx.Apply(surface, 1, new Rectangle(0, 0, Width, Height));
            surface.Present(Handle, Left, Top);
        }

        const int ShadowPad = 18;

        // The card's glass at its large size (shadow, tint, rim) and the extra tint of the open player. Frames stretch these
        // in nine pieces instead of drawing a rounded shape.
        void MediaGlass()
        {
            MediaView v = media;
            float radius = Sx(CcLayout.CardRadius);
            v.Glass = new Surface(v.Full.Width + 2 * ShadowPad, v.Full.Height + 2 * ShadowPad);
            var rc = new Rectangle(ShadowPad, ShadowPad, v.Full.Width, v.Full.Height);
            var rf = new RectangleF(rc.Left + 0.5f, rc.Top + 0.5f, rc.Width - 1, rc.Height - 1);
            using (Graphics g = v.Glass.Begin())
            using (GraphicsPath path = Layered.RoundedRect(rf, radius))
            {
                MediaPrepare(g);
                CcShadow.Paint(g, rc, radius);
                using (var tint = new SolidBrush(TileTint(backdrop != null || LiveBlur.On)))
                    g.FillPath(tint, path);
                if (GlassRim.On) GlassRim.Draw(g, rf, radius, PanelRow.Scale, true);
                else using (var rim = new Pen(Color.FromArgb(46, 255, 255, 255), 1f)) g.DrawPath(rim, path);
            }
            v.Tint = new Surface(v.Full.Width, v.Full.Height);
            using (Graphics g = v.Tint.Begin())
            using (GraphicsPath path = Layered.RoundedRect(new RectangleF(1, 1, v.Full.Width - 2, v.Full.Height - 2), radius - 1))
            using (var tint = new SolidBrush(Color.FromArgb(44, TileTint(true))))
            {
                MediaPrepare(g);
                g.FillPath(tint, path);
            }
        }

        // The cover at its large and half sizes, rounded, rebuilt only when the artwork changes.
        void MediaArt()
        {
            MediaView v = media;
            if (v.Slides) return;
            Bitmap art = Feed.Media == null ? null : Feed.Media.Art;
            if (art == v.ArtOf && v.Cover != null) return;
            v.ArtOf = art;
            if (v.Cover == null) { v.Cover = new Surface(v.ArtSide, v.ArtSide); v.CoverHalf = new Surface(v.ArtSide / 2, v.ArtSide / 2); }
            try
            {
                DrawCover(v.Cover, art, Sx(14));
                DrawCover(v.CoverHalf, art, v.CoverHalf.Width * 0.12f);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void DrawCover(Surface to, Bitmap art, float radius)
        {
            var box = new Rectangle(0, 0, to.Width, to.Height);
            using (Graphics g = to.Begin())
            using (GraphicsPath path = Layered.RoundedRect(box, radius))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                if (art != null)
                {
                    using (var scaled = new Bitmap(box.Width, box.Height, PixelFormat.Format32bppPArgb))
                    {
                        using (Graphics sg = Graphics.FromImage(scaled))
                        using (var ia = new ImageAttributes())
                        {
                            sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            ia.SetWrapMode(WrapMode.TileFlipXY);
                            int side = Math.Min(art.Width, art.Height);
                            sg.DrawImage(art, box, (art.Width - side) / 2, (art.Height - side) / 2, side, side, GraphicsUnit.Pixel, ia);
                        }
                        using (var tb = new TextureBrush(scaled)) g.FillPath(tb, path);
                    }
                }
                else
                {
                    bool light = Theme.Light;
                    using (var b = new SolidBrush(Color.FromArgb(light ? 40 : 52, light ? Color.Black : Color.White))) g.FillPath(b, path);
                    float s = box.Width / 44f;
                    using (var b = new SolidBrush(Color.FromArgb(150, light ? Color.Black : Color.White)))
                    using (var pen = new Pen(b.Color, 2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {   // music.note
                        float cx = box.Width / 2f, cy = box.Height / 2f;
                        g.FillEllipse(b, cx - 7 * s, cy + 3 * s, 9 * s, 7 * s);
                        g.DrawLine(pen, cx + 1.2f * s, cy + 6 * s, cx + 1.2f * s, cy - 9 * s);
                        g.DrawLine(pen, cx + 1.2f * s, cy - 9 * s, cx + 7 * s, cy - 6 * s);
                    }
                }
            }
        }

        static string Clock(double seconds)
        {
            int t = (int)Math.Max(0, seconds);
            return t >= 3600 ? string.Format("{0}:{1:00}:{2:00}", t / 3600, t / 60 % 60, t % 60) : string.Format("{0}:{1:00}", t / 60, t % 60);
        }

        void MediaText(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment align)
        {
            s = Typography.Safe(s ?? "");
            using (var b = new SolidBrush(c))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(s, Typography.FontFor(f, s), b, r, fmt);
        }

        // A clickable area (window pixels) with a soft round highlight under the pointer.
        void MediaButtonAt(Graphics g, float cx, float cy, int size, Color fg, bool filled, Action click)
        {
            MediaView v = media;
            var r = new Rectangle((int)(cx - size / 2f), (int)(cy - size / 2f), size, size);
            bool hot = v.Hits.Count == v.Hover;
            if (hot || filled) using (var b = new SolidBrush(Color.FromArgb(hot ? 56 : 30, fg))) g.FillEllipse(b, r);
            v.Hits.Add(new KeyValuePair<Rectangle, Action>(r, click));
        }

        static void MediaBar(Graphics g, Rectangle track, double value, Color fg)
        {
            FillRound(g, track, track.Height / 2f, Color.FromArgb(62, fg));
            int filled = (int)Math.Round(track.Width * Math.Max(0, Math.Min(1, value)));
            if (filled > 0) FillRound(g, new Rectangle(track.Left, track.Top, Math.Max(track.Height, filled), track.Height), track.Height / 2f, fg);
        }

        // Redraws the expanded card's contents (or the output list) into its cached surface.
        void MediaRender()
        {
            MediaView v = media;
            if (v == null) return;
            if (v.Body == null) v.Body = new Surface(v.Full.Width, v.Full.Height);
            bool list = v.ListGoal > 0;
            if (list && v.Devices == null) v.Devices = new Surface(v.Full.Width, v.Full.Height);
            v.Hits.Clear(); v.Scrub = v.Volume = Rectangle.Empty;
            Color fg = Theme.Light ? Color.FromArgb(28, 28, 30) : Color.White, dim = Color.FromArgb(160, fg);
            Rectangle f = v.Full;
            using (Graphics g = (list ? v.Devices : v.Body).Begin())
            {
                MediaPrepare(g);
                g.TranslateTransform(-f.X, -f.Y);

                // Header: back chevron, then the app that is playing.
                float hy = f.Top + Sx(27);
                if (v.Sheet == "focus") // as in macOS: the title at the left and no back button; a click on it closes
                {
                    MediaText(g, "Focus", semibold, fg, new RectangleF(f.Left + Sx(16), hy - Sx(11), f.Width - Sx(32), Sx(22)), StringAlignment.Near);
                    v.Hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(f.Left, f.Top, f.Width - Sx(66), Sx(46)), CollapseMedia));
                    DrawSheet(g, fg, dim);
                    return;
                }
                MediaButtonAt(g, f.Left + Sx(28), hy, Sx(30), fg, true, list ? (Action)(() => ShowOutputs(false)) : CollapseMedia);
                using (var pen = new Pen(fg, 2f * PanelRow.Scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    float x = f.Left + Sx(28) - PanelRow.Scale, u = PanelRow.Scale;
                    g.DrawLines(pen, new[] { new PointF(x + 2.5f * u, hy - 5.5f * u), new PointF(x - 3 * u, hy), new PointF(x + 2.5f * u, hy + 5.5f * u) });
                }
                MediaSource.App app = list || v.Slides ? null : MediaSource.Get(MediaFeed.SourceId);
                string head = v.Sheet != null ? v.SheetRows[0].Text : v.Display ? "Display" : v.Sound ? "Sound" : list ? "Sound Output" : app != null ? app.Name : "Now Playing";
                int max = f.Width - Sx(112), icon = app != null && app.Icon != null ? Sx(18) : 0;
                int tw = TextWidth(g, head, tileTitle, max - icon - (icon > 0 ? Sx(6) : 0));
                float hx = f.Left + (f.Width - tw - icon - (icon > 0 ? Sx(6) : 0)) / 2f;
                if (icon > 0) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(app.Icon, new RectangleF(hx, hy - icon / 2f, icon, icon)); hx += icon + Sx(6); }
                MediaText(g, head, tileTitle, fg, new RectangleF(hx, hy - Sx(11), tw + Sx(4), Sx(22)), StringAlignment.Near);

                if (v.Sheet != null) DrawSheet(g, fg, dim);
                else if (v.Display) DrawDisplay(g, fg, dim);
                else if (v.Sound) DrawSound(g, fg, dim);
                else if (list) DrawOutputs(g, fg, dim, f.Top + Sx(56));
                else DrawPlayer(g, fg, dim);
            }
        }

        void DrawPlayer(Graphics g, Color fg, Color dim)
        {
            MediaView v = media;
            Rectangle f = v.Full;
            MediaInfo m = Feed.Media;
            MediaTimeline t = MediaFeed.Timeline;
            int left = f.Left + Sx(24), w = f.Width - Sx(48), y = v.ArtBox.Bottom + Sx(14);
            float cx = f.Left + f.Width / 2f, s = PanelRow.Scale;

            MediaText(g, m != null && !string.IsNullOrEmpty(m.Title) ? m.Title : "Not Playing", semibold, fg, new RectangleF(left, y, w, Sx(22)), StringAlignment.Center);
            MediaText(g, m == null ? "" : m.Artist, body, dim, new RectangleF(left, y + Sx(22), w, Sx(20)), StringAlignment.Center);

            if (m != null)
            {
                Action open = () => { BeginClose(); MediaFeed.OpenPlaying(); };
                if (!v.Slides) v.Hits.Add(new KeyValuePair<Rectangle, Action>(v.ArtBox, open));
                v.Hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(left, y, w, Sx(42)), open));
            }

            y += Sx(56);
            double dur = t == null ? 0 : t.Duration, pos = t == null ? 0 : v.Scrubbing ? v.ScrubAt * dur : t.Now;
            var track = new Rectangle(left, y - Sx(v.Scrubbing ? 4 : 3), w, Sx(v.Scrubbing ? 9 : 6));
            MediaBar(g, track, dur > 0 ? pos / dur : 0, t != null && t.CanSeek ? fg : Color.FromArgb(150, fg));
            if (t != null && t.CanSeek) v.Scrub = new Rectangle(left, y - Sx(11), w, Sx(22));
            MediaText(g, t == null ? "--:--" : Clock(pos), small, dim, new RectangleF(left, y + Sx(7), w / 2, Sx(18)), StringAlignment.Near);
            MediaText(g, t == null ? "--:--" : "-" + Clock(dur - pos), small, dim, new RectangleF(left + w / 2, y + Sx(7), w - w / 2, Sx(18)), StringAlignment.Far);

            y += Sx(50);
            MediaButtonAt(g, cx - Sx(70), y, Sx(42), fg, false, MediaFeed.Previous);
            CcGlyphs.Draw(g, "backward", cx - Sx(70), y, 1.25f * s, fg);
            MediaButtonAt(g, cx, y, Sx(50), fg, false, MediaFeed.TogglePlayPause);
            CcGlyphs.Draw(g, m != null && m.Playing ? "pause" : "play", cx, y, 1.65f * s, fg);
            MediaButtonAt(g, cx + Sx(70), y, Sx(42), fg, false, MediaFeed.Next);
            CcGlyphs.Draw(g, "forward", cx + Sx(70), y, 1.25f * s, fg);

            y += Sx(52);
            if (!v.Voluming && !Audio.Writing) v.Level = Audio.Volume;
            CcGlyphs.Draw(g, "speaker", left + Sx(7), y, 0.7f * s, dim);
            var vol = new Rectangle(left + Sx(22), y - Sx(3), w - Sx(88), Sx(6));
            MediaBar(g, vol, v.Level, fg);
            if (v.Level >= 0) v.Volume = new Rectangle(vol.Left - Sx(4), y - Sx(12), vol.Width + Sx(8), Sx(24));
            CcGlyphs.Draw(g, "speakerwave", vol.Right + Sx(17), y, 0.75f * s, dim);
            if (v.Level >= 0) SliderKnob.Draw(g, vol, v.Level, v.Voluming, s, fg, Color.FromArgb(62, fg), "media-volume", () => { if (media != null) MediaRefresh(); });
            float ax = f.Right - Sx(24) - Sx(15);
            MediaButtonAt(g, ax, y, Sx(32), fg, true, () => ShowOutputs(true));
            CcGlyphs.Draw(g, "airplayaudio", ax, y, 0.78f * s, fg);
        }

        // The Sound panel: volume slider, then the output devices with a checkmark on the one in use.
        void DrawSound(Graphics g, Color fg, Color dim)
        {
            MediaView v = media;
            Rectangle f = v.Full;
            int left = f.Left + Sx(24), w = f.Width - Sx(48), y = f.Top + Sx(70);
            float s = PanelRow.Scale;
            if (!v.Voluming && !Audio.Writing) v.Level = Audio.Volume;
            CcGlyphs.Draw(g, "speaker", left + Sx(7), y, 0.7f * s, dim);
            var vol = new Rectangle(left + Sx(24), y - Sx(3), w - Sx(52), Sx(6));
            MediaBar(g, vol, v.Level, fg);
            if (v.Level >= 0) v.Volume = new Rectangle(vol.Left - Sx(4), y - Sx(12), vol.Width + Sx(8), Sx(24));
            CcGlyphs.Draw(g, "speakerwave", vol.Right + Sx(18), y, 0.75f * s, dim);
            if (v.Level >= 0) SliderKnob.Draw(g, vol, v.Level, v.Voluming, s, fg, Color.FromArgb(62, fg), "media-volume", () => { if (media != null) MediaRefresh(); });
            MediaText(g, "Output", small, dim, new RectangleF(left, f.Top + Sx(94), w, Sx(20)), StringAlignment.Near);
            DrawOutputs(g, fg, dim, f.Top + Sx(122));
        }

        static string OutputGlyph(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (new[] { "headphone", "headset", "earphone", "earbud", "airpods", "buds" }.Any(n.Contains)) return "headphones";
            if (new[] { "hdmi", "display", "monitor", " tv" }.Any(n.Contains)) return "display";
            return "speakerwave";
        }

        void DrawOutputs(Graphics g, Color fg, Color dim, int y)
        {
            MediaView v = media;
            Rectangle f = v.Full;
            OutputList.Snapshot o = OutputList.Current;
            int left = f.Left + Sx(16), w = f.Width - Sx(32), row = Sx(42), step = Sx(48);
            if (o == null || o.All.Count == 0) { MediaText(g, o == null ? "Looking for outputs…" : "No output devices", body, dim, new RectangleF(left, y, w, row), StringAlignment.Center); return; }
            foreach (var d in o.All)
            {
                if (y + row > f.Bottom - Sx(52)) break;
                var r = new Rectangle(left, y, w, row);
                bool current = d.Key == o.Default, hot = v.Hits.Count == v.Hover;
                FillRound(g, r, Sx(14), Color.FromArgb(hot ? 56 : current ? 40 : 18, fg));
                CcGlyphs.Draw(g, OutputGlyph(d.Value), r.Left + Sx(22), r.Top + row / 2f, 0.7f * PanelRow.Scale, current ? Blue : dim);
                MediaText(g, d.Value, body, fg, new RectangleF(r.Left + Sx(40), r.Top, r.Width - Sx(72), row), StringAlignment.Near);
                if (current)
                    using (var pen = new Pen(Blue, 2.2f * PanelRow.Scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        float x = r.Right - Sx(18), cy = r.Top + row / 2f, u = PanelRow.Scale;
                        g.DrawLines(pen, new[] { new PointF(x - 6 * u, cy), new PointF(x - 2 * u, cy + 4.5f * u), new PointF(x + 6 * u, cy - 5 * u) });
                    }
                string id = d.Key;
                v.Hits.Add(new KeyValuePair<Rectangle, Action>(r, () => { OutputList.Choose(id); MediaRefresh(); }));
                y += step;
            }
            var more = new Rectangle(left, f.Bottom - Sx(46), w, Sx(32));
            FillRound(g, more, more.Height / 2f, Color.FromArgb(v.Hits.Count == v.Hover ? 56 : 22, fg));
            MediaText(g, "Sound Settings…", small, fg, more, StringAlignment.Center);
            v.Hits.Add(new KeyValuePair<Rectangle, Action>(more, () => { BeginClose(); Panels.OpenSoundSettings(); }));
        }

        void MediaRefresh()
        {
            if (media == null) return;
            MediaRender();
            if (!media.Moving) Compose();
        }

        // ---------- input ----------

        // Replaces the panel's pointer polling while the player is open.
        void MediaPoll(Point screen, bool down, bool escape)
        {
            MediaView v = media;
            if (escape && !v.WasEscape) { if (v.ListGoal > 0) ShowOutputs(false); else CollapseMedia(); }
            v.WasEscape = escape;
            // A press anywhere outside the card puts it back.
            if (down && !v.WasDown && v.Goal > 0 && !v.Scrubbing && !v.Voluming && v.Dragging < 0)
            {
                var card = v.Full; card.Offset(Left, Top);
                if (!card.Contains(screen) && screen.Y >= barHeight) CollapseMedia();
            }
            v.WasDown = down;
            if (media != v || v.Goal == 0) return;

            int index = -1;
            Point local = PointToClient(screen);
            for (int i = 0; i < v.Hits.Count; i++) if (v.Hits[i].Key.Contains(local)) { index = i; break; }
            bool changed = index != v.Hover;
            v.Hover = index;
            if (v.Moving) return; // nothing is redrawn while the card is in flight

            if (v.Sheet != null)
            {
                if (unchecked(Environment.TickCount - v.PolledAt) >= 200) { v.PolledAt = Environment.TickCount; changed |= SheetPoll(); }
            }
            else if (v.Display)
            {
                if (unchecked(Environment.TickCount - v.PolledAt) >= 200) { v.PolledAt = Environment.TickCount; changed |= DisplayPoll(); }
            }
            else if (unchecked(Environment.TickCount - v.PolledAt) >= 200)
            {
                v.PolledAt = Environment.TickCount;
                OutputList.Refresh(false);
                MediaInfo m = Feed.Media;
                MediaTimeline t = MediaFeed.Timeline;
                MediaSource.App app = MediaSource.Get(MediaFeed.SourceId);
                string now = (m == null ? "" : m.Title + "|" + m.Artist + "|" + m.Playing + "|" + (m.Art == null ? 0 : m.Art.GetHashCode()))
                    + "|" + (t == null ? -1 : (int)t.Now) + "|" + (t == null ? 0 : (int)t.Duration) + "|" + (int)(Audio.Volume * 200)
                    + "|" + (OutputList.Current == null ? "" : OutputList.Current.Default + OutputList.Current.All.Count)
                    + "|" + (app == null ? "" : app.GetHashCode().ToString());
                if (now != v.Seen) { v.Seen = now; changed = true; MediaArt(); }
            }
            if (changed) MediaRefresh();
        }

        void MediaDrag(int x)
        {
            MediaView v = media;
            if (v.Display || v.Sheet != null) { DisplayDrag(x); return; }
            Rectangle r = v.Scrubbing ? v.Scrub : v.Volume;
            if (r.Width <= 0) return;
            int pad = v.Scrubbing ? 0 : Sx(4);
            double at = Math.Max(0, Math.Min(1, (x - r.Left - pad) / (double)(r.Width - 2 * pad)));
            if (v.Scrubbing) v.ScrubAt = at;
            else { v.Level = at; Audio.SetLatest((float)at); }
            MediaRefresh();
        }

        void MediaMouseDown(Point p)
        {
            MediaView v = media;
            if (v.Goal == 0 || v.ListGoal > 0 || v.K.Value < 0.9) return;
            if (v.Display || v.Sheet != null)
            {
                v.Dragging = v.Bars.FindIndex(b => b.Hit.Contains(p));
                if (v.Dragging < 0) return;
            }
            else if (v.Scrub.Contains(p)) v.Scrubbing = true;
            else if (v.Volume.Contains(p)) v.Voluming = true;
            else return;
            Capture = true;
            MediaDrag(p.X);
        }

        void MediaMouseUp(Point p)
        {
            MediaView v = media;
            if (v.Dragging >= 0) { v.Dragging = -1; Capture = false; if (v.Pending != null) SheetSet(v.Pending); else MediaRefresh(); return; }
            if (v.Scrubbing || v.Voluming)
            {
                MediaTimeline t = MediaFeed.Timeline;
                if (v.Scrubbing && t != null) MediaFeed.Seek(v.ScrubAt * t.Duration);
                v.Scrubbing = v.Voluming = false; Capture = false;
                MediaRefresh();
                return;
            }
            if (v.Goal == 0 || v.K.Value < 0.9) return;
            foreach (var h in v.Hits)
                if (h.Key.Contains(p)) { h.Value(); if (media == v && (v.Display || v.Sheet != null)) MediaRefresh(); return; }
        }
    }

    static partial class Panels
    {
        internal static void OpenSoundSettings() { Open("ms-settings:sound")(); }
    }

    sealed partial class Surface
    {
        // "source" stretched so its corners stay unscaled: sides and middle stretch, the "c"-sized corners are copied.
        public void NineSlice(Surface source, Rectangle dest, int c, byte opacity)
        {
            if (opacity == 0) return;
            c = Math.Min(c, Math.Min(Math.Min(dest.Width, dest.Height), Math.Min(source.Width, source.Height)) / 2);
            int[] dx = { dest.Left, dest.Left + c, dest.Right - c, dest.Right }, dy = { dest.Top, dest.Top + c, dest.Bottom - c, dest.Bottom };
            int[] sx = { 0, c, source.Width - c, source.Width }, sy = { 0, c, source.Height - c, source.Height };
            for (int j = 0; j < 3; j++)
                for (int i = 0; i < 3; i++)
                    Over(source, Rectangle.FromLTRB(sx[i], sy[j], sx[i + 1], sy[j + 1]), Rectangle.FromLTRB(dx[i], dy[j], dx[i + 1], dy[j + 1]), new Rectangle(0, 0, Width, Height), opacity);
        }

        // The whole of "source" at "at", limited to "clip".
        public void Over(Surface source, Point at, Rectangle clip, byte opacity)
        {
            Over(source, new Rectangle(0, 0, source.Width, source.Height), new Rectangle(at.X, at.Y, source.Width, source.Height), clip, opacity);
        }

        // "from" of "source" stretched (nearest pixel) into "to", composited at "opacity". Rows run in parallel: several
        // times faster than AlphaBlend with a constant alpha or a stretch.
        public unsafe void Over(Surface source, Rectangle from, Rectangle to, Rectangle clip, byte opacity)
        {
            if (opacity == 0 || to.Width <= 0 || to.Height <= 0 || from.Width <= 0 || from.Height <= 0) return;
            Rectangle area = Rectangle.Intersect(Rectangle.Intersect(to, clip), new Rectangle(0, 0, Width, Height));
            if (area.Width <= 0 || area.Height <= 0) return;
            int kx = (from.Width << 16) / to.Width, ky = (from.Height << 16) / to.Height, width = Width;
            uint op = (uint)opacity + (opacity == 255 ? 1u : 0u);
            Action<int> line = y =>
            {
                uint* s = (uint*)source.bits + (long)(from.Y + (int)(((long)(y - to.Y) * ky) >> 16)) * source.Width + from.X;
                uint* d = (uint*)bits + (long)y * width;
                for (int x = area.Left, u = (area.Left - to.X) * kx; x < area.Right; x++, u += kx)
                {
                    uint c = s[u >> 16];
                    if (c == 0) continue;
                    if (op != 256) c = (((c & 0x00FF00FF) * op >> 8) & 0x00FF00FF) | (((c >> 8) & 0x00FF00FF) * op & 0xFF00FF00);
                    uint a = c >> 24, under = d[x];
                    if (a != 255 && under != 0)
                    {
                        uint keep = 256 - a;
                        c += (((under & 0x00FF00FF) * keep >> 8) & 0x00FF00FF) | (((under >> 8) & 0x00FF00FF) * keep & 0xFF00FF00);
                    }
                    d[x] = c;
                }
            };
            if ((long)area.Width * area.Height < 12000) for (int y = area.Top; y < area.Bottom; y++) line(y);
            else System.Threading.Tasks.Parallel.For(area.Top, area.Bottom, line);
        }
        // All of "source" composited into "dest" (fractions of a pixel included), bilinear.
        public unsafe void BlendBilinear(Surface source, RectangleF dest)
        {
            if (dest.Width < 1 || dest.Height < 1) return;
            var area = Rectangle.Intersect(Rectangle.Round(dest), new Rectangle(0, 0, Width, Height));
            float kx = source.Width / dest.Width, ky = source.Height / dest.Height;
            int sw = source.Width, sh = source.Height, width = Width;
            System.Threading.Tasks.Parallel.For(area.Top, area.Bottom, y =>
            {
                float fyy = Math.Max(0, Math.Min(sh - 1.001f, (y + 0.5f - dest.Y) * ky - 0.5f));
                int row = (int)fyy; uint fy = (uint)((fyy - row) * 256);
                uint* a = (uint*)source.bits + (long)row * sw, b = a + sw;
                uint* d = (uint*)bits + (long)y * width;
                for (int x = area.Left; x < area.Right; x++)
                {
                    float fxx = Math.Max(0, Math.Min(sw - 1.001f, (x + 0.5f - dest.X) * kx - 0.5f));
                    int col = (int)fxx; uint fx = (uint)((fxx - col) * 256);
                    uint c = Mix(Mix(a[col], a[col + 1], fx), Mix(b[col], b[col + 1], fx), fy), over = c >> 24;
                    if (over == 255) d[x] = c;
                    else if (over != 0)
                    {
                        uint keep = 256 - over, under = d[x];
                        d[x] = c + ((((under & 0x00FF00FF) * keep >> 8) & 0x00FF00FF) | (((under >> 8) & 0x00FF00FF) * keep & 0xFF00FF00));
                    }
                }
            });
        }
    }
}