// Screensaver, the "MacDock.exe --screensaver" process: one borderless WPF window (GPU composited) per display,
// redrawn on every compositor frame. Any key, click, wheel, touch or pointer movement ends the process.

// PresentationFramework is referenced as "pf" only (bi.ps1), so its Microsoft.Win32 dialogs don't clash with WinForms'.

extern alias pf;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using pf::System.Windows;
using pf::System.Windows.Controls;
using System.Windows.Input;
using pf::System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shape = pf::System.Windows.Shapes.Path;
using Rectangle = pf::System.Windows.Shapes.Rectangle;
using Ellipse = pf::System.Windows.Shapes.Ellipse;
using WinScreen = System.Windows.Forms.Screen;

namespace MacDock
{
    static partial class Saver
    {
        [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint p);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        // Keyboard focus, so the key that ends the screensaver is not typed into the app underneath.
        static void TakeFocus(IntPtr h)
        {
            if (SetForegroundWindow(h) && GetForegroundWindow() == h) return;
            uint other = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero), me = GetCurrentThreadId();
            bool joined = other != 0 && other != me && AttachThreadInput(me, other, true);
            SetForegroundWindow(h);
            if (joined) AttachThreadInput(me, other, false);
        }
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetExStyle(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetExStyle(IntPtr h, int index, int value);

        // Print Screen and the modifiers of screenshot / recording shortcuts leave the screensaver up, so it can be captured.
        static bool ForCapture(KeyEventArgs e)
        {
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            return k == Key.Snapshot || k == Key.LWin || k == Key.RWin || k == Key.LeftCtrl || k == Key.RightCtrl
                || k == Key.LeftAlt || k == Key.RightAlt || k == Key.LeftShift || k == Key.RightShift;
        }

        static Application app;
        static bool ending;
        static System.Threading.Timer lastResort;

        // Arguments after --screensaver (all optional, for previews and tests): preview, style=x, photos=path, video=path.
        public static int Child(string[] args)
        {
            try
            {
                if (args.Contains("thumbs")) { StandByScreens.DrawThumbs(); return 0; }
                bool one;
                using (new System.Threading.Mutex(true, "MacDockScreensaver", out one))
                {
                    if (!one) return 0;
                    Func<string, string> opt = name => args.Where(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)).Select(a => a.Substring(name.Length + 1)).FirstOrDefault();
                    string style = opt("style");
                    if (style != "standby" && (style == null || Array.IndexOf(Styles, style) < 0)) style = Style;
                    Show(style, opt("photos") ?? PhotoFolder, opt("video") ?? VideoPath, opt);
                    return 0;
                }
            }
            catch (Exception ex) { Program.Log(ex); return 1; }
        }

        static bool locking; // started by "Lock Screen": input doesn't dismiss it, the lock does

        static void End(string why)
        {
            if (ending || app == null) return;
            if (locking && !why.StartsWith("session") && why != "error" && why != "suspend" && why != "locked") return;
            ending = true;
            Program.Log("SAVER end: " + why);
            // A moment later, so the release of the key or button that ended it does not reach the app underneath.
            // Above rendering priority: a timer left at the default one never fires while a heavy page fills every frame.
            var t = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(120) };
            t.Tick += (s, e) => { t.Stop(); app.Shutdown(); };
            // Whatever the UI thread is doing, this process must be gone shortly after input.
            lastResort = new System.Threading.Timer(x => Environment.Exit(0), null, 2000, System.Threading.Timeout.Infinite);
            t.Start();
        }

        static void Show(string style, string photos, string video, Func<string, string> opt)
        {
            var clock = Stopwatch.StartNew();
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) => { e.Handled = true; Program.Log(e.Exception); End("error"); };
            Microsoft.Win32.SystemEvents.SessionSwitch += (s, e) => app.Dispatcher.BeginInvoke((Action)(() => End("session " + e.Reason)));
            Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == Microsoft.Win32.PowerModes.Suspend) app.Dispatcher.BeginInvoke((Action)(() => End("suspend"))); };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => app.Dispatcher.BeginInvoke((Action)(() => End("displays changed")));

            bool every = AllScreens;
            locking = Environment.GetCommandLineArgs().Contains("lock");
            // "Wallpaper": the file the desktop is playing or showing, as it is
            string home = style == "wallpaper" ? Wallpapers.VideoFile : null;
            double at; long stamp;
            if (!double.TryParse(opt("at"), NumberStyles.Float, CultureInfo.InvariantCulture, out at)) at = 0;
            else if (long.TryParse(opt("stamp"), out stamp)) at += Math.Max(0, (DateTime.UtcNow.Ticks - stamp) / (double)TimeSpan.TicksPerSecond);
            SaverVideo player = style == "video" ? new SaverVideo(video) : home != null && !locking ? new SaverVideo(home, at) : null; // locking: the still the lock screen shows, at once
            BitmapSource still = style == "wallpaper" ? WallpaperPicture(home) : null;
            var desktops = new Dictionary<string, BitmapSource>(); // read before any window of ours covers them
            if (style == "wallpaper" && Transition) foreach (WinScreen screen in WinScreen.AllScreens) desktops[screen.DeviceName] = Snapshot(screen.Bounds);
            SaverPhotos.Library library = style == "photos" || style == "standby" ? new SaverPhotos.Library(style == "standby" && string.IsNullOrWhiteSpace(photos) ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) : photos) : null;
            StandByState standby = style == "standby" ? new StandByState(opt, library) : null;
            var scenes = new List<SaverScene>();
            var windows = new List<IntPtr>();
            Window main = null;
            foreach (WinScreen screen in WinScreen.AllScreens.OrderByDescending(x => x.Primary))
            {
                var b = screen.Bounds;
                var w = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, Background = Brushes.Black, Cursor = Cursors.None, Title = "MacDock Screensaver", WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 200, Height = 200 };
                if (every || screen.Primary)
                {
                    SaverScene scene = standby != null ? new SaverStandBy(standby) : style == "arabesque" ? new SaverArabesque() : style == "clock" ? new SaverClock() : style == "photos" ? new SaverPhotos(library, b.Width) : style == "video" ? (SaverScene)new SaverVideoScene(player) : new SaverDrift(1);
                    if (style == "wallpaper")
                    {
                        BitmapSource desktop;
                        desktops.TryGetValue(screen.DeviceName, out desktop);
                        scene = new SaverWallpaperScene(player, still, desktop);
                    }
                    var own = scene as SaverWallpaperScene;
                    scene.Root.Opacity = own != null && own.OwnFade ? 1 : 0;
                    scene.Root.ClipToBounds = true;
                    w.Content = scene.Root;
                    scenes.Add(scene);
                }
                Action place = () => SetWindowPos(new WindowInteropHelper(w).Handle, (IntPtr)(-1), b.X, b.Y, b.Width, b.Height, 0x10);
                w.SourceInitialized += (s, e) =>
                {
                    IntPtr h = new WindowInteropHelper(w).Handle;
                    SetExStyle(h, -20, GetExStyle(h, -20) | 0x80); // tool window: not in Alt-Tab, the dock or the taskbar
                    place();
                    windows.Add(h);
                };
                w.Loaded += (s, e) => place();
                if (standby == null)
                {
                    w.PreviewKeyDown += (s, e) => { e.Handled = true; if (!ForCapture(e)) End("key"); };
                    w.PreviewMouseDown += (s, e) => { e.Handled = true; End("click"); };
                    w.PreviewMouseWheel += (s, e) => { e.Handled = true; End("wheel"); };
                    w.PreviewTouchDown += (s, e) => { e.Handled = true; End("touch"); };
                }
                else
                {
                    w.PreviewKeyDown += (s, e) =>
                    {
                        e.Handled = true;
                        if (e.Key == Key.LeftShift || e.Key == Key.RightShift) return; // Shift + wheel changes pages
                        if (e.Key == Key.Left) standby.Go(-1);
                        else if (e.Key == Key.Right || e.Key == Key.Space) standby.Go(1);
                        else if (e.Key == Key.Up || e.Key == Key.Down)
                        {
                            if (standby.Page == "widgets") standby.Stacks.Turn(e.Key == Key.Up ? 0 : 1, 1, standby.Now); else standby.NextFace(e.Key == Key.Up ? -1 : 1);
                        }
                        else if (e.Key == Key.E) { if (standby.Page == "widgets") standby.Editing = !standby.Editing; }
                        else if (e.Key == Key.Escape && standby.Editing) standby.Editing = false;
                        else if (e.Key == Key.N) { if (!e.IsRepeat) standby.ToggleNight(); }
                        else if (e.Key == Key.C) standby.NextColour();
                        else if (!ForCapture(e)) End("key");
                    };
                    w.PreviewMouseDown += (s, e) =>
                    {
                        e.Handled = true;
                        if (e.ChangedButton != MouseButton.Left) { End("right click"); return; }
                        w.CaptureMouse();
                        standby.Down(e.GetPosition(w), w.ActualWidth);
                    };
                    w.PreviewMouseMove += (s, e) => standby.Move(e.GetPosition(w));
                    // A drag is a swipe (sideways: pages, up or down: clock faces or a widget stack); a plain click presses a button.
                    w.PreviewMouseUp += (s, e) =>
                    {
                        e.Handled = true;
                        if (!standby.Held) return;
                        Point up = e.GetPosition(w);
                        bool swiped = standby.Release(up);
                        w.ReleaseMouseCapture();
                        if (swiped) return;
                        var hit = w.InputHitTest(up) as DependencyObject;
                        for (; hit != null; hit = VisualTreeHelper.GetParent(hit))
                        {
                            var el = hit as FrameworkElement;
                            if (el == null || el.Tag == null || el.Visibility != Visibility.Visible) continue;
                            if (!(el.Tag is Action)) continue;
                            ((Action)el.Tag)();
                            return;
                        }
                        // A plain click: the next clock face on the clock, the next page elsewhere (not on the widget stacks).
                        if (standby.Page == "clock") standby.NextFace(1); else if (standby.Page != "widgets") standby.Go(1);
                    };
                    w.PreviewMouseWheel += (s, e) =>
                    {
                        e.Handled = true;
                        standby.Width(w.ActualWidth);
                        standby.Wheel(e.Delta, (Keyboard.Modifiers & ModifierKeys.Shift) != 0, e.GetPosition(w).X < w.ActualWidth / 2);
                    };
                    // A sideways wheel or tilt arrives only as a window message (of this window: no hook into anything else).
                    w.SourceInitialized += (s, e) => System.Windows.Interop.HwndSource.FromHwnd(new WindowInteropHelper(w).Handle).AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
                    {
                        if (msg != 0x020E) return IntPtr.Zero;
                        handled = true;
                        standby.Width(w.ActualWidth);
                        standby.Wheel(-(short)((wp.ToInt64() >> 16) & 0xFFFF), true, false);
                        return IntPtr.Zero;
                    });
                    w.Deactivated += (s, e) => w.Dispatcher.BeginInvoke((Action)(() => { if (!app.Windows.OfType<Window>().Any(x => x.IsActive) && clock.ElapsedMilliseconds > 1500) End("another window"); }), DispatcherPriority.Send);
                }
                w.Closing += (s, e) => { if (!ending) { e.Cancel = true; End("close"); } };
                w.Show();
                if (main == null) main = w;
            }
            main.Activate();
            IntPtr front = new WindowInteropHelper(main).Handle;
            TakeFocus(front);
            Program.Log("SAVER keyboard focus: " + (GetForegroundWindow() == front));

            // Input anywhere, focused or not. The first 0.7 s are ignored (the click on "Preview" is still ending).
            uint seen = 0; CursorPoint start = new CursorPoint(), prev = new CursorPoint(); bool armed = false; int ticks = 0;
            var watch = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(50) };
            watch.Tick += (s, e) =>
            {
                CursorPoint p; GetCursorPos(out p);
                uint now = LastInputTick();
                if (!armed) { if (clock.ElapsedMilliseconds < 700) return; armed = true; seen = now; start = prev = p; return; }
                if (standby != null)
                {
                    // StandBy is used with the pointer: movement shows it. Input it cannot receive still ends it.
                    if (Math.Abs(p.X - prev.X) + Math.Abs(p.Y - prev.Y) > 2) standby.Pointed = standby.Now;
                    foreach (Window x in app.Windows) x.Cursor = standby.Now - standby.Pointed < 2.5 ? Cursors.Arrow : Cursors.None;
                    if (now != seen && p.X == prev.X && p.Y == prev.Y && !app.Windows.OfType<Window>().Any(x => x.IsActive)) End("input");
                }
                else if (Math.Abs(p.X - start.X) + Math.Abs(p.Y - start.Y) > 8) End("pointer moved");
                else if (now != seen && p.X == prev.X && p.Y == prev.Y && !app.Windows.OfType<Window>().Any(x => x.IsActive)) End("input");
                seen = now; prev = p;
                // The dock, menu bar and other always-on-top windows may raise themselves: stay above them (no activate/move/size).
                if (++ticks % 4 == 0) foreach (IntPtr h in windows) SetWindowPos(h, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
            };
            watch.Start();

            TimeSpan lastFrame = TimeSpan.MinValue;
            double first = -1, lastT = 0, worst = 0; int frames = 0;
            EventHandler render = (s, e) =>
            {
                var r = (RenderingEventArgs)e;
                if (r.RenderingTime == lastFrame) return;
                lastFrame = r.RenderingTime;
                double t = clock.Elapsed.TotalSeconds;
                if (first < 0) { first = lastT = t; Program.Log("SAVER first frame " + clock.ElapsedMilliseconds + " ms, style " + style + ", displays " + scenes.Count + ", render tier " + (RenderCapability.Tier >> 16)); }
                double dt = t - lastT; lastT = t;
                if (t - first > 1 && dt > worst) worst = dt;
                frames++;
                foreach (SaverScene sc in scenes)
                {
                    var own = sc as SaverWallpaperScene;
                    if (own == null || !own.OwnFade) sc.Root.Opacity = Math.Min(1, (t - first) / 1.2);
                    double wd = sc.Root.ActualWidth, ht = sc.Root.ActualHeight;
                    if (wd > 0 && ht > 0) sc.Frame(t - first, wd, ht);
                }
            };
            CompositionTarget.Rendering += render;
            if (locking)
            {
                // lock once the transition has played; then leave, whether or not the session event arrives
                var then = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(0.1) };
                then.Tick += (s, e) =>
                {
                    if (!scenes.OfType<SaverWallpaperScene>().All(x => x.Done) && clock.ElapsedMilliseconds < 3500) return;
                    then.Stop();
                    LockWorkStation();
                    var gone = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(1.5) };
                    gone.Tick += (x, y) => { gone.Stop(); End("locked"); };
                    gone.Start();
                };
                then.Start();
            }
            app.Run();
            CompositionTarget.Rendering -= render;
            if (frames > 1 && lastT > first) Program.Log(string.Format(CultureInfo.InvariantCulture, "SAVER ran {0:0.0} s, {1:0.0} fps, worst frame {2:0} ms", lastT - first, (frames - 1) / (lastT - first), worst * 1000));
            if (player != null) player.Close();
        }
    }

    // ---------- scenes ----------

    abstract class SaverScene
    {
        public readonly Grid Root = new Grid { Background = Brushes.Black };
        public abstract void Frame(double t, double w, double h);

        protected static Color Hue(double h, double s, double v, byte a)
        {
            h = ((h % 360) + 360) % 360 / 60;
            double c = v * s, x = c * (1 - Math.Abs(h % 2 - 1)), m = v - c, r = 0, g = 0, b = 0;
            if (h < 1) { r = c; g = x; } else if (h < 2) { r = x; g = c; } else if (h < 3) { g = c; b = x; }
            else if (h < 4) { g = x; b = c; } else if (h < 5) { r = x; b = c; } else { r = c; b = x; }
            return Color.FromArgb(a, (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }

        // Text as vector outlines from a font file: no font is looked up by name (this PC has thousands).
        static readonly Dictionary<string, GlyphTypeface> faces = new Dictionary<string, GlyphTypeface>();
        internal static Geometry Glyphs(string text, string face, double size, out double width) { return TextShape(text, face, size, out width); }
        protected static Geometry TextShape(string text, string face, double size, out double width)
        {
            GlyphTypeface f;
            if (!faces.TryGetValue(face, out f))
            {
                string file = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fonts", face + ".ttf");
                string windows = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
                if (!File.Exists(file)) file = System.IO.Path.Combine(windows, face + ".ttf");
                if (!File.Exists(file)) file = System.IO.Path.Combine(windows, "segoeui.ttf");
                faces[face] = f = new GlyphTypeface(new Uri(file));
            }
            var all = new GeometryGroup { FillRule = FillRule.Nonzero };
            double x = 0;
            foreach (char ch in text)
            {
                ushort i;
                if (!f.CharacterToGlyphMap.TryGetValue(ch, out i)) continue;
                Geometry g = f.GetGlyphOutline(i, size, size).Clone();
                g.Transform = new TranslateTransform(x, 0);
                all.Children.Add(g);
                x += f.AdvanceWidths[i] * size;
            }
            width = x;
            all.Freeze();
            return all;
        }
    }

    // Soft colour clouds drifting over a deep background.
    class SaverDrift : SaverScene
    {
        const int N = 6;
        readonly Canvas canvas = new Canvas();
        readonly Ellipse[] blobs = new Ellipse[N];
        readonly GradientStop[] inner = new GradientStop[N], mid = new GradientStop[N], outer = new GradientStop[N];
        readonly double strength;
        double painted = -1;

        public SaverDrift(double strength)
        {
            this.strength = strength;
            Root.Background = new SolidColorBrush(Color.FromRgb(8, 8, 24));
            for (int i = 0; i < N; i++)
            {
                inner[i] = new GradientStop(Colors.Transparent, 0); mid[i] = new GradientStop(Colors.Transparent, 0.45); outer[i] = new GradientStop(Colors.Transparent, 1);
                var br = new RadialGradientBrush { GradientStops = new GradientStopCollection { inner[i], mid[i], outer[i] } };
                blobs[i] = new Ellipse { Fill = br, RenderTransform = new TranslateTransform(), CacheMode = new BitmapCache(0.2) };
                canvas.Children.Add(blobs[i]);
            }
            Root.Children.Add(canvas);
        }

        public override void Frame(double t, double w, double h)
        {
            double d = Math.Max(w, h) * 1.05;
            bool paint = painted < 0 || t - painted >= 0.5;
            if (paint) painted = t;
            for (int i = 0; i < N; i++)
            {
                if (blobs[i].Width != d) blobs[i].Width = blobs[i].Height = d;
                double x = w * (0.5 + 0.48 * Math.Sin(t * (0.061 + 0.013 * i) + i * 2.1)), y = h * (0.5 + 0.48 * Math.Cos(t * (0.047 + 0.011 * i) + i * 1.3));
                var m = (TranslateTransform)blobs[i].RenderTransform;
                m.X = x - d / 2; m.Y = y - d / 2;
                if (!paint) continue;
                double hue = 205 + i * 34 + 55 * Math.Sin(t * 0.035 + i);
                inner[i].Color = Hue(hue, 0.82, strength, 215); mid[i].Color = Hue(hue + 12, 0.85, strength * 0.85, 100); outer[i].Color = Hue(hue + 24, 0.9, strength * 0.6, 0);
            }
        }
    }

    // Interlaced rosettes of fine lines, turning and breathing. The lines are drawn once into six GPU textures
    // (odd and even lines of three rings); each frame only turns and scales those.
    class SaverArabesque : SaverScene
    {
        const int Groups = 6;
        readonly Canvas canvas = new Canvas();
        readonly Canvas[] group = new Canvas[Groups];
        readonly RotateTransform[] turn = new RotateTransform[Groups];
        readonly ScaleTransform[] grow = new ScaleTransform[Groups];
        double builtW, builtH;

        public SaverArabesque()
        {
            Root.Background = new RadialGradientBrush(Color.FromRgb(22, 18, 52), Color.FromRgb(3, 3, 10)) { RadiusX = 0.75, RadiusY = 0.75 };
            for (int i = 0; i < Groups; i++)
            {
                turn[i] = new RotateTransform(); grow[i] = new ScaleTransform();
                var g = new TransformGroup(); g.Children.Add(grow[i]); g.Children.Add(turn[i]);
                group[i] = new Canvas { RenderTransform = g, CacheMode = new BitmapCache(1) };
                canvas.Children.Add(group[i]);
            }
            Root.Children.Add(canvas);
        }

        static Geometry Rosette(double radius, int petals, double depth)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                const int steps = 360;
                for (int i = 0; i <= steps; i++)
                {
                    double a = i * 2 * Math.PI / steps, r = radius * (1 - depth + depth * Math.Cos(petals * a));
                    var p = new Point(r * Math.Cos(a), r * Math.Sin(a));
                    if (i == 0) c.BeginFigure(p, false, true); else c.LineTo(p, true, true);
                }
            }
            g.Freeze();
            return g;
        }

        public override void Frame(double t, double w, double h)
        {
            if (w != builtW || h != builtH)
            {
                builtW = w; builtH = h;
                double r = Math.Min(w, h) * 0.5;
                for (int i = 0; i < Groups; i++) { group[i].Children.Clear(); Canvas.SetLeft(group[i], w / 2); Canvas.SetTop(group[i], h / 2); }
                for (int i = 0; i < 21; i++)
                {
                    int ring = i / 7, k = i % 7;
                    var ink = new SolidColorBrush(Hue(190 + ring * 75 + k * 9, 0.62, 1, (byte)(195 - k * 18)));
                    ink.Freeze();
                    group[ring * 2 + k % 2].Children.Add(new Shape { Data = Rosette(r * (1.08 - ring * 0.3 - k * 0.022), new[] { 12, 8, 6 }[ring], 0.09 + k * 0.022), Stroke = ink, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round });
                }
            }
            for (int i = 0; i < Groups; i++)
            {
                int ring = i / 2, odd = i % 2;
                turn[i].Angle = (ring % 2 == 0 ? 1 : -1) * t * (2.2 + ring * 1.4) + (odd == 0 ? 1 : -1) * 11 * Math.Sin(t * 0.17 + ring);
                grow[i].ScaleX = grow[i].ScaleY = 0.97 + 0.05 * Math.Sin(t * 0.31 + odd * 1.6 + ring * 2);
            }
        }
    }

    // Large time and date over a dimmed Drift.
    class SaverClock : SaverScene
    {
        readonly SaverDrift back = new SaverDrift(0.55);
        readonly Canvas canvas = new Canvas();
        readonly Shape time = new Shape { Fill = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)) };
        readonly Shape date = new Shape { Fill = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)) };
        string shown;

        public SaverClock()
        {
            Root.Children.Add(back.Root);
            canvas.Children.Add(date); canvas.Children.Add(time);
            Root.Children.Add(canvas);
        }

        public override void Frame(double t, double w, double h)
        {
            back.Frame(t, w, h);
            DateTime now = DateTime.Now;
            bool h24 = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H");
            string a = now.ToString(h24 ? "HH:mm" : "h:mm", CultureInfo.InvariantCulture), b = now.ToString("dddd, d MMMM", CultureInfo.InvariantCulture);
            string key = a + b + w + "x" + h;
            if (key == shown) return;
            shown = key;
            double big = Math.Min(h * 0.30, w * 0.22), small = big * 0.17, wide;
            time.Data = TextShape(a, "Inter-SemiBold", big, out wide);
            Canvas.SetLeft(time, (w - wide) / 2); Canvas.SetTop(time, h * 0.5 + big * 0.36);
            date.Data = TextShape(b, "Inter-Medium", small, out wide);
            Canvas.SetLeft(date, (w - wide) / 2); Canvas.SetTop(date, h * 0.5 - big * 0.58);
        }
    }

    // A scene with nothing to show: Drift with one line saying why.
    class SaverNotice : SaverScene
    {
        readonly SaverDrift back = new SaverDrift(0.5);
        readonly Canvas canvas = new Canvas();
        readonly Shape line = new Shape { Fill = Brushes.White };
        readonly string text;

        public SaverNotice(string text)
        {
            this.text = text;
            Root.Children.Add(back.Root); canvas.Children.Add(line); Root.Children.Add(canvas);
        }

        public override void Frame(double t, double w, double h)
        {
            back.Frame(t, w, h);
            double wide;
            line.Data = TextShape(text, "Inter-Medium", Math.Max(16, w / 70), out wide);
            Canvas.SetLeft(line, (w - wide) / 2); Canvas.SetTop(line, h * 0.55);
        }
    }

    // Slideshow with a slow zoom and crossfade.
    class SaverPhotos : SaverScene
    {
        const double Hold = 8, Fade = 1.6;

        public string Current { get { return shownFile[front]; } }
        readonly string[] shownFile = new string[2];
        string nextFile;

        public class Library
        {
            public readonly Task<List<string>> Files;
            public Library(string folder) { Files = Task.Run(() => Find(folder, new[] { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".gif" })); }
        }

        // Media files in a folder and its subfolders (or the one file named), shuffled. Never throws.
        internal static List<string> Find(string path, string[] types)
        {
            var found = new List<string>();
            if (string.IsNullOrWhiteSpace(path)) return found;
            if (File.Exists(path)) { found.Add(path); return found; }
            var todo = new Queue<string>(); todo.Enqueue(path);
            while (todo.Count > 0 && found.Count < 5000)
            {
                string dir = todo.Dequeue();
                try
                {
                    found.AddRange(Directory.GetFiles(dir).Where(f => types.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())));
                    foreach (string sub in Directory.GetDirectories(dir)) if ((File.GetAttributes(sub) & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0) todo.Enqueue(sub);
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            var rng = new Random();
            return found.OrderBy(x => rng.Next()).ToList();
        }

        readonly Library library;
        readonly int pixels;
        readonly Image[] pic = new Image[2];
        readonly double[] born = { -1, -1 };
        Task<BitmapSource> next;
        SaverNotice notice;
        int front = 1, index, failed;

        readonly bool red;

        public SaverPhotos(Library library, int pixels, bool red = false)
        {
            this.library = library; this.pixels = pixels; this.red = red;
            for (int i = 0; i < 2; i++)
            {
                var g = new TransformGroup(); g.Children.Add(new ScaleTransform()); g.Children.Add(new TranslateTransform());
                pic[i] = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, RenderTransform = g, RenderTransformOrigin = new Point(0.5, 0.5), Opacity = 0 };
                RenderOptions.SetBitmapScalingMode(pic[i], BitmapScalingMode.Linear);
                Root.Children.Add(pic[i]);
            }
        }

        // Night look: the picture's brightness in the red channel only.
        static BitmapSource Redden(BitmapSource picture)
        {
            var src = new FormatConvertedBitmap(picture, PixelFormats.Bgr32, null, 0);
            int w = src.PixelWidth, h = src.PixelHeight;
            var px = new byte[w * h * 4];
            src.CopyPixels(px, w * 4, 0);
            for (int i = 0; i < px.Length; i += 4) { px[i + 2] = (byte)((px[i] * 29 + px[i + 1] * 150 + px[i + 2] * 77) >> 8); px[i] = px[i + 1] = 0; }
            var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, w * 4);
            b.Freeze();
            return b;
        }

        static BitmapSource Load(string file, int width)
        {
            byte[] data = File.ReadAllBytes(file);
            int turn = 0;
            try
            {
                var meta = BitmapFrame.Create(new MemoryStream(data), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Metadata as BitmapMetadata;
                object o = meta == null ? null : meta.GetQuery("System.Photo.Orientation");
                int v = o == null ? 1 : Convert.ToInt32(o);
                turn = v == 3 ? 180 : v == 6 ? 90 : v == 8 ? 270 : 0;
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            var b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.StreamSource = new MemoryStream(data);
            b.DecodePixelWidth = width; b.EndInit(); b.Freeze();
            if (turn == 0) return b;
            var r = new TransformedBitmap(b, new RotateTransform(turn)); r.Freeze();
            return r;
        }

        public override void Frame(double t, double w, double h)
        {
            if (notice != null) { notice.Frame(t, w, h); return; }
            if (!library.Files.IsCompleted) return;
            List<string> files = library.Files.Result;
            if (files.Count == 0 || failed >= Math.Min(files.Count, 20))
            {
                notice = new SaverNotice("Choose a photo folder in MacDock Settings > Screensaver");
                Root.Children.Add(notice.Root);
                return;
            }
            if (next == null) { string f = files[index++ % files.Count]; int px = pixels; bool r = red; nextFile = f; next = Task.Run(() => r ? Redden(Load(f, px)) : Load(f, px)); }
            bool due = born[front] < 0 || (t - born[front] >= Hold && files.Count > 1);
            if (due && next.IsCompleted)
            {
                if (next.IsFaulted) { failed++; Program.Log("SAVER photo: " + next.Exception.InnerException.Message); next = null; return; }
                failed = 0;
                front = 1 - front;
                pic[front].Source = next.Result; born[front] = t; shownFile[front] = nextFile;
                Panel.SetZIndex(pic[front], 1); Panel.SetZIndex(pic[1 - front], 0);
                next = null;
                if (files.Count == 1) next = new TaskCompletionSource<BitmapSource>().Task; // nothing else to load
            }
            for (int i = 0; i < 2; i++)
            {
                if (born[i] < 0) continue;
                double age = t - born[i];
                // The old picture stays opaque underneath while the new one fades in over it.
                pic[i].Opacity = i == front ? Math.Min(1, age / Fade) : 1;
                var g = (TransformGroup)pic[i].RenderTransform;
                var s = (ScaleTransform)g.Children[0]; var m = (TranslateTransform)g.Children[1];
                double k = 1.02 + 0.09 * (1 - Math.Exp(-age / 14));
                s.ScaleX = s.ScaleY = k;
                m.X = (i == 0 ? 1 : -1) * w * (k - 1) * 0.35 * Math.Min(1, age / (Hold + Fade));
            }
        }
    }

    // One decoder for all displays: the user's own video file, or every video in a folder in turn, muted and looping.
    class SaverVideo
    {
        readonly MediaPlayer player = new MediaPlayer { IsMuted = true, Volume = 0 };
        public readonly VideoDrawing Drawing = new VideoDrawing { Rect = new Rect(0, 0, 16, 9) };
        public string Problem;
        List<string> files;
        int index, failed;

        bool opened, ready;
        TimeSpan seen;
        int moved;

        // True once frames are really coming: opened, and the position has moved a few times.
        public bool Ready
        {
            get
            {
                if (ready || !opened) return ready;
                TimeSpan now = player.Position;
                if (now != seen) { seen = now; moved++; }
                if (moved >= 3) { ready = true; Program.Log("SAVER video playing at " + now.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s"); }
                return ready;
            }
        }

        public SaverVideo(string path, double at = 0)
        {
            Drawing.Player = player;
            player.MediaOpened += (s, e) => { opened = true; failed = 0; if (at > 0 && player.NaturalDuration.HasTimeSpan) { double length = player.NaturalDuration.TimeSpan.TotalSeconds; if (length > 1) player.Position = TimeSpan.FromSeconds(at % length); at = 0; } if (player.NaturalVideoWidth > 0) Drawing.Rect = new Rect(0, 0, player.NaturalVideoWidth, player.NaturalVideoHeight); Program.Log("SAVER video " + player.NaturalVideoWidth + "x" + player.NaturalVideoHeight); };
            player.MediaEnded += (s, e) => { if (files.Count == 1) { player.Position = TimeSpan.Zero; player.Play(); } else Next(); };
            player.MediaFailed += (s, e) => { Program.Log("SAVER video failed: " + e.ErrorException.Message); failed++; Next(); };
            var load = Task.Run(() => SaverPhotos.Find(path, new[] { ".mp4", ".mov", ".m4v", ".wmv", ".mkv", ".avi", ".webm" }));
            load.ContinueWith(x => Drawing.Dispatcher.BeginInvoke((Action)(() => { files = x.Result; if (files.Count == 0) Problem = "Choose a video in MacDock Settings > Screensaver"; else Next(); })));
        }

        void Next()
        {
            if (failed >= Math.Min(files.Count, 10)) { Problem = "Windows can't play this video (HEVC needs the HEVC Video Extensions)"; return; }
            player.Open(new Uri(files[index++ % files.Count]));
            player.Play();
        }

        public void Hold(bool still) { if (still) player.Pause(); else player.Play(); }

        public void Close() { player.Close(); }
    }

    class SaverVideoScene : SaverScene
    {
        readonly SaverVideo video;
        SaverNotice notice;

        public SaverVideoScene(SaverVideo video)
        {
            this.video = video;
            Root.Children.Add(new Rectangle { Fill = new DrawingBrush(video.Drawing) { Stretch = Stretch.UniformToFill } });
        }

        public override void Frame(double t, double w, double h)
        {
            if (video.Problem != null && notice == null) { notice = new SaverNotice(video.Problem); Root.Children.Add(notice.Root); }
            if (notice != null) notice.Frame(t, w, h);
        }
    }
}
