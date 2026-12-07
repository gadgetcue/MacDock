// Shared GPU drawing helper (Direct2D on a child or opaque window, no extra dependencies): upload bitmaps once as
// textures, then each frame only moves / blends them on the graphics card. Any failure drops back to the caller's
// GDI+ drawing for the rest of the run. "Use GPU rendering" in Settings (@gpu-render) turns it off.
// Not for per-pixel-alpha layered windows: those are composited by Windows through UpdateLayeredWindow.

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MacDock
{
    sealed class GpuSurface : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] struct SizeU { public uint W, H; }
        [StructLayout(LayoutKind.Sequential)] struct RectF { public float L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct ColorF { public float R, G, B, A; }
        [StructLayout(LayoutKind.Sequential)] struct TargetProps { public int Type; public uint Format; public int AlphaMode; public float DpiX, DpiY; public int Usage, MinLevel; }
        [StructLayout(LayoutKind.Sequential)] struct HwndProps { public IntPtr Hwnd; public SizeU Size; public int Present; }
        [StructLayout(LayoutKind.Sequential)] struct BitmapProps { public uint Format; public int AlphaMode; public float DpiX, DpiY; }

        // Vtable order matters; the _n entries are methods this file never calls.
        [ComImport, Guid("06152247-6f50-465a-9245-118bfd3b6007"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFactory
        {
            void _0(); void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10();
            [PreserveSig] int CreateHwndRenderTarget(ref TargetProps p, ref HwndProps h, out ITarget target);
        }

        [ComImport, Guid("2cd90698-12e2-11dc-9fed-001143a055f9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ITarget
        {
            void _GetFactory();
            [PreserveSig] int CreateBitmap(SizeU size, IntPtr data, uint pitch, ref BitmapProps p, out IntPtr bitmap);
            void _5(); void _6(); void _7(); void _8(); void _9(); void _10(); void _11(); void _12(); void _13(); void _14();
            void _15(); void _16(); void _17(); void _18(); void _19(); void _20(); void _21(); void _22(); void _23(); void _24(); void _25();
            [PreserveSig] void DrawBitmap(IntPtr bitmap, ref RectF dest, float opacity, int interpolation, ref RectF source);
            void _27(); void _28(); void _29(); void _30(); void _31(); void _32(); void _33(); void _34(); void _35(); void _36(); void _37(); void _38(); void _39();
            void _40(); void _41(); void _42(); void _43(); void _44(); void _45(); void _46();
            [PreserveSig] void Clear(ref ColorF color);
            [PreserveSig] void BeginDraw();
            [PreserveSig] int EndDraw(IntPtr tag1, IntPtr tag2);
            void _50(); void _51(); void _52(); void _53(); void _54(); void _55(); void _56(); void _57();
            [PreserveSig] int Resize(ref SizeU size);
        }

        [DllImport("d2d1.dll")] static extern int D2D1CreateFactory(int type, ref Guid iid, IntPtr options, out IFactory factory);

        public static bool Off;     // performance test: measure the old CPU path
        static bool broken;         // set after a failure: stay on the CPU path
        static IFactory factory;
        public static bool Wanted { get { return !Off && SetCfg.GetBool("gpu-render", true); } }
        public static bool Usable { get { return !broken && Wanted; } }

        ITarget target;
        IntPtr hwnd;
        SizeU size;
        sealed class Tex { public Bitmap Source; public IntPtr Ptr; }
        readonly Tex a = new Tex(), b = new Tex();

        static void Fail(string what, int hr)
        {
            broken = true;
            Program.Log("GPU drawing off, using CPU drawing: " + what + " 0x" + hr.ToString("X8"));
        }

        bool Ensure(IntPtr window, int w, int h)
        {
            if (factory == null)
            {
                Guid iid = typeof(IFactory).GUID;
                int hr = D2D1CreateFactory(0, ref iid, IntPtr.Zero, out factory);
                if (hr < 0 || factory == null) { Fail("factory", hr); return false; }
            }
            if (target != null && hwnd != window) Release();
            var want = new SizeU { W = (uint)w, H = (uint)h };
            if (target == null)
            {
                // Hardware only (a software target would be slower than GDI+), 96 dpi so units are pixels, present at once:
                // frames are already paced by the compositor clock.
                var p = new TargetProps { Type = 2, Format = 87, AlphaMode = 3, DpiX = 96, DpiY = 96 };
                var hp = new HwndProps { Hwnd = window, Size = want, Present = 2 };
                int hr = factory.CreateHwndRenderTarget(ref p, ref hp, out target);
                if (hr < 0 || target == null) { target = null; Fail("render target", hr); return false; }
                hwnd = window; size = want;
            }
            else if (size.W != want.W || size.H != want.H)
            {
                int hr = target.Resize(ref want);
                if (hr < 0) { Release(); Fail("resize", hr); return false; }
                size = want;
            }
            return true;
        }

        bool Upload(Tex t, Bitmap src)
        {
            if (t.Source == src && t.Ptr != IntPtr.Zero) return true;
            Free(t);
            var data = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var p = new BitmapProps { Format = 87, AlphaMode = 3, DpiX = 96, DpiY = 96 };
                int hr = target.CreateBitmap(new SizeU { W = (uint)src.Width, H = (uint)src.Height }, data.Scan0, (uint)data.Stride, ref p, out t.Ptr);
                if (hr < 0) { t.Ptr = IntPtr.Zero; Fail("texture " + src.Width + "x" + src.Height, hr); return false; }
                t.Source = src;
                return true;
            }
            finally { src.UnlockBits(data); }
        }

        void DrawAt(Tex t, int off, float opacity, float x = 0, float y = 0)
        {
            var src = new RectF { R = t.Source.Width, B = t.Source.Height };
            var dst = new RectF { L = x, T = y - off, R = x + t.Source.Width, B = y + t.Source.Height - off };
            target.DrawBitmap(t.Ptr, ref dst, opacity, 0, ref src);
        }

        // Draws "under" shifted up by off, then "over" on top with the given opacity. False = draw it with GDI+ instead.
        public bool Draw(IntPtr window, int w, int h, Color back, Bitmap under, int off, Bitmap over, float alpha, float overX = 0, float overY = 0)
        {
            if (!Usable || w < 1 || h < 1 || under == null) return false;
            try
            {
                if (!Ensure(window, w, h) || !Upload(a, under) || (over != null && !Upload(b, over))) return false;
                target.BeginDraw();
                var c = new ColorF { R = back.R / 255f, G = back.G / 255f, B = back.B / 255f, A = 1 };
                target.Clear(ref c);
                DrawAt(a, off, 1);
                if (over != null) DrawAt(b, 0, Math.Max(0, Math.Min(1, alpha)), overX, overY);
                int hr = target.EndDraw(IntPtr.Zero, IntPtr.Zero);
                if (hr == unchecked((int)0x8899000C)) { Release(); return false; } // device lost: new target next frame
                if (hr < 0) { Release(); Fail("draw", hr); return false; }
                return true;
            }
            catch (Exception ex) { Program.Log(ex); broken = true; Release(); return false; }
        }

        static void Free(Tex t)
        {
            if (t.Ptr != IntPtr.Zero) Marshal.Release(t.Ptr);
            t.Ptr = IntPtr.Zero; t.Source = null;
        }

        // Textures of bitmaps that are about to be disposed.
        public void DropTextures() { Free(a); Free(b); }

        void Release()
        {
            DropTextures();
            if (target != null) { try { Marshal.ReleaseComObject(target); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } target = null; }
        }

        public void Dispose() { Release(); }
    }
}
