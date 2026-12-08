// The "Time of day" picture on the desktop: a click-through window between the wallpaper and the desktop icons holding
// two photographs that Windows' compositor mixes on the graphics card (fades run at the display's refresh rate, nothing
// is redrawn in between). It has its own thread, so a busy desktop and a busy dock can never stall each other.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Composition;

namespace MacDock
{
    static class WpLayer
    {
        [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICompositorDesktopInterop { [PreserveSig] int CreateDesktopWindowTarget(IntPtr hwnd, bool topmost, out IntPtr target); }

        [ComImport, Guid("25297D5C-3AD4-4C9C-B5CF-E36A38512330"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICompositorInterop
        {
            [PreserveSig] int CreateCompositionSurfaceForHandle(IntPtr handle, out IntPtr surface);
            [PreserveSig] int CreateCompositionSurfaceForSwapChain(IntPtr swapChain, out IntPtr surface);
            [PreserveSig] int CreateGraphicsDevice(IntPtr renderingDevice, out IntPtr device);
        }

        [ComImport, Guid("FD04E6E3-FE0C-4C3C-AB19-A07601A576EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICompositionDrawingSurfaceInterop
        {
            [PreserveSig] int BeginDraw(IntPtr updateRect, ref Guid iid, out IntPtr updateObject, out Offset updateOffset);
            [PreserveSig] int EndDraw();
        }

        [StructLayout(LayoutKind.Sequential)] struct Offset { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct Box { public int Left, Top, Front, Right, Bottom, Back; }
        [StructLayout(LayoutKind.Sequential)] struct DispatcherQueueOptions { public int Size, ThreadType, ApartmentType; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void UpdateSubresource(IntPtr context, IntPtr resource, int subresource, ref Box box, IntPtr data, int rowPitch, int depthPitch);
        delegate bool EnumProc(IntPtr h, IntPtr l);

        [DllImport("CoreMessaging.dll")] static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);
        [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags, IntPtr levels, int count, int sdk, out IntPtr device, out int level, out IntPtr context);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, int flags, int ms, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

        sealed class Win : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; } // click-through
                base.WndProc(ref m);
            }
        }

        sealed class Request { public string From, To, Video; public float Mix; public int FadeMs; public bool KeepAll; }

        static readonly object gate = new object();
        static Control invoker;          // lives on the layer's thread
        static Request pending;          // newest picture asked for; null: nothing to show
        static bool posted;
        public static bool Broken { get; private set; }

        public static void Show(string from, string to, float mix, int fadeMs, bool keepAll)
        {
            Post(new Request { From = from, To = to, Mix = mix, FadeMs = fadeMs, KeepAll = keepAll });
        }

        // Where the desktop's video is, in seconds; 0 without one.
        public static double VideoSeconds
        {
            get { try { MediaPlayer p = player; return p == null ? 0 : p.PlaybackSession.Position.TotalSeconds; } catch (Exception ex) { Program.Log(ex); return 0; } }
        }

        // A muted, looping video decoded and drawn by the graphics card; it pauses while nobody can see it.
        public static void ShowVideo(string path) { Post(new Request { Video = path, FadeMs = 600 }); }

        public static void Hide() { lock (gate) if (invoker == null) return; Post(null); }

        static void Post(Request r)
        {
            if (Broken) return;
            lock (gate)
            {
                pending = r;
                if (invoker == null)
                {
                    var ready = new ManualResetEventSlim();
                    var t = new Thread(() =>
                    {
                        var c = new Control(); IntPtr h = c.Handle; invoker = c; ready.Set();
                        Application.Run();
                    });
                    t.IsBackground = true; t.Name = "Wallpaper layer";
                    t.SetApartmentState(ApartmentState.STA);
                    t.Start();
                    if (!ready.Wait(30000)) { Broken = true; return; }
                }
                if (posted) return;
                posted = true;
                invoker.BeginInvoke((Action)Apply);
            }
        }

        // ---- everything below runs on the layer's thread ----

        static Compositor compositor;
        static CompositionGraphicsDevice graphics;
        static IntPtr context;
        static UpdateSubresource upload;
        static Win window;
        static CompositionTarget target;
        static ContainerVisual root, scene;
        static readonly List<SpriteVisual> tops = new List<SpriteVisual>();
        static readonly Dictionary<string, KeyValuePair<IDisposable, CompositionSurfaceBrush>> pictures = new Dictionary<string, KeyValuePair<IDisposable, CompositionSurfaceBrush>>();
        static Request shown;
        static IntPtr parent, above;     // above: the icon window this one must stay under
        static Rectangle area;
        static string layout;
        static System.Windows.Forms.Timer watch, tidy;
        static MediaPlayer player;
        static readonly List<MediaPlayer> old = new List<MediaPlayer>();
        // What each player holds on the graphics card, released with it.
        static readonly Dictionary<MediaPlayer, IDisposable[]> videoParts = new Dictionary<MediaPlayer, IDisposable[]>();
        static bool playing, locked, hooked;
        static int ticks;

        static void Apply()
        {
            Request r;
            lock (gate) { r = pending; posted = false; }
            try { if (r == null) Close(); else Draw(r); }
            catch (Exception ex)
            {
                Broken = true;
                Program.Log("Wallpaper layer not available, showing the nearest photo instead: " + ex.Message);
                try { Close(); } catch (Exception again) { Program.Log(again); }
            }
        }

        static string Screens()
        {
            string s = "";
            foreach (Screen sc in Screen.AllScreens) s += sc.Bounds.ToString();
            return s;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Start()
        {
            if (compositor != null) return;
            IntPtr controller, device;
            CreateDispatcherQueueController(new DispatcherQueueOptions { Size = 12, ThreadType = 2, ApartmentType = 0 }, out controller);
            int level;
            int h = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context); // hardware, BGRA
            if (h < 0) throw new COMException("D3D11CreateDevice", h);
            upload = (UpdateSubresource)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(context), 48 * IntPtr.Size), typeof(UpdateSubresource));
            var c = new Compositor();
            IntPtr dev;
            h = ((ICompositorInterop)(object)c).CreateGraphicsDevice(device, out dev);
            if (h < 0) throw new COMException("CreateGraphicsDevice", h);
            graphics = (CompositionGraphicsDevice)Marshal.GetObjectForIUnknown(dev);
            Marshal.Release(dev);
            compositor = c;
        }

        // Where the window belongs. Windows 11 24H2 and later keep the icons and the wallpaper as children of Progman;
        // earlier versions give the wallpaper its own WorkerW behind the window that holds the icons.
        static bool Place(out IntPtr host, out IntPtr icons)
        {
            host = icons = IntPtr.Zero;
            IntPtr progman = FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return false;
            IntPtr view = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            // Asks the shell to draw the wallpaper in a window of its own, so that something can sit between it and the icons.
            IntPtr result;
            SendMessageTimeout(progman, 0x052C, (IntPtr)0xD, (IntPtr)1, 0, 1000, out result);
            view = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if ((GetWindowLong(progman, -20) & 0x00200000) != 0) { host = progman; icons = view; return view != IntPtr.Zero; }
            IntPtr behind = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) behind = FindWindowEx(IntPtr.Zero, h, "WorkerW", null);
                return behind == IntPtr.Zero;
            }, IntPtr.Zero);
            host = behind != IntPtr.Zero ? behind : FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            return host != IntPtr.Zero;
        }

        static string rates;

        // Every monitor's current refresh rate, written to the log at first and whenever it changes. Nothing here is paced by
        // it: fades are the compositor's own animations and video follows its file's frame times.
        public static void LogRates()
        {
            string s = "";
            foreach (Screen sc in Screen.AllScreens)
                s += (s.Length > 0 ? ", " : "") + sc.DeviceName.TrimStart('\\', '.') + " " + sc.Bounds.Width + "x" + sc.Bounds.Height + " " + Math.Round(1f / VsyncDriver.DisplayDt(sc.DeviceName)) + " Hz";
            if (s == rates) return;
            rates = s;
            Program.Log("Wallpaper displays: " + s);
        }

        static void Open()
        {
            Start();
            if (!Place(out parent, out above)) throw new InvalidOperationException("the desktop window was not found");
            area = SystemInformation.VirtualScreen;
            layout = Screens();
            RECT pr;
            GetWindowRect(parent, out pr);
            window = new Win();
            // child, visible; no redirection bitmap, no-activate (a layered window shows nothing here on current Windows 11)
            window.CreateHandle(new CreateParams { Parent = parent, Style = 0x40000000 | 0x10000000, ExStyle = 0x00200000 | 0x08000000, X = area.X - pr.Left, Y = area.Y - pr.Top, Width = area.Width, Height = area.Height });
            Order();
            IntPtr raw;
            int hr = ((ICompositorDesktopInterop)(object)compositor).CreateDesktopWindowTarget(window.Handle, false, out raw);
            if (hr < 0) throw new COMException("CreateDesktopWindowTarget", hr);
            target = (CompositionTarget)Marshal.GetObjectForIUnknown(raw);
            Marshal.Release(raw);
            root = compositor.CreateContainerVisual();
            target.Root = root;
            if (watch == null)
            {
                watch = new System.Windows.Forms.Timer { Interval = 1000 };
                watch.Tick += (s, e) => { PlayOrPause(); if (++ticks % 3 == 0) Check(); };
                tidy = new System.Windows.Forms.Timer();
                tidy.Tick += (s, e) => { tidy.Stop(); try { Trim(); } catch (Exception ex) { Program.Log(ex); } };
            }
            watch.Start();
            Program.Log("Wallpaper layer on the desktop, " + area.Width + "x" + area.Height + (above != IntPtr.Zero ? " under the icons" : " behind the icon window"));
        }

        static void Order() { Native.SetWindowPos(window.Handle, above != IntPtr.Zero ? above : new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); }

        // Explorer restarted, screens changed or the order was disturbed.
        static void Check()
        {
            if (window == null) return;
            try
            {
                if (window.Handle == IntPtr.Zero || !Native.IsWindow(window.Handle) || !Native.IsWindow(parent) || Screens() != layout)
                {
                    Request r = shown;
                    Close();
                    IntPtr h, i;
                    if (r != null && Place(out h, out i)) Draw(r);
                    else if (r != null) { shown = r; watch.Start(); window = new Win(); } // desktop not back yet: try again
                }
                else if (above != IntPtr.Zero && Native.GetWindow(above, 2) != window.Handle) Order();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void Draw(Request r)
        {
            if (window == null || window.Handle == IntPtr.Zero) Open();
            if (r.Video != null) { DrawVideo(r); return; }
            if (scene != null && shown != null && shown.Video == null && shown.From == r.From && shown.To == r.To)
            {
                foreach (SpriteVisual s in tops) Fade(s, r.Mix, r.FadeMs);
                shown = r;
                if (!r.KeepAll) Later(r.FadeMs);
                return;
            }
            CompositionSurfaceBrush a = Picture(r.From), b = Picture(r.To);
            var next = compositor.CreateContainerVisual();
            tops.Clear();
            RECT wr;
            GetWindowRect(window.Handle, out wr);
            foreach (Screen sc in Screen.AllScreens)
            {
                var at = new Vector3(sc.Bounds.X - area.X, sc.Bounds.Y - area.Y, 0);
                var size = new Vector2(sc.Bounds.Width, sc.Bounds.Height);
                foreach (CompositionSurfaceBrush brush in new[] { a, b })
                {
                    SpriteVisual v = compositor.CreateSpriteVisual();
                    v.Offset = at; v.Size = size; v.Brush = brush;
                    next.Children.InsertAtTop(v);
                    if (brush == b) { v.Opacity = r.Mix; tops.Add(v); }
                }
            }
            Retire();
            Present(next, r);
        }

        static void Present(ContainerVisual next, Request r)
        {
            int ms = scene == null ? 600 : r.FadeMs;
            next.Opacity = 0;
            root.Children.InsertAtTop(next);
            Fade(next, 1, ms);
            scene = next;
            shown = r;
            Later(ms);
        }

        // The player that was on screen stays until the new picture has faded over it.
        static void Retire() { if (player != null) { player.Pause(); old.Add(player); player = null; } }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void DrawVideo(Request r)
        {
            if (player != null && shown != null && shown.Video == r.Video) return;
            Retire();
            if (!hooked)
            {
                hooked = true;
                Microsoft.Win32.SystemEvents.SessionSwitch += (s, e) =>
                {
                    if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock) locked = true;
                    else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) locked = false;
                };
            }
            var p = new MediaPlayer();
            p.CommandManager.IsEnabled = false; // media keys and the system media panel are not for a wallpaper
            p.IsMuted = true;
            p.IsLoopingEnabled = true;
            p.MediaFailed += (s, e) => Program.Log("Aerial video would not play: " + e.Error + " " + e.ErrorMessage);
            SizeSurface(p);
            MediaPlayerSurface frames = p.GetSurface(compositor);
            CompositionSurfaceBrush brush = compositor.CreateSurfaceBrush(frames.CompositionSurface);
            brush.Stretch = CompositionStretch.UniformToFill;
            var source = Windows.Media.Core.MediaSource.CreateFromStorageFile(WinRt.Wait(Windows.Storage.StorageFile.GetFileFromPathAsync(r.Video)));
            p.Source = source;
            videoParts[p] = new[] { (IDisposable)brush, (object)frames as IDisposable, (object)source as IDisposable };
            var next = compositor.CreateContainerVisual();
            tops.Clear();
            foreach (Screen sc in Screen.AllScreens)
            {
                SpriteVisual v = compositor.CreateSpriteVisual();
                v.Offset = new Vector3(sc.Bounds.X - area.X, sc.Bounds.Y - area.Y, 0);
                v.Size = new Vector2(sc.Bounds.Width, sc.Bounds.Height);
                v.Brush = brush;
                next.Children.InsertAtTop(v);
            }
            player = p;
            playing = false;
            Present(next, r);
            PlayOrPause();
            Program.Log("Aerial video wallpaper: " + System.IO.Path.GetFileName(r.Video));
        }

        // Without a size the player renders into a small default surface that the compositor then stretches over the screen
        // (very blurry). The frames are 16:9, so the surface is the smallest 16:9 picture covering the largest monitor, in
        // real pixels. Windows.Foundation.Size can't be named at compile time here (split WinRT metadata), hence reflection.
        static void SizeSurface(MediaPlayer p)
        {
            double w = 0;
            foreach (Screen sc in Screen.AllScreens) w = Math.Max(w, Math.Max(sc.Bounds.Width, sc.Bounds.Height * 16.0 / 9));
            w = Math.Ceiling(w);
            double h = Math.Ceiling(w * 9 / 16);
            try
            {
                System.Reflection.MethodInfo set = typeof(MediaPlayer).GetMethod("SetSurfaceSize");
                set.Invoke(p, new[] { Activator.CreateInstance(set.GetParameters()[0].ParameterType, w, h) });
                Program.Log("Aerial video surface " + w + "x" + h + " pixels");
            }
            catch (Exception ex) { Program.Log("Aerial video surface size could not be set: " + ex); }
        }

        static void PlayOrPause()
        {
            if (player == null) return;
            try
            {
                bool want = !locked && !Fullscreen.Active && !SystemInfo.Saver;
                if (want == playing) return;
                playing = want;
                if (want) player.Play(); else player.Pause();
                Program.Log("Aerial video " + (want ? "playing" : "paused"));
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void Fade(Visual v, float to, int ms)
        {
            ScalarKeyFrameAnimation a = compositor.CreateScalarKeyFrameAnimation();
            a.InsertKeyFrame(1f, to);
            a.Duration = TimeSpan.FromMilliseconds(Math.Max(1, ms));
            v.StartAnimation("Opacity", a);
        }

        static void Later(int ms) { tidy.Stop(); tidy.Interval = ms + 400; tidy.Start(); }

        // Drops the scenes and pictures that are no longer on screen.
        static void Trim()
        {
            if (root == null || scene == null || shown == null) return;
            root.Children.RemoveAll();
            root.Children.InsertAtTop(scene);
            foreach (MediaPlayer p in old) Drop(p);
            old.Clear();
            if (shown.KeepAll) return;
            foreach (string key in new List<string>(pictures.Keys))
                if (key != shown.From && key != shown.To) Free(key);
        }

        // Disposing the player alone left its brush, frame surface and source alive until the layer closed, so graphics memory
        // grew with every change of video.
        static void Drop(MediaPlayer p)
        {
            IDisposable[] parts;
            bool held = videoParts.TryGetValue(p, out parts);
            if (held) { videoParts.Remove(p); p.Source = null; }
            p.Dispose();
            if (held) foreach (IDisposable d in parts) if (d != null) d.Dispose();
        }

        static void Free(string key)
        {
            pictures[key].Value.Dispose();
            pictures[key].Key.Dispose();
            pictures.Remove(key);
        }

        // Decodes a photograph once and hands its pixels to the graphics card.
        static CompositionSurfaceBrush Picture(string path)
        {
            KeyValuePair<IDisposable, CompositionSurfaceBrush> have;
            if (pictures.TryGetValue(path, out have)) return have.Value;
            using (var src = new Bitmap(path))
            {
                int w = src.Width, h = src.Height;
                var surface = graphics.CreateDrawingSurface2(new Windows.Graphics.SizeInt32 { Width = w, Height = h }, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
                BitmapData data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    var draw = (ICompositionDrawingSurfaceInterop)(object)surface;
                    Guid texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                    IntPtr texture; Offset at;
                    int hr = draw.BeginDraw(IntPtr.Zero, ref texture2D, out texture, out at);
                    if (hr < 0) throw new COMException("BeginDraw", hr);
                    try
                    {
                        var box = new Box { Left = at.X, Top = at.Y, Right = at.X + w, Bottom = at.Y + h, Back = 1 };
                        upload(context, texture, 0, ref box, data.Scan0, data.Stride, 0);
                    }
                    finally { Marshal.Release(texture); hr = draw.EndDraw(); }
                    if (hr < 0) throw new COMException("EndDraw", hr);
                }
                finally { src.UnlockBits(data); }
                CompositionSurfaceBrush brush = compositor.CreateSurfaceBrush(surface);
                brush.Stretch = CompositionStretch.UniformToFill;
                pictures[path] = new KeyValuePair<IDisposable, CompositionSurfaceBrush>((IDisposable)surface, brush);
                return brush;
            }
        }

        static void Close()
        {
            if (watch != null) { watch.Stop(); tidy.Stop(); }
            shown = null; scene = null; tops.Clear();
            Retire();
            foreach (MediaPlayer p in old) Drop(p);
            old.Clear();
            if (root != null) { root.Children.RemoveAll(); root = null; }
            if (target != null) { target.Dispose(); target = null; }
            foreach (string key in new List<string>(pictures.Keys)) Free(key);
            if (window != null) { if (window.Handle != IntPtr.Zero) { window.DestroyHandle(); Program.Log("Wallpaper layer removed"); } window = null; }
        }
    }
}
