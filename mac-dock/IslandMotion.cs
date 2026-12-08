// A card transition drawn from cached layers on the display's own thread: the UI thread renders every layer once, then
// each refresh only copies and blends them (GDI) and presents the changed part. Nothing else the dock does on the UI
// thread can hold a frame back, and a frame allocates nothing on the managed heap.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime;
using System.Threading;

namespace MacDock
{
    abstract class SheetMotion : IDisposable
    {
        public Rectangle Dirty;                                   // surface pixels that change
        public abstract void Retarget();                          // UI thread: the state changed mid-way
        public abstract void AddHits();                           // UI thread
        public abstract bool Frame(Surface target, double dt);    // frame thread; false once at rest
        public abstract void Finish();                            // UI thread
        public virtual void Dispose() { }
    }

    abstract partial class SheetView
    {
        public virtual SheetMotion StartMotion(Graphics g, RectangleF body) { return null; }
    }

    sealed partial class IslandSheet
    {
        volatile SheetMotion motion;
        VsyncDriver mover;
        readonly object motionLock = new object();
        double motionLast;
        IntPtr motionWindow;
        Point motionAt;
        GCLatencyMode latency;

        public float PixelScale { get { return us; } }

        // A layer of w x h drawing units at device resolution, set up like the card's own drawing.
        public Surface Layer(float w, float h, Action<Graphics> draw)
        {
            var s = IslandCfg.NewSurface((int)Math.Ceiling(w * us), (int)Math.Ceiling(h * us));
            using (Graphics g = s.Begin())
            {
                g.ScaleTransform(us, us);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                draw(g);
            }
            return s;
        }

        bool BeginMotion()
        {
            if (closing || morphing || surface == null || Math.Abs(sw.Value - targetW) >= 0.5 || Math.Abs(sh.Value - targetH) >= 0.5) return false;
            var full = new RectangleF((float)Math.Round((canvasW - targetW) / 2), 4, (float)targetW, (float)targetH);
            var body = new RectangleF(full.Left, full.Top + 52 * Ds, full.Width, full.Height - 52 * Ds);
            SheetMotion m;
            using (Graphics g = Graphics.FromImage(surface.Bitmap)) { g.ScaleTransform(us, us); m = view.StartMotion(g, body); }
            if (m == null) return false;
            timer.Stop();
            if (frames != null) frames.Sleep();
            if (still == null) still = IslandCfg.NewSurface(Width, Height);
            using (Graphics g = still.Begin()) PaintSheet(g, true);
            m.AddHits();
            var all = new Rectangle(0, 0, Width, Height);
            IslandGlass.Apply(this, surface, new RectangleF((canvasW - (float)targetW) / 2f, 4, (float)targetW, (float)targetH), Math.Min((float)targetH / 2f, 32f), 1, us);
            surface.Copy(still, Point.Empty, all);
            m.Frame(surface, 0.007);
            surface.Present(Handle, Left, Top);
            motionWindow = Handle; motionAt = Location;
            latency = GCSettings.LatencyMode;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; // no blocking collection while it moves
            if (mover == null) mover = new VsyncDriver(this, MotionFrame) { OffThread = true };
            motionLast = watch.Elapsed.TotalSeconds;
            motion = m;
            mover.Wake();
            return true;
        }

        void MotionFrame() // the display's thread
        {
            lock (motionLock)
            {
                SheetMotion m = motion;
                if (m == null) return;
                try
                {
                    double now = watch.Elapsed.TotalSeconds, dt = Math.Max(0.001, Math.Min(0.05, now - motionLast));
                    motionLast = now;
                    surface.Copy(still, Point.Empty, m.Dirty);
                    bool more = m.Frame(surface, dt);
                    surface.Present(motionWindow, motionAt.X, motionAt.Y, 255, m.Dirty);
                    PopAnim.Touch();
                    if (more) return;
                }
                catch (Exception e) { Program.Log("Island motion: " + e); }
                mover.Sleep();
                try { BeginInvoke((Action)(() => { if (motion == m) { StopMotion(); Changed(); } })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        void StopMotion()
        {
            SheetMotion m;
            bool locked = Monitor.TryEnter(motionLock, 200);
            m = motion; motion = null;
            if (locked) Monitor.Exit(motionLock);
            if (m == null) return;
            mover.Sleep();
            GCSettings.LatencyMode = latency;
            m.Finish();
            m.Dispose();
        }
    }
}
