// The Downloads fan drawn by Windows' compositor on the graphics card (DownloadsFan.cs keeps the processor path as the fallback,
// picked like Genie's: "Use GPU rendering" off, or any failure here). Every icon, label and button is uploaded once as a surface;
// opening, closing and hovering are keyframe animations on its visual's offset, scale and opacity, run by the compositor at the
// display's refresh rate with nothing redrawn per frame. The fan's own window then only holds an almost invisible click mask.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.Graphics.DirectX;
using Windows.UI.Composition;

namespace MacDock
{
    // One click-through composition window. The compositor and graphics device are shared; windows are pooled.
    sealed class FanGpu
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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void UpdateSubresource(IntPtr context, IntPtr resource, int subresource, ref Box box, IntPtr data, int rowPitch, int depthPitch);

        [DllImport("CoreMessaging.dll")] static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);
        [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags, IntPtr levels, int count, int sdk, out IntPtr device, out int level, out IntPtr context);

        sealed class Win : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; } // click-through
                base.WndProc(ref m);
            }
        }

        static Compositor compositor;
        static CompositionGraphicsDevice graphics;
        static IntPtr device, context;
        static UpdateSubresource upload;
        static bool broken;
        static readonly Stack<FanGpu> spare = new Stack<FanGpu>();

        readonly Win window = new Win();
        CompositionTarget target;
        public ContainerVisual Root;
        readonly List<IDisposable> owned = new List<IDisposable>();
        public Compositor Compositor { get { return compositor; } }

        public static bool Wanted { get { return !broken && SetCfg.GetBool("gpu-render", true); } }

        // Null when this PC cannot do it (the fan then draws on the processor).
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static FanGpu Take()
        {
            if (!Wanted) return null;
            try
            {
                if (spare.Count > 0) return spare.Pop();
                var f = new FanGpu(); f.Start(); return f;
            }
            catch (Exception ex) { Fail(ex); return null; }
        }

        public static void Fail(Exception ex)
        {
            broken = true;
            Program.Log("FAN on the graphics card is not available, drawing on the processor: " + ex.Message);
        }

        // Builds the compositor and one window ahead of the first fan.
        public static void Warm() { Warm(1); }

        // ... or until that many windows stand ready, so that none has to be made while something is moving.
        public static void Warm(int ready)
        {
            var made = new List<FanGpu>();
            while (made.Count < ready) { FanGpu f = Take(); if (f == null) break; made.Add(f); }
            foreach (FanGpu f in made) spare.Push(f);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Start()
        {
            if (compositor == null)
            {
                IntPtr controller; // lives as long as the thread; fails harmlessly when the thread already has one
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
            // popup; tool window, no-activate, no redirection bitmap, layered, click-through, topmost
            window.CreateHandle(new CreateParams { Style = unchecked((int)0x80000000), ExStyle = 0x80 | 0x08000000 | 0x00200000 | 0x80000 | 0x20 | 0x8, X = -32000, Y = -32000, Width = 16, Height = 16 });
            int yes = 1;
            Native.DwmSetWindowAttribute(window.Handle, 3, ref yes, 4);  // no show / hide animation
            Native.DwmSetWindowAttribute(window.Handle, 33, ref yes, 4); // square corners
            Cloak(true);
            IntPtr raw;
            int hr = ((ICompositorDesktopInterop)(object)compositor).CreateDesktopWindowTarget(window.Handle, false, out raw);
            if (hr < 0) throw new COMException("CreateDesktopWindowTarget", hr);
            target = (CompositionTarget)Marshal.GetObjectForIUnknown(raw);
            Marshal.Release(raw);
            Root = compositor.CreateContainerVisual();
            target.Root = Root;
        }

        void Cloak(bool on) { int v = on ? 1 : 0; Native.DwmSetWindowAttribute(window.Handle, 13, ref v, 4); }

        public void Show(Rectangle bounds, bool seen = true)
        {
            Native.SetWindowPos(window.Handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010 | 0x0040);
            Cloak(!seen);
        }

        public void Seen(bool on) { Cloak(!on); }

        // Like Show, but just above one ordinary window instead of above everything (a desktop widget).
        public void ShowAbove(Rectangle bounds, IntPtr below)
        {
            Native.SetWindowPos(window.Handle, new IntPtr(-2), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010);
            IntPtr prev = Native.GetWindow(below, 3);
            Native.SetWindowPos(window.Handle, prev, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010 | 0x0040);
            Cloak(false);
        }

        // What is behind the window, blurred (the live blur's brush, for this window's own compositor).
        public CompositionBrush Backdrop()
        {
            int on = 1;
            Native.DwmSetWindowAttribute(window.Handle, 17, ref on, 4); // DWMWA_USE_HOSTBACKDROPBRUSH
            CompositionBrush b = compositor.CreateHostBackdropBrush();
            owned.Add(b);
            return b;
        }

        // Uploads a bitmap once; the brush stretches it over whatever visual uses it, so it may be larger than shown.
        public CompositionSurfaceBrush Upload(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            var surface = graphics.CreateDrawingSurface2(new Windows.Graphics.SizeInt32 { Width = w, Height = h }, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
            owned.Add((IDisposable)surface);
            BitmapData data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var draw = (ICompositionDrawingSurfaceInterop)(object)surface;
                Guid texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                IntPtr texture; Offset at; // the surface is a region of a larger texture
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
            brush.Stretch = CompositionStretch.Fill;
            owned.Add(brush);
            return brush;
        }

        // Hides the window, frees the pictures and puts the window back for the next fan.
        public void Release()
        {
            try
            {
                Cloak(true);
                Native.SetWindowPos(window.Handle, IntPtr.Zero, -32000, -32000, 16, 16, 0x0010 | 0x0004 | 0x0080);
                Root.Children.RemoveAll();
                Root.Opacity = 1;
                for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
                owned.Clear();
                spare.Push(this);
            }
            catch (Exception ex) { Fail(ex); }
        }
    }

    sealed partial class DownloadsFan
    {
        const double OpenMs = 240, StaggerMs = 6, CloseMs = 110, HoverTau = 35, HoverMs = 170;
        const float Grow = 0.34f * 2; // an icon's hover growth as a share of its size

        // One thing that eases towards hovered (1) or not (0): where the compositor's curve is now is worked out from its start.
        struct Ease
        {
            public double From, To; public long At;
            public double Now { get { double ms = (clk.ElapsedTicks - At) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; return ms >= HoverMs ? To : To + (From - To) * Math.Exp(-ms / HoverTau); } }
            public bool Resting { get { return (clk.ElapsedTicks - At) * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= HoverMs; } }
        }

        sealed class Node
        {
            public ContainerVisual Group;
            public SpriteVisual Icon, Label, LabelOn;
            public CompositionSurfaceBrush Rest, Big; // the icon at its resting and hovered pixel sizes
            public Bitmap Shown; public bool IsThumb;
            public Vector2 Half;                      // from the icon visual's corner to its turning point
            public Ease Hover;
        }

        FanGpu gpu;
        readonly List<Node> nodes = new List<Node>();
        SpriteVisual panelNode, moreNode, moreTip, emptyNode;
        CompositionSurfaceBrush moreRest, moreBig;
        Ease moreEase;
        int gpuHover = -1; bool gpuClosing, gpuMoreHot, gpuBuilt;
        string gpuState;

        // 0..1 open amount of item i at ms after the start of the opening (or of the close).
        static double Amount(double ms, int i, bool closing)
        {
            if (closing) { double u = Math.Max(0, Math.Min(1, ms / CloseMs)); return 1 - u * u * (3 - 2 * u); }
            double t = Math.Max(0, Math.Min(1, (ms - i * StaggerMs) / OpenMs)), c = 1 - t;
            return 1 - c * c * c;
        }

        // Plays offset / scale / opacity of one visual along the opening or closing curve.
        void Play(SpriteVisual v, int i, bool closing, Func<double, Vector3> offset, Func<double, float> scale, Func<double, float> opacity)
        {
            var linear = gpu.Compositor.CreateLinearEasingFunction();
            var o = gpu.Compositor.CreateVector3KeyFrameAnimation();
            var s = gpu.Compositor.CreateVector3KeyFrameAnimation();
            var a = gpu.Compositor.CreateScalarKeyFrameAnimation();
            double length = closing ? CloseMs : OpenMs;
            const int Samples = 48;
            for (int k = 0; k <= Samples; k++)
            {
                float t = k / (float)Samples;
                double p = Amount(t * length, 0, closing);
                Vector3 at = offset(p); float z = scale == null ? 1 : scale(p), al = opacity(p);
                if (k == 0) { v.Offset = at; v.Scale = new Vector3(z, z, 1); v.Opacity = al; }
                o.InsertKeyFrame(t, at, linear); s.InsertKeyFrame(t, new Vector3(z, z, 1), linear); a.InsertKeyFrame(t, al, linear);
            }
            foreach (KeyFrameAnimation k in new KeyFrameAnimation[] { o, s, a })
            {
                k.Duration = TimeSpan.FromMilliseconds(length);
                if (!closing && i > 0) { k.DelayTime = TimeSpan.FromMilliseconds(i * StaggerMs); k.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay; }
            }
            v.StartAnimation("Offset", o); v.StartAnimation("Scale", s); v.StartAnimation("Opacity", a);
        }

        // Eases a visual from one hover amount to another, the same curve at any refresh rate.
        void Glide(SpriteVisual v, string property, double from, double to, Func<double, Vector3> value)
        {
            var linear = gpu.Compositor.CreateLinearEasingFunction();
            var a = gpu.Compositor.CreateVector3KeyFrameAnimation();
            const int Samples = 34;
            for (int k = 0; k <= Samples; k++)
            {
                double ms = HoverMs * k / Samples, h = k == Samples ? to : to + (from - to) * Math.Exp(-ms / HoverTau);
                a.InsertKeyFrame(k / (float)Samples, value(h), linear);
            }
            a.Duration = TimeSpan.FromMilliseconds(HoverMs);
            v.StartAnimation(property, a);
        }

        SpriteVisual Sprite2D(ContainerVisual parent, CompositionBrush brush, float w, float h)
        {
            SpriteVisual v = gpu.Compositor.CreateSpriteVisual();
            v.Brush = brush; v.Size = new Vector2(w, h); v.BorderMode = CompositionBorderMode.Soft; v.Opacity = 0;
            parent.Children.InsertAtTop(v);
            return v;
        }

        static Bitmap Paint(int w, int h, Action<Graphics> draw)
        {
            var b = new Bitmap(Math.Max(1, w), Math.Max(1, h), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                draw(g);
            }
            return b;
        }

        CompositionSurfaceBrush Picture(int w, int h, Action<Graphics> draw) { using (Bitmap b = Paint(w, h, draw)) return gpu.Upload(b); }

        void BuildIcon(Node n, FanItem it)
        {
            Bitmap img = it.Thumb ?? it.Icon;
            n.Shown = img; n.IsThumb = it.Thumb != null;
            if (img == null) return;
            if (!n.IsThumb) img = IconGlass.Of(img);
            float w = IconSize, h = IconSize;
            if (n.IsThumb)
            {
                // Picture with its rounded corners, soft shadow and hairline, at twice the size so the hover pop stays sharp.
                float tw = img.Width, th = img.Height; const float M = 2, S = 2;
                w = tw + M * 2; h = th + M * 2 + 3;
                n.Rest = n.Big = Picture((int)(w * S), (int)(h * S), g =>
                {
                    g.ScaleTransform(S, S);
                    float rad = Math.Max(3f, 0.1f * Math.Max(tw, th));
                    var dst = new RectangleF(M, M, tw, th);
                    using (GraphicsPath tp = Layered.RoundedRect(dst, rad))
                    using (GraphicsPath sp2 = Layered.RoundedRect(new RectangleF(dst.Left + 1, dst.Top + 3, tw, th), rad))
                    using (var sh = new SolidBrush(Color.FromArgb(63, 0, 0, 0)))
                    using (var pen = new Pen(Color.FromArgb(85, 255, 255, 255)))
                    using (var tbr = new TextureBrush(img, new Rectangle(0, 0, img.Width, img.Height)))
                    {
                        tbr.WrapMode = WrapMode.Clamp; tbr.TranslateTransform(M, M);
                        g.FillPath(sh, sp2); g.FillPath(tbr, tp); g.DrawPath(pen, tp);
                    }
                });
                n.Half = new Vector2(M + tw / 2, M + th / 2);
            }
            else
            {
                int big = (int)Math.Round(IconSize * (1 + Grow));
                using (var ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    n.Rest = Picture(IconSize, IconSize, g => g.DrawImage(img, new Rectangle(0, 0, IconSize, IconSize), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia));
                    n.Big = Picture(big, big, g => g.DrawImage(img, new Rectangle(0, 0, big, big), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia));
                }
                n.Half = new Vector2(IconSize / 2f, IconSize / 2f);
            }
            if (n.Icon == null)
            {
                n.Icon = gpu.Compositor.CreateSpriteVisual(); n.Icon.BorderMode = CompositionBorderMode.Soft; n.Icon.Opacity = 0;
                n.Group.Children.InsertAtBottom(n.Icon);
            }
            n.Icon.Brush = n.Hover.Now > 0.001 ? n.Big : n.Rest;
            n.Icon.Size = new Vector2(w, h);
            n.Icon.CenterPoint = new Vector3(n.Half, 0);
            n.Icon.RotationAngleInDegrees = (float)(style == "fan" ? items[nodes.IndexOf(n)].Angle * 0.6 : 0);
        }

        // Where item i is when p of the way out and h hovered.
        Vector2 CentreAt(int i, double p)
        {
            Rectangle r = items[i].Rect;
            double ox = origin.X - IconSize / 2.0, oy = origin.Y - IconSize / 2.0;
            return new Vector2((float)(ox + (r.Left - ox) * p + IconSize / 2.0), (float)(oy + (r.Top - oy) * p + IconSize / 2.0));
        }
        static float SizeAt(double p, double h) { return (float)(IconSize * (0.35 + 0.65 * p) + IconSize * Grow * h); }
        Vector3 IconAt(Node n, int i, double p) { return new Vector3(CentreAt(i, p) - n.Half, 0); }
        float IconScale(Node n, double p, double h) { return (float)(n.IsThumb ? 1 + Grow * h : SizeAt(p, h) / IconSize); }
        Vector3 LabelAt(int i, double p, double h, LabelSprite s) // s: null in the grid; looked up once per animation, not per key frame
        {
            Vector2 c = CentreAt(i, p); float sz = SizeAt(p, h);
            if (style == "grid") return new Vector3(c.X - 48, c.Y + sz / 2 + 3, 0);
            float left = c.X - sz / 2, top = c.Y - sz / 2;
            return new Vector3((float)Math.Round(left - 14 + s.X), (float)Math.Round(top + (sz - LabelH) / 2 - LabelLift(i) + LabelH / 2 + s.Y), 0);
        }
        LabelSprite Pill(int i, bool hot) { return style == "grid" ? null : Sprite(items[i], hot); }
        float LabelAlpha(double p) { double from = style == "grid" ? 0.5 : 0.55; return (float)Math.Max(0, Math.Min(1, (p - from) / (1 - from))); }
        static float FadeIn(double p) { return (float)Math.Min(1, p * 1.6); }

        SpriteVisual Label(Node n, int i, bool hot)
        {
            FanItem it = items[i];
            if (style != "grid")
            {
                LabelSprite s = Sprite(it, hot);
                return Sprite2D(n.Group, gpu.Upload(s.Pix.Bitmap), s.Pix.Width, s.Pix.Height);
            }
            return Sprite2D(n.Group, Picture(96, 20, g =>
            {
                g.PixelOffsetMode = PixelOffsetMode.Default;
                var lr = new Rectangle(0, 0, 96, 20);
                if (hot) using (GraphicsPath gp = Layered.RoundedRect(lr, 6)) using (var hb = new SolidBrush(Color.FromArgb(150, 10, 110, 230))) g.FillPath(hb, gp);
                using (var gf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                using (var tb = new SolidBrush(Color.FromArgb(250, 250, 252))) g.DrawStringAA(it.Name, font, tb, lr, gf);
            }), 96, 20);
        }

        CompositionSurfaceBrush ArrowButton(bool hot, int px)
        {
            return Picture(px, px, g =>
            {
                g.PixelOffsetMode = PixelOffsetMode.Default;
                int side = moreRect.Width + 4;
                g.ScaleTransform(px / (float)side, px / (float)side); g.TranslateTransform(side / 2f, side / 2f);
                var mr = new Rectangle(-moreRect.Width / 2, -moreRect.Height / 2, moreRect.Width, moreRect.Height);
                using (var b = new SolidBrush(Color.FromArgb(hot ? 225 : 190, 70, 70, 78)))
                using (var pen = new Pen(Color.FromArgb(70, 255, 255, 255))) { g.FillEllipse(b, mr); g.DrawEllipse(pen, mr); }
                float u = mr.Width / 44f;
                using (var ap = new Pen(Color.FromArgb(235, 255, 255, 255), Math.Max(2.4f, 3.4f * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    g.DrawBezier(ap, new PointF(-9 * u, 9 * u), new PointF(-9.5f * u, -1 * u), new PointF(-6 * u, -5 * u), new PointF(3 * u, -5 * u));
                    using (var hb = new SolidBrush(ap.Color)) g.FillPolygon(hb, new[] { new PointF(1.5f * u, -12 * u), new PointF(11.5f * u, -5 * u), new PointF(1.5f * u, 2 * u) });
                }
            });
        }

        Vector3 MoreAt(double p)
        {
            double cx = origin.X + (moreRect.Left + moreRect.Width / 2f - origin.X) * p, cy = origin.Y + (moreRect.Top + moreRect.Height / 2f - origin.Y) * p;
            float half = (moreRect.Width + 4) / 2f;
            return new Vector3((float)cx - half, (float)cy - half, 0);
        }
        static float MoreScale(double p, double h) { return (float)((0.35 + 0.65 * p) * (1 + 0.34 * h)); }

        // Everything on screen as visuals, uploaded once, with the opening (or close) curve started.
        void BuildScene()
        {
            gpu.Root.Children.RemoveAll();
            nodes.Clear(); panelNode = moreNode = moreTip = emptyNode = null; gpuHover = -1; gpuMoreHot = false; moreEase = new Ease();
            ContainerVisual root = gpu.Root;
            if (style == "grid" && items.Count > 0)
            {
                panelNode = Sprite2D(root, Picture(panel.Width + 2, panel.Height + 2, g =>
                {
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    using (GraphicsPath gp = Layered.RoundedRect(new RectangleF(0, 0, panel.Width, panel.Height), 18))
                    {
                        using (var b = new SolidBrush(Color.FromArgb(250, 28, 28, 34))) g.FillPath(b, gp);
                        using (var pen = new Pen(Color.FromArgb(85, 255, 255, 255))) g.DrawPath(pen, gp);
                    }
                }), panel.Width + 2, panel.Height + 2);
            }
            for (int i = 0; i < items.Count; i++) nodes.Add(new Node { Group = gpu.Compositor.CreateContainerVisual() });
            for (int i = items.Count - 1; i >= 0; i--) root.Children.InsertAtTop(nodes[i].Group); // near ones overlap far ones
            for (int i = 0; i < items.Count; i++)
            {
                Node n = nodes[i];
                BuildIcon(n, items[i]);
                n.Label = Label(n, i, false);
            }
            if (!moreRect.IsEmpty && items.Count > 0)
            {
                int side = moreRect.Width + 4;
                moreRest = ArrowButton(false, side); moreBig = ArrowButton(true, (int)Math.Round(side * 1.34));
                moreNode = Sprite2D(root, moreRest, side, side);
                moreNode.CenterPoint = new Vector3(side / 2f, side / 2f, 0);
            }
            if (items.Count == 0 && !loading)
            {
                emptyNode = Sprite2D(root, Picture(160, 28, g =>
                {
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    var box = new RectangleF(0, 0, 160, 28);
                    using (var b = new SolidBrush(Color.FromArgb(220, 38, 38, 42))) using (GraphicsPath gp = Layered.RoundedRect(box, 8)) g.FillPath(b, gp);
                    using (var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center })
                    using (var tb = new SolidBrush(Color.White)) g.DrawStringAA("Folder is empty", font, tb, box, fmt);
                }), 160, 28);
                emptyNode.Offset = new Vector3(origin.X - 80, Height - 70, 0); emptyNode.Opacity = 1;
            }
            Fly(gpuClosing);
            gpuBuilt = true;
        }

        void Fly(bool closing)
        {
            if (panelNode != null)
            {
                // The panel grows out of the dock icon.
                Play(panelNode, 0, closing, p => { float k = (float)(0.2 + 0.8 * p); return new Vector3(origin.X + (panel.Left - origin.X) * k, panel.Bottom - panel.Height * k, 0); },
                    p => (float)(0.2 + 0.8 * p), p => (float)(235 / 255.0 * Math.Min(1, p * 2)));
            }
            for (int k = 0; k < nodes.Count; k++)
            {
                Node n = nodes[k]; int i = k;
                if (n.Icon != null) Play(n.Icon, i, closing, p => IconAt(n, i, p), p => IconScale(n, p, 0), FadeIn);
                LabelSprite s = Pill(i, false);
                Play(n.Label, i, closing, p => LabelAt(i, p, 0, s), null, LabelAlpha);
            }
            if (moreNode != null) Play(moreNode, items.Count, closing, MoreAt, p => MoreScale(p, 0), p => p > 0.01 ? FadeIn(p) : 0);
        }

        void HoverTo(int i, bool on)
        {
            Node n = nodes[i];
            double from = n.Hover.Now, to = on ? 1 : 0;
            n.Hover = new Ease { From = from, To = to, At = clk.ElapsedTicks };
            if (on && n.LabelOn == null) n.LabelOn = Label(n, i, true);
            n.Label.IsVisible = !on;
            if (n.LabelOn != null)
            {
                n.LabelOn.IsVisible = on;
                if (on) { n.LabelOn.StopAnimation("Offset"); n.LabelOn.Opacity = 1; }
            }
            if (n.Icon != null)
            {
                if (on) n.Icon.Brush = n.Big;
                n.Icon.StopAnimation("Offset"); n.Icon.Offset = IconAt(n, i, 1);
                n.Icon.StopAnimation("Opacity"); n.Icon.Opacity = 1;
                Glide(n.Icon, "Scale", from, to, h => { float z = IconScale(n, 1, h); return new Vector3(z, z, 1); });
            }
            n.Label.StopAnimation("Opacity"); n.Label.Opacity = 1;
            LabelSprite cold = Pill(i, false), warm = on ? Pill(i, true) : null;
            Glide(n.Label, "Offset", from, to, h => LabelAt(i, 1, h, cold));
            if (on) Glide(n.LabelOn, "Offset", from, to, h => LabelAt(i, 1, h, warm));
        }

        // Called where the processor path would draw a frame: only changes are sent to the compositor.
        void SyncGpu()
        {
            bool closing = closeStart != DateTime.MinValue;
            string state = items.Count + "|" + loading + "|" + style;
            if (!gpuBuilt || state != gpuState)
            {
                bool first = !gpuBuilt;
                gpuState = state; gpuClosing = closing; BuildScene(); Mask();
                if (first) gpu.Show(Bounds); // above this window, once the pictures are in place
            }
            else if (closing)
            {
                if (gpuClosing) return;
                gpuClosing = true;
                foreach (Node n in nodes)
                {
                    n.Label.IsVisible = true; if (n.LabelOn != null) n.LabelOn.IsVisible = false;
                    n.Hover = new Ease(); if (n.Icon != null) n.Icon.Brush = n.Rest;
                }
                if (moreTip != null) moreTip.IsVisible = false;
                if (moreNode != null) moreNode.Brush = moreRest;
                Fly(true);
                return;
            }
            if (gpuClosing) return;
            // Pictures that arrived after the fan opened.
            for (int i = 0; i < nodes.Count; i++)
            {
                Node n = nodes[i];
                if (n.Shown == (items[i].Thumb ?? items[i].Icon)) continue;
                if (Animating) { dirty = true; continue; } // swapped in once the fan-out has landed: restarting it would stutter
                BuildIcon(n, items[i]);

                n.Icon.Offset = IconAt(n, i, 1); float z = IconScale(n, 1, n.Hover.Now); n.Icon.Scale = new Vector3(z, z, 1); n.Icon.Opacity = 1;
            }
            if (hover != gpuHover)
            {
                if (gpuHover >= 0 && gpuHover < nodes.Count) HoverTo(gpuHover, false);
                gpuHover = hover < nodes.Count ? hover : -1;
                // Far ones first, near ones over them, the hovered one over all (the arrow button stays above).
                for (int i = nodes.Count - 1; i >= 0; i--) Raise(nodes[i].Group);
                if (gpuHover >= 0) { Raise(nodes[gpuHover].Group); HoverTo(gpuHover, true); }
                if (moreNode != null) Raise(moreNode);
                if (moreTip != null) Raise(moreTip);
                Mask();
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                Node n = nodes[i];
                if (i != gpuHover && n.Icon != null && n.Icon.Brush != n.Rest && n.Hover.Resting) n.Icon.Brush = n.Rest;
            }
            if (moreNode != null && moreHot != gpuMoreHot)
            {
                gpuMoreHot = moreHot;
                double from = moreEase.Now, to = moreHot ? 1 : 0;
                moreEase = new Ease { From = from, To = to, At = clk.ElapsedTicks };
                moreNode.Brush = moreHot ? moreBig : moreRest;
                moreNode.StopAnimation("Offset"); moreNode.Offset = MoreAt(1); moreNode.StopAnimation("Opacity"); moreNode.Opacity = 1;
                Glide(moreNode, "Scale", from, to, h => { float z = MoreScale(1, h); return new Vector3(z, z, 1); });
                if (moreHot && moreTip == null) BuildTip();
                if (moreTip != null) moreTip.IsVisible = moreHot;
            }
        }

        void Raise(Visual v) { gpu.Root.Children.Remove(v); gpu.Root.Children.InsertAtTop(v); }

        // "Open in Explorer", tilted like the top label, left of the arrow button.
        void BuildTip()
        {
            int mw = TextRenderer.MeasureText("Open in Explorer", font, new Size(int.MaxValue, 100), TextFormatFlags.NoPadding).Width + 28;
            double ma = style == "list" ? 0 : Math.Min(18.0, 1.0 + 1.9 * items.Count);
            int rise = (int)(mw * Math.Sin(ma * Math.PI / 180));
            var lr = new Rectangle(Math.Max(4, moreRect.Left - 14 - mw), Math.Max(rise + 2, moreRect.Top + (moreRect.Height - LabelH) / 2 - 10), mw, LabelH);
            int x = lr.Left - 8, y = lr.Top - rise - 4, w = mw + 16, h = LabelH + rise + 8;
            moreTip = Sprite2D(gpu.Root, Picture(w, h, g =>
            {
                g.PixelOffsetMode = PixelOffsetMode.Default; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.TranslateTransform(-x, -y);
                float mpx = lr.Right, mpy = lr.Top + lr.Height / 2f;
                g.TranslateTransform(mpx, mpy); g.RotateTransform((float)ma); g.TranslateTransform(-mpx, -mpy);
                using (GraphicsPath gp = Layered.RoundedRect(lr, LabelH / 2f)) using (var b = new SolidBrush(Color.FromArgb(235, 60, 60, 66))) g.FillPath(b, gp);
                using (var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                using (var tb = new SolidBrush(Color.FromArgb(250, 250, 252))) g.DrawStringAA("Open in Explorer", font, tb, lr, fmt);
            }), w, h);
            moreTip.Offset = new Vector3(x, y, 0); moreTip.Opacity = 1;
        }

        // The fan's own window shows nothing visible, but takes the mouse where the items are (alpha 1 of 255), so a click or a
        // drag on an item does not fall through to the window underneath. Redrawn only when the hovered item changes.
        void Mask()
        {
            if (surface == null) surface = new Surface(Width, Height);
            using (Graphics g = surface.Begin())
            using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
            {
                if (style == "grid" && items.Count > 0) g.FillRectangle(b, panel);
                for (int i = 0; i < items.Count; i++)
                {
                    Rectangle r = items[i].Rect;
                    if (i == hover) r.Inflate((int)(IconSize * Grow / 2), (int)(IconSize * Grow / 2));
                    g.FillRectangle(b, r);
                    if (style == "grid") continue;
                    int lw = LabelWidth(items[i]);
                    var lr = new Rectangle(r.Left - lw - 14, r.Top + (r.Height - LabelH) / 2 - LabelLift(i), lw, LabelH);
                    GraphicsState st = g.Save();
                    float px = lr.Right, py = lr.Top + lr.Height / 2f;
                    g.TranslateTransform(px, py); g.RotateTransform((float)items[i].Angle); g.TranslateTransform(-px, -py);
                    g.FillRectangle(b, lr);
                    g.Restore(st);
                }
                if (!moreRect.IsEmpty && items.Count > 0) g.FillEllipse(b, moreRect);
            }
            surface.Present(Handle, Left, Top, 255);
        }
    }
}
