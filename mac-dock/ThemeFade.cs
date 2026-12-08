// Light/dark switch without a jump: the picture each layered window shows is kept, everything is redrawn in the new
// theme, and the two are cross-faded at the monitor's refresh rate. Hooked into Surface.Present, so it covers the dock,
// menu bar, Control Center and every other surface on the main UI thread.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class ThemeFade
    {
        const double Seconds = 0.35, HoldMax = 0.7; // hold: the old picture stays while new icons load

        sealed class Win { public Surface Now, Old, Mix; public byte Opacity; }

        static readonly Dictionary<IntPtr, Win> windows = new Dictionary<IntPtr, Win>(); // main thread only
        static readonly Stopwatch watch = new Stopwatch();
        static VsyncDriver driver;
        static bool holding;
        static uint progress; // 0..256 towards the new picture
        static int frames;


        static bool Main { get { return Thread.CurrentThread.ManagedThreadId == 1; } }

        // The one way the dock changes theme. UI thread.
        public static void Switch(bool light)
        {
            if (Theme.Light == light) return;
            DockForm dock = DockForm.Instance;
            Run(() =>
            {
                Theme.Light = light;
                WindowTheme.ThemeChanged();
                if (dock != null) { IconPack.Reset(); MissionControl.ResetIcons(); dock.RefreshIcons(); }
                foreach (Form f in Application.OpenForms.Cast<Form>().ToArray())
                {
                    TopBar bar = f as TopBar;
                    GlassPanel panel = f as GlassPanel;
                    if (bar != null) bar.CcRefresh();
                    else if (panel != null) panel.ThemeChanged();
                    else f.Invalidate(true);
                }
            });
        }

        // Any change of look: the old pictures are kept, "change" redraws, and the two are cross-faded. UI thread.
        public static void Run(Action change)
        {
            DockForm dock = DockForm.Instance;
            bool fade = Main && dock != null && dock.IsHandleCreated && !Motion.Reduced;
            if (fade) Begin();
            try { change(); }
            catch (Exception ex) { Program.Log(ex); }
            finally
            {
                if (fade)
                {
                    if (driver == null) driver = new VsyncDriver(dock, Step);
                    holding = true;
                    frames = 0;
                    watch.Restart();
                    driver.Wake();
                }
            }
        }

        static void Begin()
        {
            foreach (KeyValuePair<IntPtr, Win> pair in windows.ToArray())
            {
                Win w = pair.Value;
                if (w.Now == null || !Native.IsWindowVisible(pair.Key)) { Drop(w); windows.Remove(pair.Key); continue; }
                // Switched again mid-fade: start from what is on screen now.
                var old = new Surface(w.Now.Width, w.Now.Height);
                old.Copy(w.Old != null && w.Mix.Width == w.Now.Width && w.Mix.Height == w.Now.Height ? w.Mix : w.Now, System.Drawing.Point.Empty, new System.Drawing.Rectangle(0, 0, old.Width, old.Height));
                Drop(w);
                w.Old = old;
                w.Mix = new Surface(old.Width, old.Height);
                w.Mix.Copy(old, System.Drawing.Point.Empty, new System.Drawing.Rectangle(0, 0, old.Width, old.Height));
            }
            progress = 0;
        }

        static void Step()
        {
            if (holding)
            {
                if (!IconWorker.Idle && watch.Elapsed.TotalSeconds < HoldMax) return;
                holding = false;
                foreach (Win w in windows.Values) // a picture that is the same in both themes costs no frames
                    if (w.Old != null && w.Now != null && w.Now.Same(w.Old)) Drop(w);
                watch.Restart();
            }
            double t = Math.Min(1, watch.Elapsed.TotalSeconds / Seconds);
            progress = (uint)Math.Round(Tokens.EaseInOut(t) * 256);
            foreach (KeyValuePair<IntPtr, Win> pair in windows.ToArray())
            {
                Win w = pair.Value;
                if (w.Old == null || w.Now == null || !Native.IsWindowVisible(pair.Key)) continue;
                Surface send = Blend(w);
                send.Repaint(pair.Key, w.Opacity);
            }
            frames++;
            if (t >= 1)
            {
                Program.Log("Theme fade: " + frames + " frames in " + watch.ElapsedMilliseconds + " ms, " + string.Join(" ", windows.Values.Where(w => w.Old != null).Select(w => w.Old.Width + "x" + w.Old.Height).ToArray()) + ", refresh " + (driver.Dt * 1000).ToString("0.0") + " ms");
                foreach (Win w in windows.Values) Drop(w);
                driver.Sleep();
            }
        }

        static Surface Blend(Win w)
        {
            if (w.Old == null || w.Old.Width != w.Now.Width || w.Old.Height != w.Now.Height) return w.Now;
            w.Mix.Cross(w.Old, w.Now, progress);
            return w.Mix;
        }

        static void Drop(Win w)
        {
            if (w.Old != null) { w.Old.Dispose(); w.Mix.Dispose(); w.Old = w.Mix = null; }
        }

        // Called by every present: records the window's picture and returns what should really be sent.
        public static Surface Presenting(Surface s, IntPtr hwnd, byte opacity)
        {
            if (!Main) return s;
            Win w;
            if (!windows.TryGetValue(hwnd, out w)) windows[hwnd] = w = new Win();
            w.Now = s; w.Opacity = opacity;
            return Blend(w);
        }

        public static void Opacity(IntPtr hwnd, byte opacity)
        {
            Win w;
            if (Main && windows.TryGetValue(hwnd, out w)) w.Opacity = opacity;
        }

        public static void Gone(Surface s)
        {
            if (!Main) return;
            foreach (Win w in windows.Values) if (w.Now == s) w.Now = null;
        }
    }

    sealed partial class Surface
    {
        // This surface becomes "from" moved "f" of 256 towards "to" (all the same size).
        public unsafe void Cross(Surface from, Surface to, uint f)
        {
            int width = Width;
            System.Threading.Tasks.Parallel.For(0, Height, y =>
            {
                long at = (long)y * width;
                uint* d = (uint*)bits + at, a = (uint*)from.bits + at, b = (uint*)to.bits + at;
                for (int x = 0; x < width; x++) d[x] = Mix(a[x], b[x], f);
            });
        }

        public unsafe bool Same(Surface other)
        {
            if (other.Width != Width || other.Height != Height) return false;
            uint* a = (uint*)bits, b = (uint*)other.bits;
            for (long i = (long)Width * Height - 1; i >= 0; i--) if (a[i] != b[i]) return false;
            return true;
        }

        // New pixels for a window that stays where it is.
        public void Repaint(IntPtr hwnd, byte opacity)
        {
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = opacity, AlphaFormat = 1 };
            IntPtr mem = Marshal.AllocHGlobal(16); // size, then source point
            try
            {
                Marshal.WriteInt32(mem, 0, Width); Marshal.WriteInt32(mem, 4, Height); Marshal.WriteInt64(mem, 8, 0);
                UpdateAlphaOnly(hwnd, IntPtr.Zero, IntPtr.Zero, mem, memDc, IntPtr.Add(mem, 8), 0, ref blend, 2);
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
    }
}
