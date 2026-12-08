// Screen recorder engine: Windows.Graphics.Capture (GPU frames) -> MediaTranscoder (hardware H.264 / AAC) -> MP4.
// Everything runs off the UI thread. Frames stay on the GPU. Audio is RecAudio.cs, the UI is Rec.cs / RecUi.cs.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MacDock
{
    sealed class RecOptions
    {
        public IntPtr Window;          // non-zero: record this window
        public Rectangle Monitor;      // otherwise the monitor with these bounds
        public Rectangle Region;       // empty: the whole monitor; else screen coordinates inside it
        public bool Cursor = true, SystemAudio, Mic;
        public string MicId;           // null: default microphone
        public int Fps = 60, Quality = 1;
        public string Path;
    }

    sealed class RecEngine
    {
        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IGraphicsCaptureItemInterop
        {
            [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr item);
            [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr item);
        }
        [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDxgiAccess { [PreserveSig] int GetInterface(ref Guid iid, out IntPtr p); }
        [ComImport, Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ID3DMultithread { void Enter(); void Leave(); [PreserveSig] int SetMultithreadProtected(int on); }

        [StructLayout(LayoutKind.Sequential)] struct TexDesc { public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, Misc; }
        [StructLayout(LayoutKind.Sequential)] struct Box { public int Left, Top, Front, Right, Bottom, Back; }
        [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateTexture2D(IntPtr device, ref TexDesc d, IntPtr data, out IntPtr tex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateView(IntPtr device, IntPtr res, IntPtr desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void ClearView(IntPtr ctx, IntPtr view, float[] rgba);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyRegion(IntPtr ctx, IntPtr dst, int dstSub, int x, int y, int z, IntPtr src, int srcSub, ref Box box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyResource(IntPtr ctx, IntPtr dst, IntPtr src);

        [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags, IntPtr levels, int count, int sdk, out IntPtr device, out int level, out IntPtr context);
        [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgi, out IntPtr inspectable);
        [DllImport("d3d11.dll")] static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgi, out IntPtr inspectable);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(PT p, int flags);
        [DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
        [DllImport("winmm.dll")] static extern int timeEndPeriod(int ms);

        readonly RecOptions o;
        readonly Stopwatch clock = new Stopwatch(); // active recording time: stopped while paused
        readonly object gpu = new object();
        readonly AutoResetEvent arrived = new AutoResetEvent(false);
        readonly ManualResetEvent finished = new ManualResetEvent(false);
        volatile bool stopping, paused;
        IntPtr device, context, latest;
        CreateTexture2D createTexture; CreateView createView; ClearView clear; CopyRegion copyRegion; CopyResource copy;
        IDirect3DDevice winrtDevice;
        Direct3D11CaptureFramePool pool;
        GraphicsCaptureSession session;
        GraphicsCaptureItem item;
        Windows.Graphics.SizeInt32 poolSize;
        int width, height, cropX, cropY;
        bool haveFrame, fresh;
        TimeSpan due, lastVideo = TimeSpan.FromSeconds(-1);
        long audioFrames;
        RecMixer mixer;
        int videoCount;
        bool started, lastSent;

        public event Action Started;
        public event Action<string> Done; // null: the file is complete; else what went wrong
        public string Warning;

        public RecEngine(RecOptions options) { o = options; }
        public bool Paused { get { return paused; } }
        public TimeSpan Elapsed { get { lock (clock) return clock.Elapsed; } }

        public void Start()
        {
            var t = new Thread(Run) { IsBackground = true, Name = "recorder" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }

        public void Stop() { stopping = true; lock (clock) clock.Stop(); arrived.Set(); }
        public bool Wait(int ms) { return finished.WaitOne(ms); }

        public void Pause(bool on)
        {
            lock (clock)
            {
                if (on == paused) return;
                paused = on;
                if (started && !stopping) { if (on) clock.Stop(); else clock.Start(); }
            }
        }

        static T Method<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }

        static void Check(int hr, string what) { if (hr < 0) throw new COMException(what + " failed 0x" + hr.ToString("X8"), hr); }

        static object Wrap(IntPtr p) { object o = Marshal.GetObjectForIUnknown(p); Marshal.Release(p); return o; }

        void Run()
        {
            string error = null;
            bool timer = false;
            try
            {
                timeBeginPeriod(1); timer = true;
                StartCapture();
                if (o.SystemAudio || o.Mic)
                {
                    mixer = new RecMixer(o.SystemAudio, o.Mic, o.MicId);
                    Warning = mixer.Warning;
                    if (!mixer.Any) { mixer.Dispose(); mixer = null; }
                }
                if (!arrived.WaitOne(3000) && !haveFrame) throw new InvalidOperationException("Windows sent no picture of that screen or window");
                try { Encode(true); }
                catch (Exception e)
                {
                    if (videoCount > 30) throw;
                    Program.Log("Recorder: hardware encoder failed, using software: " + e.Message);
                    lock (clock) { clock.Reset(); started = false; }
                    lastSent = false;
                    videoCount = 0; audioFrames = 0; due = TimeSpan.Zero; lastVideo = TimeSpan.FromSeconds(-1);
                    Encode(false);
                }
                if (videoCount == 0) error = "Nothing was recorded";
            }
            catch (Exception e)
            {
                Exception real = e;
                Program.Log("Recorder: " + real);
                error = real.Message;
            }
            finally
            {
                stopping = true;
                try { Release(); } catch (Exception e) { Program.Log("Recorder cleanup: " + e.Message); }
                if (timer) timeEndPeriod(1);
                if (error != null) try { var f = new FileInfo(o.Path); if (f.Exists && (videoCount == 0 || f.Length == 0)) f.Delete(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                finished.Set();
                var d = Done; if (d != null) d(error);
            }
        }

        // One picture of a window through the same capture path as window recording; null if there is none.
        public static Bitmap Still(IntPtr window) { return Still(new RecOptions { Window = window, Cursor = false }); }
        // The same for the monitor with these bounds.
        public static Bitmap Still(Rectangle monitor) { return Still(new RecOptions { Monitor = monitor, Cursor = false }); }

        static Bitmap Still(RecOptions options)
        {
            Bitmap result = null;
            var t = new Thread(() =>
            {
                var e = new RecEngine(options);
                try
                {
                    e.StartCapture();
                    if (e.arrived.WaitOne(1500)) result = e.Grab();
                }
                catch (Exception ex) { Program.Log("Still capture: " + ex.Message); }
                finally { e.stopping = true; try { e.Release(); } catch (Exception ex) { Program.Log("Window screenshot cleanup: " + ex.Message); } }
            }) { IsBackground = true, Name = "window shot" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return t.Join(4000) ? result : null;
        }

        Bitmap Grab()
        {
            IDirect3DSurface surface;
            lock (gpu)
            {
                Guid surfaceIid = new Guid("cafcb56c-6ac3-4889-bf47-9e23bbd260ec"); // IDXGISurface
                IntPtr dxgi, inspectable;
                Check(Marshal.QueryInterface(latest, ref surfaceIid, out dxgi), "Surface");
                int hr = CreateDirect3D11SurfaceFromDXGISurface(dxgi, out inspectable);
                Marshal.Release(dxgi);
                Check(hr, "Surface");
                surface = (IDirect3DSurface)Wrap(inspectable);
            }
            using (surface)
            using (var soft = WinRt.Wait(Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromSurfaceAsync(surface), 2000))
            {
                var buffer = new Windows.Storage.Streams.Buffer((uint)(soft.PixelWidth * soft.PixelHeight * 4));
                soft.CopyToBuffer(buffer);
                var bytes = new byte[buffer.Length];
                using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(bytes);
                bool blank = true;
                for (int i = 0; i < bytes.Length; i += 4) if ((bytes[i] | bytes[i + 1] | bytes[i + 2]) != 0) { blank = false; break; }
                if (blank) return null;
                for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255; // the window body is solid; corners are rounded by the caller
                var bmp = new Bitmap(soft.PixelWidth, soft.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
                for (int y = 0; y < bmp.Height; y++) Marshal.Copy(bytes, y * bmp.Width * 4, data.Scan0 + y * data.Stride, bmp.Width * 4);
                bmp.UnlockBits(data);
                return bmp;
            }
        }

        void StartCapture()
        {
            int level;
            Check(D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context), "Direct3D");
            var mt = (ID3DMultithread)Marshal.GetObjectForIUnknown(context);
            mt.SetMultithreadProtected(1);
            createTexture = Method<CreateTexture2D>(device, 5);
            createView = Method<CreateView>(device, 9);
            copyRegion = Method<CopyRegion>(context, 46);
            copy = Method<CopyResource>(context, 47);
            clear = Method<ClearView>(context, 50);

            Guid dxgiIid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
            IntPtr dxgi, inspectable;
            Check(Marshal.QueryInterface(device, ref dxgiIid, out dxgi), "DXGI device");
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable), "WinRT device");
            Marshal.Release(dxgi);
            winrtDevice = (IDirect3DDevice)Wrap(inspectable);

            var factory = (IGraphicsCaptureItemInterop)(object)WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            Guid itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            IntPtr raw;
            if (o.Window != IntPtr.Zero) Check(factory.CreateForWindow(o.Window, ref itemIid, out raw), "Window capture");
            else
            {
                var mid = new PT { X = o.Monitor.X + o.Monitor.Width / 2, Y = o.Monitor.Y + o.Monitor.Height / 2 };
                Check(factory.CreateForMonitor(MonitorFromPoint(mid, 2), ref itemIid, out raw), "Screen capture");
            }
            item = (GraphicsCaptureItem)Wrap(raw);
            poolSize = item.Size;
            Rectangle crop = new Rectangle(0, 0, poolSize.Width, poolSize.Height);
            if (o.Window == IntPtr.Zero && !o.Region.IsEmpty)
            {
                var r = o.Region; r.Offset(-o.Monitor.X, -o.Monitor.Y);
                crop.Intersect(r);
            }
            cropX = crop.X; cropY = crop.Y;
            width = Math.Max(64, crop.Width & ~1); height = Math.Max(64, crop.Height & ~1);
            latest = NewTexture();
            Blank(latest);

            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, poolSize);
            pool.FrameArrived += OnFrame;
            item.Closed += (s, e) => Stop(); // the recorded window was closed or the monitor removed
            session = pool.CreateCaptureSession(item);
            try { Cursor(); } catch (Exception e) { Program.Log("Recorder cursor option: " + e.Message); }
            try { Borderless(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            session.StartCapture();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void Cursor() { session.IsCursorCaptureEnabled = o.Cursor; }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void Borderless() { session.IsBorderRequired = false; } // no yellow frame (Windows 11)

        IntPtr NewTexture()
        {
            var d = new TexDesc { Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = 87, SampleCount = 1, BindFlags = 0x8 | 0x20 };
            IntPtr t;
            Check(createTexture(device, ref d, IntPtr.Zero, out t), "Texture");
            return t;
        }

        void Blank(IntPtr tex)
        {
            IntPtr view;
            if (createView(device, tex, IntPtr.Zero, out view) < 0) return;
            clear(context, view, new float[] { 0, 0, 0, 1 });
            Marshal.Release(view);
        }

        void OnFrame(Direct3D11CaptureFramePool sender, object args)
        {
            try
            {
                lock (gpu)
                {
                    if (stopping || latest == IntPtr.Zero) return;
                    Windows.Graphics.SizeInt32 size;
                    using (Direct3D11CaptureFrame frame = sender.TryGetNextFrame())
                    {
                        if (frame == null) return;
                        size = frame.ContentSize;
                        if (size.Width > 0 && size.Height > 0 && (size.Width != poolSize.Width || size.Height != poolSize.Height)) Blank(latest); // clear before the copy, so this frame survives
                        Guid texIid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D
                        IntPtr src;
                        Check(((IDxgiAccess)(object)frame.Surface).GetInterface(ref texIid, out src), "Frame");
                        try
                        {
                            var box = new Box { Left = cropX, Top = cropY, Right = Math.Min(cropX + width, Math.Min(size.Width, poolSize.Width)), Bottom = Math.Min(cropY + height, Math.Min(size.Height, poolSize.Height)), Back = 1 };
                            if (box.Right > box.Left && box.Bottom > box.Top) { copyRegion(context, latest, 0, 0, 0, 0, src, 0, ref box); haveFrame = fresh = true; }
                        }
                        finally { Marshal.Release(src); }
                    }
                    if (size.Width > 0 && size.Height > 0 && (size.Width != poolSize.Width || size.Height != poolSize.Height))
                    {
                        poolSize = size; // window resized or display mode changed (games): the video keeps its size, the rest stays black
                        sender.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                    }
                }
                arrived.Set();
            }
            catch (Exception e) { if (!stopping) { Program.Log("Recorder frame: " + e.Message); Stop(); } }
        }

        void Encode(bool hardware)
        {
            int outW = width, outH = height;
            double k = Math.Min(1.0, Math.Min(4096.0 / outW, 2304.0 / outH)); // H.264 limit
            outW = (int)(outW * k) & ~1; outH = (int)(outH * k) & ~1;
            double[] bpp = { 0.04, 0.08, 0.15 };
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Video.Width = (uint)outW; profile.Video.Height = (uint)outH;
            profile.Video.FrameRate.Numerator = (uint)o.Fps; profile.Video.FrameRate.Denominator = 1;
            profile.Video.PixelAspectRatio.Numerator = 1; profile.Video.PixelAspectRatio.Denominator = 1;
            profile.Video.Bitrate = (uint)Math.Max(1500000, Math.Min(60000000, outW * (double)outH * o.Fps * bpp[Math.Max(0, Math.Min(2, o.Quality))]));
            profile.Audio = mixer == null ? null : AudioEncodingProperties.CreateAac(RecMixer.Rate, 2, 192000);

            var video = new VideoStreamDescriptor(VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)width, (uint)height));
            MediaStreamSource source = mixer == null ? new MediaStreamSource(video)
                : new MediaStreamSource(video, new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(RecMixer.Rate, 2, 16)));
            source.BufferTime = TimeSpan.Zero;
            source.CanSeek = false;
            source.Starting += (s, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);

            var videoQueue = new BlockingCollection<Action>();
            var audioQueue = new BlockingCollection<Action>();
            Worker(videoQueue); Worker(audioQueue);
            source.SampleRequested += (s, e) =>
            {
                MediaStreamSourceSampleRequest request = e.Request;
                var deferral = request.GetDeferral();
                bool isVideo = request.StreamDescriptor is VideoStreamDescriptor;
                Action serve = () =>
                {
                    try { if (isVideo) VideoSample(request); else AudioSample(request); }
                    catch (Exception ex) { Program.Log("Recorder sample: " + ex.Message); Stop(); }
                    finally { deferral.Complete(); }
                };
                try { (isVideo ? videoQueue : audioQueue).Add(serve); } catch { deferral.Complete(); }
            };

            try
            {
                new FileStream(o.Path, FileMode.Create).Dispose();
                StorageFile file = WinRt.Wait(StorageFile.GetFileFromPathAsync(o.Path), 10000);
                using (IRandomAccessStream stream = WinRt.Wait(file.OpenAsync(FileAccessMode.ReadWrite), 10000))
                {
                    var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = hardware };
                    PrepareTranscodeResult prepared = WinRt.Wait(transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile), 10000);
                    if (!prepared.CanTranscode) throw new InvalidOperationException("The video encoder refused: " + prepared.FailureReason);
                    var work = prepared.TranscodeAsync();
                    DateTime stopAt = DateTime.MaxValue, startBy = DateTime.UtcNow.AddSeconds(8);
                    while (work.Status == AsyncStatus.Started)
                    {
                        Thread.Sleep(100);
                        if (videoCount == 0 && !stopping && DateTime.UtcNow > startBy) throw new TimeoutException("The video encoder asked for no frames");
                        if (!stopping) continue;
                        if (stopAt == DateTime.MaxValue) stopAt = DateTime.UtcNow.AddSeconds(30);
                        if (DateTime.UtcNow > stopAt) throw new TimeoutException("The video encoder didn't finish the file");
                    }
                    if (work.Status != AsyncStatus.Completed) throw new InvalidOperationException("Encoding failed: " + (work.ErrorCode == null ? work.Status.ToString() : work.ErrorCode.Message));
                    work.GetResults();
                }
            }
            finally { videoQueue.CompleteAdding(); audioQueue.CompleteAdding(); }
        }

        static void Worker(BlockingCollection<Action> queue)
        {
            new Thread(() => { foreach (Action a in queue.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "recorder samples", Priority = ThreadPriority.AboveNormal }.Start();
        }

        // One frame per 1/fps while the picture changes, ten per second while it doesn't.
        void VideoSample(MediaStreamSourceSampleRequest request)
        {
            TimeSpan step = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / o.Fps);
            TimeSpan now = TimeSpan.Zero;
            while (!stopping)
            {
                if (paused) { Thread.Sleep(20); continue; }
                if (videoCount == 0) { if (haveFrame) break; arrived.WaitOne(10); continue; }
                now = Elapsed;
                TimeSpan early = due - now;
                if (early.TotalMilliseconds > 1) { Thread.Sleep(Math.Max(1, (int)early.TotalMilliseconds)); continue; }
                if (fresh || now - lastVideo >= TimeSpan.FromMilliseconds(100)) break;
                arrived.WaitOne(4);
            }
            if (!haveFrame || (stopping && lastSent)) return; // end of stream
            Begin();
            if (stopping)
            {
                // a first frame even when Stop came at once; else one last frame so a still screen lasts until Stop
                lastSent = true;
                now = Elapsed;
                if (videoCount > 0 && now - lastVideo < step) return;
            }
            if (videoCount == 0) now = TimeSpan.Zero;
            IDirect3DSurface surface;
            lock (gpu)
            {
                IntPtr tex = NewTexture();
                copy(context, tex, latest);
                fresh = false;
                Guid surfaceIid = new Guid("cafcb56c-6ac3-4889-bf47-9e23bbd260ec"); // IDXGISurface
                IntPtr dxgi, inspectable;
                Check(Marshal.QueryInterface(tex, ref surfaceIid, out dxgi), "Surface");
                int hr = CreateDirect3D11SurfaceFromDXGISurface(dxgi, out inspectable);
                Marshal.Release(dxgi); Marshal.Release(tex);
                Check(hr, "Surface");
                surface = (IDirect3DSurface)Wrap(inspectable);
            }
            MediaStreamSample sample = MediaStreamSample.CreateFromDirect3D11Surface(surface, now);
            sample.Duration = step;
            sample.Processed += (s, e) => ((IDisposable)surface).Dispose();
            request.Sample = sample;
            videoCount++;
            lastVideo = now;
            due += step;
            if (due < now) due = now + step;
        }

        // The clock starts with whichever stream the encoder asks for first: if audio waited for the first video frame
        // while the encoder waited for audio, nothing would be recorded.
        void Begin()
        {
            lock (clock)
            {
                if (started) return;
                started = true;
                clock.Reset();
                if (!paused && !stopping) clock.Start();
            }
            if (mixer != null) mixer.Flush();
            var s = Started; if (s != null) s();
        }

        // 20 ms blocks, timed by the same clock as the video.
        void AudioSample(MediaStreamSourceSampleRequest request)
        {
            const int Frames = RecMixer.Rate / 50;
            Begin();
            while (!stopping && (paused || Elapsed.TotalSeconds < (audioFrames + Frames) / (double)RecMixer.Rate + 0.08)) Thread.Sleep(5);
            if (stopping && audioFrames > 0 && audioFrames / (double)RecMixer.Rate >= Elapsed.TotalSeconds) return;
            byte[] data = mixer.Read(Frames);
            var writer = new DataWriter();
            writer.WriteBytes(data);
            MediaStreamSample sample = MediaStreamSample.CreateFromBuffer(writer.DetachBuffer(), TimeSpan.FromTicks(audioFrames * TimeSpan.TicksPerSecond / RecMixer.Rate));
            sample.Duration = TimeSpan.FromMilliseconds(20);
            request.Sample = sample;
            audioFrames += Frames;
        }

        void Release()
        {
            if (mixer != null) { mixer.Dispose(); mixer = null; }
            if (pool != null) pool.FrameArrived -= OnFrame;
            if (session != null) session.Dispose();
            if (pool != null) pool.Dispose();
            lock (gpu)
            {
                if (latest != IntPtr.Zero) Marshal.Release(latest);
                latest = IntPtr.Zero;
                if (context != IntPtr.Zero) Marshal.Release(context);
                if (device != IntPtr.Zero) Marshal.Release(device);
                context = device = IntPtr.Zero;
            }
        }
    }
}
