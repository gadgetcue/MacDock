// Live background blur for every glass surface, drawn by Windows' own compositor.
//
// A layered window with per-pixel alpha can't be blurred by DWM, so each glass window ("host") gets a companion window
// just below it. The companion holds Windows.UI.Composition visuals painted with the host backdrop brush (the live,
// blurred picture of whatever is behind), each clipped to an anti-aliased rounded rectangle, so the blur has exactly the
// shape of the dock pill, a tile or a menu. The host keeps drawing the tint, rim and content above it.
//
// A surface only calls Set (its glass shapes, in its own pixels) and, while animating, Transform. Position, size,
// z-order, visibility and fade follow the host automatically (Surface.Present and the host's window messages).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.UI.Composition;

namespace MacDock
{
    struct GlassShape
    {
        public RectangleF Rect;
        public float Radius;
        public GlassShape(RectangleF rect, float radius) { Rect = rect; Radius = radius; }
    }

    static class LiveBlur
    {
        [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICompositorDesktopInterop { [PreserveSig] int CreateDesktopWindowTarget(IntPtr hwnd, bool topmost, out IntPtr target); }

        [StructLayout(LayoutKind.Sequential)] struct DispatcherQueueOptions { public int Size, ThreadType, ApartmentType; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("CoreMessaging.dll")] static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("ntdll.dll")] static extern int RtlGetVersion(ref OsVersion v);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OsVersion { public int Size, Major, Minor, Build, Platform; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Pack; }

        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_HIDEWINDOW = 0x80;

        static readonly Dictionary<IntPtr, Pane> panes = new Dictionary<IntPtr, Pane>(); // UI thread only
        static Timer watch;
        static int uiThread;
        static bool broken, started;
        static object compositor, brush; // Compositor and CompositionBrush, kept untyped so loading this class never needs WinRT

        // True when the blur can really be drawn (Windows 11 and the compositor started).
        public static bool Supported
        {
            get
            {
                if (broken) return false;
                if (started) return true;
                try
                {
                    var v = new OsVersion { Size = Marshal.SizeOf(typeof(OsVersion)) };
                    if (RtlGetVersion(ref v) != 0 || v.Build < 22000) { broken = true; return false; }
                    if (System.Threading.Thread.CurrentThread.GetApartmentState() != System.Threading.ApartmentState.STA) return false;
                    Start();
                    started = true;
                }
                catch (Exception ex) { broken = true; Program.Log("Live blur is not available, using custom glass: " + ex.Message); }
                return started;
            }
        }

        public static bool On { get { return BlurStyle.Native; } }
        // Blur can be drawn for a window made on this thread.
        public static bool Here { get { return On && Supported && System.Threading.Thread.CurrentThread.ManagedThreadId == uiThread; } }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Start()
        {
            IntPtr controller; // lives as long as the app; fails harmlessly if the thread already has a queue
            CreateDispatcherQueueController(new DispatcherQueueOptions { Size = 12, ThreadType = 2, ApartmentType = 0 }, out controller);
            var c = new Compositor();
            brush = c.CreateHostBackdropBrush();
            compositor = c;
            uiThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            watch = new Timer { Interval = 400 }; // follows the setting, Windows' transparency switch and z-order changes
            watch.Tick += (s, e) => { foreach (Pane p in new List<Pane>(panes.Values)) p.Sync(); };
            watch.Start();
        }

        // Opens or closes a see-through window by fading the window itself, its blur with it. A still copy of it
        // (Genie.Pop) has no blur and lies over the window at the hand-over, which flashed flat and dark.
        public static void Ramp(bool open, int ms, Func<bool> current, Action<double> step, Action done)
        {
            var clock = new System.Diagnostics.Stopwatch(); // from the first tick: a slow first paint must not use up the fade
            var t = new Timer { Interval = 10 };
            t.Tick += (s, e) =>
            {
                if (!current()) { t.Dispose(); return; }
                clock.Start();
                double k = Math.Min(1, clock.ElapsedMilliseconds / (double)Math.Max(1, ms)), eased = 1 - (1 - k) * (1 - k);
                step(open ? eased : 1 - eased);
                if (k >= 1) { t.Dispose(); done(); }
            };
            step(open ? 0 : 1);
            t.Start();
        }

        // Makes a window's blur ready before it is first shown, so it is not built (and sent late) behind the first frames.
        public static void Warm(Control host, float radius)
        {
            if (host == null || host.IsDisposed || !host.IsHandleCreated || !Here) return;
            Set(host, new GlassShape(new RectangleF(0, 0, Math.Max(1, host.Width), Math.Max(1, host.Height)), radius));
            Presented(host.Handle, 0);
        }

        public static void Set(Control host, params GlassShape[] shapes) { Set(host, (IList<GlassShape>)shapes); }

        // The glass shapes of a window, in its own pixels. An empty list removes the blur.
        public static void Set(Control host, IList<GlassShape> shapes)
        {
            if (host == null || host.IsDisposed || !host.IsHandleCreated) return;
            try
            {
                Pane p;
                if (!panes.TryGetValue(host.Handle, out p))
                {
                    if (shapes.Count == 0 || !On || System.Threading.Thread.CurrentThread.ManagedThreadId != uiThread) return;
                    p = new Pane(host.Handle);
                    panes[host.Handle] = p;
                }
                p.Shapes(shapes);
                p.Sync();
            }
            catch (Exception ex) { Fail(ex); }
        }

        // The pop animation: the shapes scaled about (ox, oy) and moved down by dy, as the surface draws them.
        public static void Transform(Control host, float scale, float ox, float oy, float dy)
        {
            Pane p;
            if (host == null || !host.IsHandleCreated || !panes.TryGetValue(host.Handle, out p)) return;
            try { p.Transform(scale, ox, oy, dy); } catch (Exception ex) { Fail(ex); }
        }

        // For a host that slides while it animates (Launchpad): the blur window stays at "home" and only its picture
        // follows, so no second window is moved on every frame and both change in the compositor.
        public static void Pin(Control host, Point home)
        {
            Pane p;
            if (host == null || !host.IsHandleCreated || !panes.TryGetValue(host.Handle, out p)) return;
            p.Home = home;
        }

        // For a host that changes width while on screen (the Dock): the blur window spans the whole display and only its
        // picture moves sideways. A window move shows at once but a picture change one commit later, so moving the blur
        // window with the host showed the glass beside it for a frame or two.
        public static void Wide(Control host)
        {
            Pane p;
            if (host == null || !host.IsHandleCreated || !panes.TryGetValue(host.Handle, out p) || p.Wide) return;
            p.Wide = true;
            try { p.Sync(); } catch (Exception ex) { Fail(ex); }
        }

        static readonly HashSet<IntPtr> hidden = new HashSet<IntPtr>();

        // Takes a host's blur off the screen, or puts it back, in the window manager itself: it stays drawn, so it
        // returns complete in the same picture as the call. (The host is cloaked by the caller.)
        public static void Cloak(Control host, bool on)
        {
            if (host == null || host.IsDisposed || !host.IsHandleCreated) return;
            if (on) hidden.Add(host.Handle); else hidden.Remove(host.Handle);
            Pane p;
            if (panes.TryGetValue(host.Handle, out p)) p.Cloak(on);
        }

        // Called after every layered-window present: the blur takes the same place and fade.
        public static void Presented(IntPtr host, byte opacity)
        {
            if (panes.Count == 0) return;
            Pane p;
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != uiThread || !panes.TryGetValue(host, out p)) return;
            try { p.Fade(opacity); p.Sync(); } catch (Exception ex) { Fail(ex); }
        }

        static void Fail(Exception ex)
        {
            broken = true;
            Program.Log("Live blur failed, using custom glass: " + ex);
            foreach (Pane p in new List<Pane>(panes.Values)) p.Dispose();
        }

        // Watches the host: moves, shows, hides, z-order changes and destruction.
        sealed class Hook : NativeWindow
        {
            readonly Pane pane;
            public Hook(Pane pane) { this.pane = pane; }
            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg == 0x47) pane.Sync();          // WM_WINDOWPOSCHANGED
                else if (m.Msg == 0x82) pane.Dispose();  // WM_NCDESTROY
            }
        }

        sealed class BlurWindow : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; } // WM_NCHITTEST: click-through
                base.WndProc(ref m);
            }
        }

        sealed class Pane
        {
            readonly IntPtr host;
            readonly Hook hook;
            readonly BlurWindow window = new BlurWindow();
            readonly object target, root; // DesktopWindowTarget, ContainerVisual
            readonly List<object> visuals = new List<object>(); // SpriteVisual
            readonly List<object> clips = new List<object>();   // CompositionRoundedRectangleGeometry
            GlassShape[] last = new GlassShape[0];
            Rectangle placed;
            byte opacity = 255;
            float tScale = 1, tX, tY, tDy;
            bool shown, syncing, gone;
            public Point? Home; // see Pin
            public bool Wide;   // see LiveBlur.Wide
            int across;         // Wide: how far the host is from the display's left edge
            int slid;           // how far the host is from Home, applied to the visuals

            [MethodImpl(MethodImplOptions.NoInlining)]
            public Pane(IntPtr host)
            {
                this.host = host;
                // popup; tool window, no-activate, no redirection bitmap, layered + transparent so clicks pass to what is below
                window.CreateHandle(new CreateParams { Style = unchecked((int)0x80000000), ExStyle = 0x80 | 0x08000000 | 0x00200000 | 0x80000 | 0x20, Width = 1, Height = 1 });
                int square = 1, on = 1;
                DwmSetWindowAttribute(window.Handle, 33, ref square, 4); // no Windows corner rounding: the visuals are clipped
                DwmSetWindowAttribute(window.Handle, 17, ref on, 4);     // DWMWA_USE_HOSTBACKDROPBRUSH
                var c = (Compositor)compositor;
                IntPtr raw;
                int hr = ((ICompositorDesktopInterop)(object)c).CreateDesktopWindowTarget(window.Handle, false, out raw);
                if (hr != 0) throw new COMException("CreateDesktopWindowTarget", hr);
                var t = (CompositionTarget)Marshal.GetObjectForIUnknown(raw);
                Marshal.Release(raw);
                var r = c.CreateContainerVisual();
                t.Root = r;
                target = t; root = r;
                hook = new Hook(this);
                hook.AssignHandle(host);
                if (hidden.Contains(host)) Cloak(true);
            }

            public void Cloak(bool on) { int v = on ? 1 : 0; DwmSetWindowAttribute(window.Handle, 13, ref v, 4); }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Shapes(IList<GlassShape> shapes)
            {
                bool same = shapes.Count == last.Length;
                for (int i = 0; same && i < last.Length; i++) same = shapes[i].Rect == last[i].Rect && shapes[i].Radius == last[i].Radius;
                if (same) return;
                bool fresh = last.Length == 0 && shapes.Count > 0; // the blur appears (or returns): commit now
                var c = (Compositor)compositor;
                var r = (ContainerVisual)root;
                while (visuals.Count < shapes.Count)
                {
                    SpriteVisual v = c.CreateSpriteVisual();
                    v.Brush = (CompositionBrush)brush;
                    CompositionRoundedRectangleGeometry g = c.CreateRoundedRectangleGeometry();
                    v.Clip = c.CreateGeometricClip(g);
                    r.Children.InsertAtTop(v);
                    visuals.Add(v); clips.Add(g);
                }
                var now = new GlassShape[shapes.Count];
                for (int i = 0; i < visuals.Count; i++)
                {
                    var v = (SpriteVisual)visuals[i];
                    v.IsVisible = i < shapes.Count;
                    if (i >= shapes.Count) continue;
                    GlassShape s = now[i] = shapes[i];
                    var size = new Vector2(Math.Max(0, s.Rect.Width), Math.Max(0, s.Rect.Height));
                    v.Offset = new Vector3(s.Rect.X, s.Rect.Y, 0);
                    v.Size = size;
                    var g = (CompositionRoundedRectangleGeometry)clips[i];
                    g.Size = size;
                    float rad = Math.Max(0, Math.Min(s.Radius, Math.Min(size.X, size.Y) / 2));
                    g.CornerRadius = new Vector2(rad, rad);
                }
                last = now;
                if (Wide || fresh) c.RequestCommitAsync(); // now, not when this thread next waits: the Dock's new picture is sent at once
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Transform(float scale, float ox, float oy, float dy)
            {
                if (scale == tScale && ox == tX && oy == tY && dy == tDy) return;
                tScale = scale; tX = ox; tY = oy; tDy = dy;
                var r = (ContainerVisual)root;
                r.CenterPoint = new Vector3(ox, oy, 0);
                r.Scale = new Vector3(scale, scale, 1);
                r.Offset = new Vector3(across, dy + slid, 0);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void Slide(int by, int sideways)
            {
                if (by == slid && sideways == across) return;
                slid = by; across = sideways;
                ((ContainerVisual)root).Offset = new Vector3(across, tDy + slid, 0);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Fade(byte value)
            {
                if (value == opacity) return;
                opacity = value;
                ((ContainerVisual)root).Opacity = value / 255f;
            }

            public void Sync()
            {
                if (gone || syncing) return;
                syncing = true;
                try
                {
                    RECT r;
                    if (!On || last.Length == 0 || opacity == 0 || !IsWindowVisible(host) || !GetWindowRect(host, out r) || r.Right <= r.Left)
                    {
                        if (shown) SetWindowPos(window.Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_HIDEWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER);
                        shown = false;
                        return;
                    }
                    var at = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                    if (Wide)
                    {
                        Rectangle display = Screen.FromRectangle(at).Bounds;
                        Slide(0, at.X - display.X); at.X = display.X; at.Width = display.Width;
                    }
                    else if (Home.HasValue && r.Left == Home.Value.X) { Slide(r.Top - Home.Value.Y, 0); at.Y = Home.Value.Y; }
                    else Slide(0, 0);
                    bool below = GetWindow(host, 2) == window.Handle; // GW_HWNDNEXT
                    if (shown && below && at == placed) return;
                    // "after the host" puts it directly below, in the same (topmost or normal) layer.
                    SetWindowPos(window.Handle, host, at.X, at.Y, at.Width, at.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    shown = true;
                    placed = at;
                }
                finally { syncing = false; }
            }

            public void Dispose()
            {
                if (gone) return;
                gone = true;
                panes.Remove(host);
                hidden.Remove(host);
                hook.ReleaseHandle();
                try { ((IDisposable)target).Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                window.DestroyHandle();
            }
        }
    }
}
