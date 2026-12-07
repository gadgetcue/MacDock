// Swipe between apps, like swiping between full-screen apps on macOS: the front app slides away and its neighbour slides
// in, following the fingers. Each side is a page of live DWM thumbnails over the wallpaper, matching what the screen shows
// before and after the switch, so the picture can appear and disappear in one step. Apps keep a fixed left-to-right order.
// The window never takes focus or input (clicks pass through it), so it cannot get in the way.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class AppSlide : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Rc { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct ThumbProps { public int Flags; public Rc Dest, Source; public byte Opacity; public int Visible, ClientOnly; }

        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref ThumbProps props);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Rc r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rc r);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [StructLayout(LayoutKind.Sequential)]
        struct Placement { public int Length, Flags, ShowCmd, MinX, MinY, MaxX, MaxY; public Rc Normal; }
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref Placement p);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        const int Gap = 64;          // wallpaper showing between the two pages
        const double Resist = 0.14;  // how far the end of the row gives, as a fraction of the screen

        sealed class Layer { public IntPtr Thumb; public Rectangle Source, Home; }

        static AppSlide current;
        static readonly List<string> order = new List<string>(); // apps, left to right; stays put while switching
        static Bitmap wall;
        static string wallKey;
        static int wallBusy;

        readonly FrameClock clock = new FrameClock();
        readonly VsyncDriver vsync;
        readonly System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 15 };
        readonly Rectangle screen;
        readonly List<Layer> leavingPage = new List<Layer>(), enteringPage = new List<Layer>();
        IntPtr from, to; // either may be zero: the desktop in front, or no app further that way
        int side;        // +1: the new app comes in from the right
        double prog, target, goal = 1, velocity;
        bool driven = true, gone, landed, pushed, restoring;
        AppSlide under;       // the previous swipe's picture, kept on screen until this one covers it
        IntPtr landing;       // the window that must be in front before the picture goes
        int frontSince;
        int lastDrive = Environment.TickCount, landedAt;

        public static bool IsOpen { get { return current != null && !current.IsDisposed && !current.gone; } }

        // side: +1 for the app to the right, -1 for the one to the left.
        public static bool Begin(int side)
        {
            IntPtr front = Win32.GetForegroundWindow();
            AppSlide previous = null;
            if (IsOpen)
            {
                // A new swipe while the last one is settling carries on from where that one was heading. The old picture
                // stays until the new one covers it, so the screen underneath never shows half switched.
                previous = current;
                if (previous.landing != IntPtr.Zero) front = previous.landing;
                else if (!previous.driven && previous.goal > 0 && previous.to != IntPtr.Zero) { front = previous.to; WinUtil.FocusUnder(front); }
                previous.Freeze();
            }
            Screen s = front == IntPtr.Zero ? DockForm.DockScreen : Screen.FromHandle(front);

            var z = new List<IntPtr>();
            NativeMethods.EnumWindows((h, l) => { z.Add(h); return true; }, IntPtr.Zero);
            var running = DockScan.RunningCopy();
            // Every window on this screen, front first; "here" is the open ones. The one being switched to may not be in front yet.
            var all = running.Values.SelectMany(v => v).Where(h => Usable(h) && Screen.FromHandle(h).DeviceName == s.DeviceName).OrderBy(h => z.IndexOf(h)).ToList();
            var here = all.Where(h => !NativeMethods.IsIconic(h)).ToList();
            if (previous != null && all.Contains(front)) { here.Remove(front); here.Insert(0, front); }

            // One page for each app on this screen: its front-most open window, or a minimized one if it has none open.
            var apps = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
            string frontApp = null;
            foreach (KeyValuePair<string, List<IntPtr>> app in running)
            {
                IntPtr first = here.FirstOrDefault(app.Value.Contains);
                if (first == IntPtr.Zero) first = all.FirstOrDefault(app.Value.Contains);
                if (app.Value.Contains(front) && here.Contains(front)) { frontApp = app.Key; apps[app.Key] = front; }
                else if (first != IntPtr.Zero) apps[app.Key] = first;
            }
            order.RemoveAll(a => !apps.ContainsKey(a));
            order.AddRange(apps.Keys.Where(a => !order.Contains(a, StringComparer.OrdinalIgnoreCase)).OrderBy(a => z.IndexOf(apps[a])).ToList());
            if (order.Count == 0) { if (previous != null) previous.Dismiss(); return false; }

            int at = frontApp == null ? -1 : order.FindIndex(a => string.Equals(a, frontApp, StringComparison.OrdinalIgnoreCase));
            int next = at >= 0 ? at + side : side > 0 ? 0 : order.Count - 1;
            // Past the last app the row starts again, so a swipe always goes somewhere (switch: gesture-apps-wrap).
            if ((next < 0 || next >= order.Count) && order.Count > 1 && SetCfg.GetBool("gesture-apps-wrap", true)) next = (next + order.Count) % order.Count;
            var f = new AppSlide(s.Bounds) { side = side, under = previous };
            f.from = at >= 0 ? apps[order[at]] : IntPtr.Zero;
            f.to = next >= 0 && next < order.Count ? apps[order[next]] : IntPtr.Zero;
            current = f;
            f.Open(here, s.WorkingArea);
            Program.Log("App slide: from \"" + Name(f.from) + "\" to \"" + Name(f.to) + "\"" + (previous != null ? ", over the previous one" : ""));
            return true;
        }

        public static void Drive(double p)
        {
            if (!IsOpen || !current.driven) return;
            current.lastDrive = Environment.TickCount;
            current.target = Math.Max(0, Math.Min(1, p));
            current.Kick();
        }

        public static void Settle(bool commit)
        {
            if (!IsOpen || !current.driven) return;
            current.driven = false;
            current.goal = commit && current.to != IntPtr.Zero ? 1 : 0;
            Program.Log("App slide: released at " + current.prog.ToString("0.00") + (current.goal > 0 ? ", switching" : ", back"));
            current.Kick();
        }

        static string Name(IntPtr h) { return h == IntPtr.Zero ? "" : WinUtil.TitleOf(h); }

        // Windows on another virtual desktop or hidden have no page.
        static bool Usable(IntPtr h)
        {
            int cloaked;
            return NativeMethods.IsWindowVisible(h)
                && !(NativeMethods.DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0);
        }

        // Reads the wallpaper at screen size on a worker thread and keeps it for the next swipe.
        public static void PrepareWallpaper(Size size)
        {
            if (Interlocked.Exchange(ref wallBusy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string path = SetSys.GetWallpaper();
                    if (path.Length == 0 || !File.Exists(path)) { wall = null; wallKey = null; return; }
                    string key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" + size;
                    if (key == wallKey) return;
                    using (var src = Image.FromFile(path))
                    {
                        var b = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        using (Graphics g = Graphics.FromImage(b))
                        {
                            float k = Math.Max(size.Width / (float)src.Width, size.Height / (float)src.Height);
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.DrawImage(src, (size.Width - src.Width * k) / 2, (size.Height - src.Height * k) / 2, src.Width * k, src.Height * k);
                        }
                        wall = b; // the old one is left to the collector: the UI thread may be drawing it
                    }
                    wallKey = key;
                }
                catch (Exception ex) { Program.Log("App slide wallpaper: " + ex.Message); }
                finally { Interlocked.Exchange(ref wallBusy, 0); }
            });
        }

        AppSlide(Rectangle bounds)
        {
            screen = bounds;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            DoubleBuffered = true;
            Text = "MacDock App Slide";
            Bounds = bounds;
            vsync = new VsyncDriver(this, Step);
            guard.Tick += (s, e) =>
            {
                if (landing != IntPtr.Zero) Land();
                else if (driven && Environment.TickCount - lastDrive > 1500) Settle(prog > 0.5);
                else if (!driven && Environment.TickCount - lastDrive > 6000) Finish(); // never left on screen
            };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x20 | 0x08000000; // layered, tool window, click-through, never activated
                return cp;
            }
        }

        // windows: every open window on this screen, front first.
        void Open(List<IntPtr> windows, Rectangle work)
        {
            PrepareWallpaper(screen.Size);
            IntPtr h = Handle;
            int off = 1;
            DwmSetWindowAttribute(h, 3, ref off, 4); // no Windows open or close animation on the picture
            SetLayeredWindowAttributes(h, 0, 0, 2);
            Fill(leavingPage, windows, work);
            if (to != IntPtr.Zero)
            {
                // As the screen will look afterwards: the new app above everything except always-on-top windows.
                var after = windows.Where(w => w != to).ToList();
                after.Insert(after.TakeWhile(w => (GetWindowLong(w, -20) & 8) != 0).Count(), to);
                Fill(enteringPage, after, work);
            }
            Apply();
            Show();
            Update(); // paints the wallpaper while the window is still invisible
            if (!Fullscreen.Active) GoUnderChrome();
            // There in one step, once composed. Fading it in or out let the wallpaper show through the app for a moment:
            // Windows applies a window's opacity to its thumbnails and to its background separately.
            DwmFlush();
            SetLayeredWindowAttributes(h, 0, 255, 2);
            DwmFlush();
            DropUnder();
            guard.Start();
            clock.Reset();
            Kick();
        }

        // Places the picture directly below MacDock's own always-on-top windows (menu bar, island, dock and their blur), so
        // they stay visible throughout. Raising them instead left the menu bar covered: it looked on top already.
        void GoUnderChrome()
        {
            uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            IntPtr lowest = IntPtr.Zero;
            NativeMethods.EnumWindows((w, l) =>
            {
                uint pid; NativeMethods.GetWindowThreadProcessId(w, out pid);
                if (pid == self && NativeMethods.IsWindowVisible(w) && (GetWindowLong(w, -20) & 8) != 0 && !(Control.FromHandle(w) is AppSlide)) lowest = w;
                return true;
            }, IntPtr.Zero);
            if (lowest != IntPtr.Zero) SetWindowPos(Handle, lowest, 0, 0, 0, 0, 0x13); // no size, move or activation
        }

        // Registers a page's thumbnails back to front, leaving out windows hidden behind one that fills the work area.
        void Fill(List<Layer> page, List<IntPtr> frontFirst, Rectangle work)
        {
            int count = 0;
            while (count < frontFirst.Count)
            {
                Rc r;
                if (DwmGetWindowAttribute(frontFirst[count++], 9, out r, Marshal.SizeOf(typeof(Rc))) == 0
                    && r.Left <= work.Left + 2 && r.Top <= work.Top + 2 && r.Right >= work.Right - 2 && r.Bottom >= work.Bottom - 2) break;
            }
            for (int i = count - 1; i >= 0; i--)
            {
                Layer l = Register(frontFirst[i]);
                if (l != null) page.Add(l);
            }
        }

        Layer Register(IntPtr window)
        {
            var p = new Layer();
            if (NativeMethods.IsIconic(window)) return Minimized(window, p);
            Rc outer, seen;
            if (DwmRegisterThumbnail(Handle, window, out p.Thumb) != 0) return null;
            if (!GetWindowRect(window, out outer)) { DwmUnregisterThumbnail(p.Thumb); return null; }
            if (DwmGetWindowAttribute(window, 9, out seen, Marshal.SizeOf(typeof(Rc))) != 0) seen = outer;
            int w = Math.Max(1, seen.Right - seen.Left), ht = Math.Max(1, seen.Bottom - seen.Top);
            p.Source = new Rectangle(seen.Left - outer.Left, seen.Top - outer.Top, w, ht);
            p.Home = new Rectangle(seen.Left - screen.Left, seen.Top - screen.Top, w, ht);
            return p;
        }

        // A minimized window has no place on screen: it is shown where it will be restored to.
        Layer Minimized(IntPtr window, Layer p)
        {
            var place = new Placement { Length = Marshal.SizeOf(typeof(Placement)) };
            if (DwmRegisterThumbnail(Handle, window, out p.Thumb) != 0) return null;
            if (!GetWindowPlacement(window, ref place)) { DwmUnregisterThumbnail(p.Thumb); return null; }
            Screen s = Screen.FromHandle(window);
            Rectangle work = s.WorkingArea;
            Rc n = place.Normal;
            // Flag 2: it was maximized. The normal position is measured from the work area's origin.
            Rectangle at = (place.Flags & 2) != 0 ? work : new Rectangle(n.Left + work.Left - s.Bounds.Left, n.Top + work.Top - s.Bounds.Top, n.Right - n.Left, n.Bottom - n.Top);
            p.Home = new Rectangle(at.Left - screen.Left, at.Top - screen.Top, at.Width, at.Height);
            return p;
        }

        void Kick() { if (!vsync.Active) vsync.Wake(); }

        void Step()
        {
            if (gone || landed) { vsync.Sleep(); return; }
            double dt = vsync.Frame(clock.Next()), aim = driven ? target : goal;
            if (Motion.Reduced) prog = aim;
            else if (driven)
            {
                double step = (aim - prog) * (1 - Math.Exp(-dt * 45));
                velocity += (step / dt - velocity) * 0.4;
                prog += step;
            }
            else
            {
                // A critically damped spring that starts at the fingers' speed.
                var s = new Spring(prog) { Velocity = velocity };
                s.Step(aim, 17, 1, dt);
                velocity = s.Velocity; prog = Math.Max(0, Math.Min(1, s.Value));
            }
            bool there = Math.Abs(aim - prog) < 0.001 && (driven || Math.Abs(velocity) < 0.04);
            if (there) { prog = aim; velocity = 0; }
            Apply();
            if (!there) return;
            vsync.Sleep();
            if (driven) return;
            if (goal > 0) Arrive(to);
            else if (under == null && from != IntPtr.Zero && Win32.GetForegroundWindow() != from && cameOver) Arrive(from); // back to an app that was still on its way
            else Finish();
        }

        // Brings the app forward underneath the finished picture (never above it).
        void Arrive(IntPtr window)
        {
            restoring = NativeMethods.IsIconic(window); landed = true; landing = window; landedAt = Environment.TickCount; frontSince = 0; pushed = false;
            WinUtil.FocusUnder(window);
        }

        // Waits until that app really is in front, gives it a few refreshes to draw, then removes the picture. A busy app
        // can take a second to come forward; removing the picture sooner showed the old app again for that long.
        void Land()
        {
            int now = Environment.TickCount;
            IntPtr fg = Win32.GetForegroundWindow();
            bool front = fg == landing || (fg != IntPtr.Zero && GetAncestor(fg, 3) == landing);
            if (!front)
            {
                frontSince = 0;
                if (!pushed && now - landedAt > 700) { pushed = true; WinUtil.Focus(landing); } // the quiet way was refused
                if (now - landedAt > 3000) { Program.Log("App slide: never came to the front"); Finish(); }
                return;
            }
            if (frontSince == 0) frontSince = now;
            if (now - frontSince < (restoring ? 400 : 150)) return; // a restored window takes longer to draw
            Program.Log("App slide: in front after " + (frontSince - landedAt) + " ms" + (pushed ? " (pushed)" : ""));
            Finish();
        }

        bool cameOver; // this picture replaced one whose app had not necessarily arrived

        void DropUnder()
        {
            if (under != null) { under.Dismiss(); under = null; cameOver = true; }
        }

        // Stops all activity but leaves the picture where it is.
        void Freeze() { gone = true; guard.Stop(); vsync.Sleep(); }

        void Dismiss() { gone = true; DropUnder(); Vanish(); }

        // Invisible first, and only then closed: closing releases the thumbnails while the window is still on screen, which
        // showed one frame of bare wallpaper just as the new app appeared.
        void Vanish()
        {
            if (IsDisposed) return;
            if (IsHandleCreated) { SetLayeredWindowAttributes(Handle, 0, 0, 2); DwmFlush(); }
            Close();
        }

        void Apply()
        {
            int span = screen.Width + Gap;
            // With no app further that way, the page only gives a little and springs back.
            double travel = to != IntPtr.Zero ? prog * span : prog * screen.Width * Resist;
            foreach (Layer l in leavingPage) Place(l, (int)Math.Round(-side * travel));
            foreach (Layer l in enteringPage) Place(l, (int)Math.Round(side * (span - travel)));
        }

        void Place(Layer p, int dx)
        {
            Rectangle d = p.Home;
            var props = new ThumbProps
            {
                Flags = p.Source.IsEmpty ? 1 | 4 | 8 : 1 | 2 | 4 | 8, // destination, source (not for a minimized window), opacity, visible
                Dest = new Rc { Left = d.Left + dx, Top = d.Top, Right = d.Right + dx, Bottom = d.Bottom },
                Source = new Rc { Left = p.Source.Left, Top = p.Source.Top, Right = p.Source.Right, Bottom = p.Source.Bottom },
                Opacity = 255, Visible = 1
            };
            DwmUpdateThumbnailProperties(p.Thumb, ref props);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Bitmap w = wall;
            if (w != null && w.Size == screen.Size) { e.Graphics.DrawImageUnscaled(w, 0, 0); return; }
            e.Graphics.Clear(Color.FromArgb(28, 30, 36));
            Bitmap small = WallpaperThumb.Image; // until the full-size one has been read
            WallpaperThumb.Want();
            if (small != null) try { e.Graphics.DrawImage(small, ClientRectangle); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        void Finish()
        {
            if (gone) return;
            gone = true;
            Vanish();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            gone = true;
            guard.Stop(); guard.Dispose();
            vsync.Dispose();
            base.OnFormClosed(e);
            DropUnder();
            foreach (Layer l in leavingPage.Concat(enteringPage)) DwmUnregisterThumbnail(l.Thumb);
            if (current == this) current = null;
            MemTrim.Soon(2500);
        }
    }
}
