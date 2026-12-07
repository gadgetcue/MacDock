// Shared motion + rendering plumbing: a frame clock, damped springs, and a persistent layered-window surface.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MacDock
{
    // Time since the previous frame, in seconds. Physics uses this instead of a fixed step, so motion keeps
    // the same speed whether the timer fires at 60 Hz, 64 Hz or stutters under load.
    sealed class FrameClock
    {
        readonly Stopwatch watch = Stopwatch.StartNew();
        long last;

        public double Next()
        {
            long now = watch.ElapsedTicks;
            double dt = (now - last) / (double)Stopwatch.Frequency;
            last = now;
            return Math.Max(0.001, Math.Min(0.05, dt)); // a stall must not make things jump
        }

        // Call when an animation starts after idling, so the first frame doesn't see a huge gap.
        public void Reset() { last = watch.ElapsedTicks; }
    }

    // Drives animation frames at the monitor's refresh rate: a worker waits on the compositor (DwmFlush returns
    // once per refresh) and posts one step to the UI thread per vsync. Idle (no worker wakeups) until Wake().
    // Dt is the smoothed refresh interval; Frame() turns a measured frame gap into a stable physics dt.
    sealed class VsyncDriver : IDisposable
    {
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

        readonly System.Windows.Forms.Control owner;
        readonly Action step;
        readonly System.Threading.ManualResetEventSlim gate = new System.Threading.ManualResetEventSlim(false);
        volatile bool active, closing;
        volatile float dt = DisplayDt(null);
        int pending;
        long busySince, stepEnd, stepBegan; // Stopwatch ticks
        long minGap; // Stopwatch ticks between steps while only slow loops run
        // At most this many steps a second (0: every refresh). For effects that loop at rest, so a fast display costs no extra CPU.
        public int Limit { set { System.Threading.Interlocked.Exchange(ref minGap, value > 0 ? Stopwatch.Frequency / value * 9 / 10 : 0); } }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }
        [DllImport("user32.dll", CharSet = CharSet.Ansi)] static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE dm);

        // Per-monitor vblank wait (D3DKMT): ticks exactly at the refresh rate of the monitor the window is on, even with
        // mixed-rate monitors, where DwmFlush beats between both. Falls back to DwmFlush when unavailable.
        [StructLayout(LayoutKind.Sequential)] struct OpenAdapter { public IntPtr hdc; public uint hAdapter, luidLo; public int luidHi; public uint src; }
        [StructLayout(LayoutKind.Sequential)] struct WaitVblank { public uint hAdapter, hDevice, src; }
        [StructLayout(LayoutKind.Sequential)] struct CloseAdapter { public uint hAdapter; }
        [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromHdc(ref OpenAdapter a);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref CloseAdapter a);
        [DllImport("gdi32.dll")] static extern int D3DKMTWaitForVerticalBlankEvent(ref WaitVblank w);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateDC(string drv, string dev, string port, IntPtr init);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFOEX mi);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX { public int cbSize; public int l, t, r, b, wl, wt, wr, wb, flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dev; }

        // Off: waiting on raw vblank events made the user's monitor glitch while scrolling/hovering. Back to the compositor tick.
        const bool UseVblankWait = false; // per-monitor vblank, self-checking: drops to the compositor tick (DwmFlush) for good if its timing is off
        bool vblankBad; int offRate;
        IntPtr curMon; WaitVblank wait; bool haveWait; volatile bool recheck = true; volatile string devName;
        internal static float DisplayDt(string dev)
        {
            try
            {
                DEVMODE dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                float cached;
                lock (rates) if (rates.TryGetValue(dev ?? "", out cached)) return cached;
                if (EnumDisplaySettings(dev, -1, ref dm) && dm.dmDisplayFrequency > 1)
                {
                    // The fastest mode the monitor offers at the resolution it is showing now.
                    int w = dm.dmPelsWidth, h = dm.dmPelsHeight, hz = dm.dmDisplayFrequency;
                    for (int i = 0; EnumDisplaySettings(dev, i, ref dm); i++)
                        if (dm.dmPelsWidth == w && dm.dmPelsHeight == h && dm.dmDisplayFrequency > hz) hz = dm.dmDisplayFrequency;
                    lock (rates) rates[dev ?? ""] = 1f / hz;
                    return 1f / hz;
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return 1f / 60;
        }

        static readonly System.Collections.Generic.Dictionary<string, float> rates = new System.Collections.Generic.Dictionary<string, float>();
        static volatile int displayGen;
        int seenGen;
        // Displays or scaling changed: every driver reads its monitor's rate again on its next wake or step.
        internal static void DisplaysChanged() { lock (rates) rates.Clear(); displayGen++; }
        static VsyncDriver() { try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => DisplaysChanged(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }

        // UI thread: which monitor is the window on now? Cheap; re-run on every wake and step so a moved window re-targets.
        void CheckMonitor()
        {
            try
            {
                if (!owner.IsHandleCreated) return;
                IntPtr m = MonitorFromWindow(owner.Handle, 2);
                int gen = displayGen;
                if (m == curMon && gen == seenGen) return;
                seenGen = gen;
                MONITORINFOEX mi = new MONITORINFOEX(); mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (!GetMonitorInfo(m, ref mi)) return;
                curMon = m; devName = mi.dev; dt = DisplayDt(mi.dev); recheck = true; // refine from measured ticks if the vblank wait is unavailable
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Worker thread: (re)open the output of the current monitor.
        void OpenOutput()
        {
            recheck = false;
            if (haveWait) { try { CloseAdapter c = new CloseAdapter { hAdapter = wait.hAdapter }; D3DKMTCloseAdapter(ref c); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } haveWait = false; }
            string dev = devName; if (dev == null || !UseVblankWait || vblankBad) return;
            try
            {
                IntPtr dc = CreateDC(dev, null, null, IntPtr.Zero);
                if (dc == IntPtr.Zero) return;
                OpenAdapter oa = new OpenAdapter { hdc = dc };
                int r = D3DKMTOpenAdapterFromHdc(ref oa);
                DeleteDC(dc);
                if (r == 0) { wait = new WaitVblank { hAdapter = oa.hAdapter, src = oa.src }; haveWait = true; }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Blocks until the next vblank of the window's monitor (or a compositor tick if that isn't available).
        void WaitFrame()
        {
            if (recheck) OpenOutput();
            if (haveWait) { try { if (D3DKMTWaitForVerticalBlankEvent(ref wait) == 0) return; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } haveWait = false; }
            // Compositor clock: ticks exactly at the DWM composition rate. DwmFlush returned every 7-20 ms on mixed-rate
            // monitors, halving animation frame rates. Where the clock doesn't tick (timeouts), DwmFlush takes over for a while.
            if (Environment.TickCount - dcompRetryAt >= 0)
            {
                try
                {
                    if (DCompositionWaitForCompositorClock(0, IntPtr.Zero, 25) == 0) { dcompMisses = 0; return; } // 0: a tick
                    if (++dcompMisses >= 4) { dcompMisses = 0; dcompRetryAt = Environment.TickCount + 10000; }
                    else return;
                }
                catch { dcompRetryAt = Environment.TickCount + int.MaxValue / 2; } // not on this Windows
            }
            if (DwmFlush() != 0) System.Threading.Thread.Sleep(4); // DWM off: ~250 Hz polling
        }
        [DllImport("dcomp.dll")] static extern uint DCompositionWaitForCompositorClock(uint count, IntPtr handles, uint timeout);
        int dcompMisses, dcompRetryAt = Environment.TickCount;

        public VsyncDriver(System.Windows.Forms.Control owner, Action step)
        {
            this.owner = owner;
            this.step = step;
            new System.Threading.Thread(Loop) { IsBackground = true, Name = "vsync", Priority = System.Threading.ThreadPriority.AboveNormal }.Start();
        }

        // Steps run on this driver's own thread instead of the UI thread (the step must not touch controls).
        public bool OffThread;
        public bool Active { get { return active; } }
        public double Dt { get { return dt; } }

        public void Wake() { CheckMonitor(); active = true; gate.Set(); }
        public void Sleep() { active = false; gate.Reset(); }

        // The time to advance by for a measured frame gap. Gaps of about one refresh are evened out so springs don't jitter,
        // but the difference is carried over, so motion always runs at real time whatever rate the frames arrive at.
        double lag;
        public double Frame(double real)
        {
            double step = dt;
            if (real >= step * 1.6) { lag = 0; return real; }
            lag += real - step;
            double used = Math.Max(0, step + lag * 0.25);
            lag -= used - step;
            return used;
        }

        void Loop()
        {
            timeBeginPeriod(1);
            long prev = 0;
            while (!closing)
            {
                if (!active) { prev = 0; gate.Wait(250); continue; }
                WaitFrame();
                long t =Stopwatch.GetTimestamp();
                if (prev != 0)
                {
                    double d = (t - prev) / (double)Stopwatch.Frequency;
                    if (!haveWait && d > 1.0 / 300 && d < 1.0 / 30) dt = (float)(dt * 0.85 + d * 0.15);
                    else if (haveWait) { if (d < dt * 0.5 || d > dt * 1.7) { if (++offRate > 12) { vblankBad = true; recheck = true; offRate = 0; } } else if (offRate > 0) offRate--; } // wait ticking off the monitor rate: give up on it
                }
                prev = t;
                if (closing || !active || !owner.IsHandleCreated) continue;
                if (OffThread) { step(); continue; }
                long wait = System.Threading.Interlocked.Read(ref minGap);
                if (wait != 0 && t - System.Threading.Interlocked.Read(ref stepBegan) < wait) continue;
                // WinForms drains a control's callback queue before returning to the message loop, so a frame queued while a slow
                // step is still running keeps input and other windows waiting for good. Queue only between steps, after a
                // short gap. (A step running over 0.5 s is a modal loop, e.g. drag and drop: keep its frames coming.)
                long busy = System.Threading.Interlocked.Read(ref busySince);
                if (busy != 0 && t - busy < Stopwatch.Frequency / 2) continue;
                if (t - System.Threading.Interlocked.Read(ref stepEnd) < Stopwatch.Frequency / 1000) continue;
                if (System.Threading.Interlocked.Exchange(ref pending, 1) == 0)
                {
                    try { owner.BeginInvoke(new Action(RunStep)); }
                    catch { System.Threading.Interlocked.Exchange(ref pending, 0); }
                }
            }
        }

        void RunStep()
        {
            long was = System.Threading.Interlocked.Exchange(ref busySince, Stopwatch.GetTimestamp());
            System.Threading.Interlocked.Exchange(ref pending, 0);
            System.Threading.Interlocked.Exchange(ref stepBegan, Stopwatch.GetTimestamp());
            try { CheckMonitor(); if (active) step(); }
            finally
            {
                System.Threading.Interlocked.Exchange(ref busySince, was);
                System.Threading.Interlocked.Exchange(ref stepEnd, Stopwatch.GetTimestamp());
            }
        }

        public void Dispose() { closing = true; gate.Set(); }
    }

    // Drop-in for a short WinForms Timer used for fades: Tick fires once per display refresh instead of every ~15.6 ms.
    sealed class FrameTimer : IDisposable
    {
        readonly VsyncDriver drv;
        bool disposed;
        public event EventHandler Tick;
        public int Interval { get; set; }
        public FrameTimer(System.Windows.Forms.Control owner) { drv = new VsyncDriver(owner, () => { if (!disposed && Tick != null) Tick(this, EventArgs.Empty); }); }
        public bool Enabled { get { return !disposed && drv.Active; } }
        public void Start() { if (!disposed) drv.Wake(); }
        public void Stop() { drv.Sleep(); }
        public void Dispose() { if (disposed) return; disposed = true; drv.Dispose(); }
    }

    // The macOS-style open/close of status-bar panels and menus: fade, a slight zoom and a short slide from where they
    // were opened. Off in Settings > Menu bar: a plain fade. Windows "Animation effects" off: no animation.
    static class PopAnim
    {
        public const double OpenMs = 200, CloseMs = 120;
        public const float Slide = 7f;
        public static bool On { get { return !Motion.Reduced && SetCfg.GetBool("cc-animation", true); } }
        // Set by every animation frame: slow housekeeping (the blocking collection in MemTrim) waits until motion is over.
        static volatile int touched = Environment.TickCount - 10000;
        public static void Touch() { touched = Environment.TickCount; }
        // UI thread: runs "work" now, or once the current animation is over. Repeated requests become one run.
        public static void WhenStill(Action work)
        {
            if (!Busy) { work(); return; }
            if (!waiting.Add(work)) return;
            var t = new System.Windows.Forms.Timer { Interval = 150 };
            t.Tick += (s, e) => { if (Busy) return; t.Stop(); t.Dispose(); waiting.Remove(work); work(); };
            t.Start();
        }
        static readonly System.Collections.Generic.HashSet<Action> waiting = new System.Collections.Generic.HashSet<Action>();
        public static bool Busy { get { return unchecked(Environment.TickCount - touched) < 500; } }
        public static float Scale(float shown, bool closing) { float from = closing ? 0.97f : 0.96f; return from + (1f - from) * shown; }
    }

    // Damped spring. omega is the natural frequency (rad/s, higher = snappier); zeta is the damping ratio
    // (1 = no overshoot, below 1 overshoots a little). Sub-stepped so large frame gaps stay stable.
    struct Spring
    {
        public double Value, Velocity;

        public Spring(double value) { Value = value; Velocity = 0; }

        public void Step(double target, double omega, double zeta, double dt)
        {
            int steps = Math.Max(1, (int)Math.Ceiling(dt / (1.0 / 960))); // fine steps: the same curve at every refresh rate
            double h = dt / steps;
            if (zeta < 1) zeta = 1; // never overshoot: every spring is at least critically damped
            double k = omega * omega, c = 2 * zeta * omega;
            for (int i = 0; i < steps; i++)
            {
                Velocity += (k * (target - Value) - c * Velocity) * h;
                Value += Velocity * h;
            }
        }

        public bool IsSettled(double target, double tolerance = 0.002)
        {
            return Math.Abs(target - Value) < tolerance && Math.Abs(Velocity) < tolerance * 4;
        }

        public void Snap(double target) { Value = target; Velocity = 0; }
    }

    // A 32-bit premultiplied bitmap backed by a DIB section that stays selected into a memory DC.
    // Drawing goes straight into the memory Windows composites from, so presenting a frame needs no
    // per-frame HBITMAP allocation or pixel copy.
    sealed partial class Surface : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

        public readonly int Width, Height;
        public readonly Bitmap Bitmap;

        readonly IntPtr memDc, dib, oldObject, bits;

        public Surface(int width, int height)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);

            var header = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = Width,
                biHeight = -Height, // top-down
                biPlanes = 1,
                biBitCount = 32
            };
            dib = CreateDIBSection(IntPtr.Zero, ref header, 0, out bits, IntPtr.Zero, 0);
            memDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            oldObject = NativeMethods.SelectObject(memDc, dib);
            Bitmap = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits);
        }

        // A cleared Graphics for one frame. Dispose it before calling Present.
        public Graphics Begin()
        {
            Graphics g = Graphics.FromImage(Bitmap);
            g.Clear(Color.Transparent);
            return g;
        }

        // Like Begin(), but clears only the given region (callers that know what changed).
        public Graphics BeginRegion(Rectangle dirty)
        {
            Graphics g = Graphics.FromImage(Bitmap);
            dirty.Intersect(new Rectangle(0, 0, Width, Height));
            g.SetClip(dirty);
            g.Clear(Color.Transparent);
            g.ResetClip();
            return g;
        }

        // "opacity" fades the whole window (0-255) on top of the per-pixel alpha.
        public void Present(IntPtr hwnd, int x, int y, byte opacity = 255)
        {
            var size = new NativeMethods.SIZE { cx = Width, cy = Height };
            var src = new NativeMethods.POINT();
            var dst = new NativeMethods.POINT { X = x, Y = y };
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 };
            if (GlassBase > 0 && GlassBase < 255) SeeThrough(new Rectangle(0, 0, Width, Height));
            IntPtr from = ThemeFade.Presenting(this, hwnd, opacity).memDc; // a theme cross-fade sends its own picture
            NativeMethods.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, from, ref src, 0, ref blend, 2);
            LiveBlur.Presented(hwnd, opacity);
        }

        // Shows the bitmap from row "row" down in a window that much shorter: content sliding out above a screen edge without
        // the window ever reaching onto a monitor beyond it.
        public void PresentFrom(IntPtr hwnd, int x, int y, int row)
        {
            var size = new NativeMethods.SIZE { cx = Width, cy = Height - row };
            var src = new NativeMethods.POINT { Y = row };
            var dst = new NativeMethods.POINT { X = x, Y = y };
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            if (GlassBase > 0 && GlassBase < 255) SeeThrough(new Rectangle(0, 0, Width, Height));
            IntPtr from = ThemeFade.Presenting(this, hwnd, 255).memDc;
            NativeMethods.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, from, ref src, 0, ref blend, 2);
            LiveBlur.Presented(hwnd, 255);
        }

        [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow")]
        static extern bool UpdateAlphaOnly(IntPtr hwnd, IntPtr dstDc, IntPtr dstAt, IntPtr size, IntPtr srcDc, IntPtr srcAt, uint key, ref NativeMethods.BLENDFUNCTION blend, uint flags);

        // Changes only the opacity of what the window already shows: no pixels are sent, so it fits any refresh rate.
        public static bool Fade(IntPtr hwnd, byte opacity)
        {
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 };
            if (!UpdateAlphaOnly(hwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, 2)) return false;
            ThemeFade.Opacity(hwnd, opacity);
            LiveBlur.Presented(hwnd, opacity);
            return true;
        }

        // Moves the window and sets its opacity without sending pixels again.
        public static bool Move(IntPtr hwnd, int x, int y, byte opacity)
        {
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 };
            IntPtr at = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt32(at, 0, x); Marshal.WriteInt32(at, 4, y);
                if (!UpdateAlphaOnly(hwnd, IntPtr.Zero, at, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, 2)) return false;
            }
            finally { Marshal.FreeHGlobal(at); }
            ThemeFade.Opacity(hwnd, opacity);
            LiveBlur.Presented(hwnd, opacity);
            return true;
        }

        // Over the live blur: how opaque pure black stays (0 or 255 = as drawn). Brighter pixels stay more opaque, so
        // text and icons keep their strength. Safe to apply twice: alpha is only ever lowered to the same value.
        public byte GlassBase;
        public void Prepare(Rectangle area) { if (GlassBase > 0 && GlassBase < 255) SeeThrough(area); }
        unsafe void SeeThrough(Rectangle area)
        {
            area.Intersect(new Rectangle(0, 0, Width, Height));
            if (area.Width <= 0 || area.Height <= 0) return;
            uint floor = GlassBase;
            System.Threading.Tasks.Parallel.For(area.Top, area.Bottom, y =>
            {
                uint* d = (uint*)bits + (long)y * Width;
                for (int x = area.Left; x < area.Right; x++)
                {
                    uint c = d[x], a = c >> 24;
                    if (a <= floor) continue;
                    uint r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255, m = r > g ? (r > b ? r : b) : (g > b ? g : b);
                    uint to = floor + (255 - floor) * m / 255;
                    if (to < a) d[x] = (c & 0x00FFFFFFu) | (to << 24);
                }
            });
        }

        [DllImport("msimg32.dll")]
        static extern bool AlphaBlend(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, NativeMethods.BLENDFUNCTION blend);

        [DllImport("gdi32.dll")] static extern int SaveDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern bool RestoreDC(IntPtr hdc, int saved);
        [DllImport("gdi32.dll")] static extern int IntersectClipRect(IntPtr hdc, int left, int top, int right, int bottom);

        // Composites all of "source" stretched into "dest", limited to "clip".
        public void BlendScaled(Surface source, Rectangle dest, Rectangle clip, byte opacity)
        {
            if (dest.Width <= 0 || dest.Height <= 0 || clip.Width <= 0 || clip.Height <= 0) return;
            int saved = SaveDC(memDc);
            IntersectClipRect(memDc, clip.Left, clip.Top, clip.Right, clip.Bottom);
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 };
            AlphaBlend(memDc, dest.X, dest.Y, dest.Width, dest.Height, source.memDc, 0, 0, source.Width, source.Height, blend);
            RestoreDC(memDc, saved);
        }

        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

        // A plain copy (no blending), the cheapest way to restore a background: both surfaces share coordinates after "at".
        public void Copy(Surface source, Point at, Rectangle area)
        {
            area.Intersect(new Rectangle(0, 0, Width, Height));
            area.Intersect(new Rectangle(at.X, at.Y, source.Width, source.Height));
            if (area.Width > 0 && area.Height > 0) BitBlt(memDc, area.X, area.Y, area.Width, area.Height, source.memDc, area.X - at.X, area.Y - at.Y, 0x00CC0020);
        }

        // The whole surface redrawn as "source" (same size) shrunk to "scale" about (ox, oy), bilinear. Cheap enough to run
        // every refresh on a panel-sized surface (AlphaBlend only point-samples, which makes text shimmer).
        // "lift" raises the picture by that many pixels, fractions included (moving the window could only step whole pixels).
        public unsafe void ScaleFrom(Bitmap source, float scale, float ox, float oy, float lift, Rectangle area = default(Rectangle))
        {
            int sw = Math.Min(source.Width, Width), sh = Math.Min(source.Height, Height);
            BitmapData data = source.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                byte* from = (byte*)data.Scan0;
                int stride = data.Stride, width = Width;
                if (area.IsEmpty) area = new Rectangle(0, 0, Width, Height); else area.Intersect(new Rectangle(0, 0, Width, Height));
                int left = area.Left, right = area.Right; // only "area" is written
                int step = (int)(65536 / Math.Max(0.5f, scale));
                int x0 = (int)((ox + (0.5f - ox) / scale - 0.5f) * 65536); // source position of destination column 0 (16.16)
                System.Threading.Tasks.Parallel.For(area.Top, area.Bottom, y =>
                {
                    uint* d = (uint*)bits + (long)y * width;
                    int v = (int)((oy + (y + 0.5f + lift - oy) / scale - 0.5f) * 65536);
                    if (v <= -65536 || v >= sh << 16) { for (int x = left; x < right; x++) d[x] = 0; return; }
                    int row = v >> 16;
                    uint fy = (uint)(v >> 8) & 255;
                    uint* a = (uint*)(from + (long)Math.Max(0, row) * stride), b = (uint*)(from + (long)Math.Min(sh - 1, row + 1) * stride);
                    for (int x = left, u = x0 + left * step; x < right; x++, u += step)
                    {
                        int col = u >> 16;
                        if (u < 0 || col >= sw - 1) { d[x] = 0; continue; } // the panel's transparent margin
                        uint fx = (uint)(u >> 8) & 255;
                        d[x] = Mix(Mix(a[col], a[col + 1], fx), Mix(b[col], b[col + 1], fx), fy);
                    }
                });
            }
            finally { source.UnlockBits(data); }
        }

        // "f" of 256 towards q, two channels per multiply.
        static uint Mix(uint p, uint q, uint f)
        {
            if (p == q) return p;
            uint g = 256 - f;
            return ((((p & 0x00FF00FF) * g + (q & 0x00FF00FF) * f) >> 8) & 0x00FF00FF) | ((((p >> 8) & 0x00FF00FF) * g + ((q >> 8) & 0x00FF00FF) * f) & 0xFF00FF00);
        }

        [DllImport("gdi32.dll")] static extern bool PatBlt(IntPtr dc, int x, int y, int w, int h, int rop);

        // Back to fully transparent.
        public void Clear(Rectangle area)
        {
            area.Intersect(new Rectangle(0, 0, Width, Height));
            if (area.Width > 0 && area.Height > 0) PatBlt(memDc, area.X, area.Y, area.Width, area.Height, 0x42);
        }

        // Blend limited to a shape given in this surface's pixels.
        public void BlendWithin(Surface source, Point at, System.Drawing.Drawing2D.GraphicsPath shape, byte opacity)
        {
            IntPtr region;
            using (var r = new Region(shape))
            using (Graphics g = Graphics.FromHdc(memDc)) region = r.GetHrgn(g);
            int saved = SaveDC(memDc);
            ExtSelectClipRgn(memDc, region, 1); // RGN_AND
            Blend(source, at, new Rectangle(0, 0, Width, Height), opacity);
            RestoreDC(memDc, saved);
            NativeMethods.DeleteObject(region);
        }
        [DllImport("gdi32.dll")] static extern int ExtSelectClipRgn(IntPtr hdc, IntPtr region, int mode);

        // Writes "source" (placed at "at") over solid black at "opacity" into "area": one pass instead of filling black and
        // then alpha-blending, several times faster on a large panel. Dispose or flush any Graphics on both first.
        public unsafe void OverBlack(Surface source, Point at, Rectangle area, byte opacity)
        {
            area.Intersect(new Rectangle(0, 0, Width, Height));
            if (area.Width <= 0 || area.Height <= 0) return;
            Rectangle from = Rectangle.Empty;
            if (source != null && opacity > 0) from = Rectangle.Intersect(area, new Rectangle(at.X, at.Y, source.Width, source.Height));
            uint op = opacity;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                uint* d = (uint*)bits + (long)y * Width;
                bool row = from.Width > 0 && y >= from.Top && y < from.Bottom;
                int a = row ? from.Left : area.Right, b = row ? from.Right : area.Right, x = area.Left;
                for (; x < a; x++) d[x] = 0xFF000000;
                if (row)
                {
                    uint* s = (uint*)source.bits + (long)(y - at.Y) * source.Width - at.X;
                    uint was = 0, made = 0xFF000000;
                    for (; x < b; x++)
                    {
                        uint c = s[x];
                        if (c != was)
                        {
                            was = c;
                            uint rb = (c & 0x00FF00FF) * op + 0x00800080, gg = ((c >> 8) & 0xFF) * op + 0x80;
                            made = 0xFF000000 | (((rb + ((rb >> 8) & 0x00FF00FF)) >> 8) & 0x00FF00FF) | ((gg + (gg >> 8)) & 0xFF00);
                        }
                        d[x] = made;
                    }
                }
                for (; x < area.Right; x++) d[x] = 0xFF000000;
            }
        }

        // Composites another surface at "at", limited to "clip" (this surface's pixels). Dispose any Graphics on both first.
        public void Blend(Surface source, Point at, Rectangle clip, byte opacity)
        {
            clip.Intersect(new Rectangle(0, 0, Width, Height));
            clip.Intersect(new Rectangle(at.X, at.Y, source.Width, source.Height));
            if (clip.Width <= 0 || clip.Height <= 0) return;
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 };
            AlphaBlend(memDc, clip.X, clip.Y, clip.Width, clip.Height, source.memDc, clip.X - at.X, clip.Y - at.Y, clip.Width, clip.Height, blend);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct UpdateInfo
        {
            public uint cbSize;
            public IntPtr hdcDst, pptDst, psize, hdcSrc, pptSrc;
            public uint crKey;
            public IntPtr pblend;
            public uint dwFlags;
            public IntPtr prcDirty;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref UpdateInfo info);

        // Like Present, but tells Windows that only "dirty" (surface coordinates) changed since the last present, so it
        // doesn't have to refresh the whole window. Falls back to a full present if the call fails.
        public void Present(IntPtr hwnd, int x, int y, byte opacity, Rectangle dirty)
        {
            dirty.Intersect(new Rectangle(0, 0, Width, Height));
            if (dirty.Width <= 0 || dirty.Height <= 0) { Present(hwnd, x, y, opacity); return; }

            IntPtr pDst = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeMethods.POINT)));
            IntPtr pSize = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeMethods.SIZE)));
            IntPtr pSrc = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeMethods.POINT)));
            IntPtr pBlend = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeMethods.BLENDFUNCTION)));
            IntPtr pDirty = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.StructureToPtr(new NativeMethods.POINT { X = x, Y = y }, pDst, false);
                Marshal.StructureToPtr(new NativeMethods.SIZE { cx = Width, cy = Height }, pSize, false);
                Marshal.StructureToPtr(new NativeMethods.POINT(), pSrc, false);
                Marshal.StructureToPtr(new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 }, pBlend, false);
                if (GlassBase > 0 && GlassBase < 255) SeeThrough(dirty);
                if (ThemeFade.Presenting(this, hwnd, opacity) != this) { Present(hwnd, x, y, opacity); return; }
                Marshal.WriteInt32(pDirty, 0, dirty.Left);
                Marshal.WriteInt32(pDirty, 4, dirty.Top);
                Marshal.WriteInt32(pDirty, 8, dirty.Right);
                Marshal.WriteInt32(pDirty, 12, dirty.Bottom);
                var info = new UpdateInfo
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(UpdateInfo)),
                    hdcDst = IntPtr.Zero, pptDst = pDst, psize = pSize, hdcSrc = memDc, pptSrc = pSrc,
                    crKey = 0, pblend = pBlend, dwFlags = 2, prcDirty = pDirty
                };
                if (!UpdateLayeredWindowIndirect(hwnd, ref info)) Present(hwnd, x, y, opacity);
                else LiveBlur.Presented(hwnd, opacity);
            }
            finally
            {
                Marshal.FreeHGlobal(pDst); Marshal.FreeHGlobal(pSize); Marshal.FreeHGlobal(pSrc);
                Marshal.FreeHGlobal(pBlend); Marshal.FreeHGlobal(pDirty);
            }
        }

        public void Dispose()
        {
            ThemeFade.Gone(this);
            Bitmap.Dispose();
            NativeMethods.SelectObject(memDc, oldObject);
            NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(memDc);
        }
    }
}
