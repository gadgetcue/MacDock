// Settings window: live compositor blur behind it (LiveBlur, "Blur style" setting), window borders, keyboard scrolling.
// The window is made of ordinary opaque child controls, so the glass is a uniform see-through window over the blur:
// hit testing, text rendering and GPU scrolling stay exactly as in the opaque window.

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class SettingsForm
    {
        [StructLayout(LayoutKind.Sequential)] struct GRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out GRect r);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out GRect r, int size);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [DllImport("user32.dll")] static extern bool IsWindowArranged(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetFocus();

        double fade = 1; // 0..1 while the window fades in or out
        System.Windows.Forms.Timer glassTimer; // follows the Blur style setting and Windows' transparency switch

        static double RestOpacity { get { return !LiveBlur.On ? 1 : SetUi.Dark ? 0.86 : 0.90; } }

        void SetFade(double k) { fade = k; ApplyGlass(); }

        bool zooming; // maximizing: opaque and no blur, so nothing shows through or ahead of the window
        bool settling; // just maximized: stays opaque until the blur behind it has been composed
        internal void ZoomDone()
        {
            zooming = false; settling = true; ApplyGlass();
            var t = new System.Windows.Forms.Timer { Interval = 150 };
            t.Tick += (s, a) => { t.Dispose(); settling = false; ApplyGlass(); };
            t.Start();
        }

        void ApplyGlass()
        {
            if (!IsHandleCreated || IsDisposed || !Visible) return;
            double o = zooming || settling ? fade : fade * RestOpacity;
            if (Math.Abs(Opacity - o) > 0.002) Opacity = o;
            if (!LiveBlur.On || zooming) { LiveBlur.Set(this); return; }
            GRect w, f;
            if (!GetWindowRect(Handle, out w)) return;
            if (DwmGetWindowAttribute(Handle, 9, out f, 16) != 0) f = w; // the visible frame, without the resize borders
            bool square = WindowState == FormWindowState.Maximized || IsWindowArranged(Handle);
            float radius = square ? 0 : 8f * GetDpiForWindow(Handle) / 96f;
            LiveBlur.Set(this, new GlassShape(new RectangleF(f.Left - w.Left, f.Top - w.Top, f.Right - f.Left, f.Bottom - f.Top), radius));
            LiveBlur.Presented(Handle, (byte)Math.Round(255 * fade));
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (glassTimer == null)
            {
                glassTimer = new System.Windows.Forms.Timer { Interval = 700 };
                glassTimer.Tick += (s, a) => ApplyGlass();
                Disposed += (s, a) => glassTimer.Dispose();
                glassTimer.Start();
            }
            ApplyGlass();
        }

        // Width of the invisible resize border Windows adds around a sizable window.
        int FrameBorder()
        {
            uint dpi = GetDpiForWindow(Handle);
            return GetSystemMetricsForDpi(32, dpi) + GetSystemMetricsForDpi(92, dpi);
        }

        // Brings back a minimised window the way it was (a maximised window stays maximised).
        void Unminimize() { if (WindowState == FormWindowState.Minimized) Native.ShowWindow(Handle, 9); }

        // Arrows, Page Up/Down, Home and End scroll the page. Text boxes keep the keys they need.
        bool ScrollKey(Keys key)
        {
            if (HotkeyHook.Capture != null) return false;
            bool typing = Control.FromHandle(GetFocus()) is TextBoxBase;
            float page = viewport.Height * 0.9f, to, at = vsync != null && vsync.Active ? (float)Kin.Goal : scroll;
            if (key == Keys.PageDown) to = at + page;
            else if (key == Keys.PageUp) to = at - page;
            else if (typing) return false;
            else if (key == Keys.Down) to = at + 56;
            else if (key == Keys.Up) to = at - 56;
            else if (key == Keys.Home) to = 0;
            else if (key == Keys.End) to = body.Height;
            else return false;
            contentBar.Poke();
            Glide();
            lock (pageMotion) Kin.Glide(to);
            return true;
        }
    }
}
