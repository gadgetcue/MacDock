// One open / close motion for a desktop widget's large view (MacDock's own and the Island's): on the compositor the
// frame grows from the widget's exact rectangle on a soft spring, the content follows, a shadow lifts and settles,
// and closing runs back to the same pixels. The blur and tint are there from the first frame.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Windows.UI.Composition;

namespace MacDock
{
    static class DeskGlide
    {
        public const double OpenMs = 340, CloseMs = 240;
        // The graphics window is up, unseen, this long before anything changes: its pictures and blur are then there.
        public const int Lead = 32;
        // ...and the motion starts this long after the animations are set up: the hand-over timer may run a tick late.
        public const int Start = 64;


        // Takes a drawn window (with its blur) off the screen or puts it back; nothing about it has to be drawn again.
        public static void Hold(Control w, bool on)
        {
            if (w == null || w.IsDisposed || !w.IsHandleCreated) return;
            int v = on ? 1 : 0;
            Native.DwmSetWindowAttribute(w.Handle, 13, ref v, 4);
            LiveBlur.Cloak(w, on);
        }

        // Hands the screen between the graphics window and an ordinary one. Both are complete beforehand and this is only
        // the window manager's show and hide, made together just after a refresh so they land in the same picture. What
        // appears is asked for first.
        public static void Swap(FanGpu gpu, bool toGpu, Control real)
        {
            Native.DwmFlush();
            if (toGpu) { gpu.Seen(true); Hold(real, true); }
            else { Hold(real, false); if (gpu != null) gpu.Seen(false); }
        }

        public static void Settle() { Native.DwmFlush(); } // just after a refresh

        const int Pad = 40; // room for the shadow

        // A critically damped spring both ways: no overshoot. Closing is a touch softer.
        public static double Curve(double u, bool back)
        {
            double k = back ? 7.5 : 8.2;
            return u >= 1 ? 1 : (1 - Math.Exp(-k * u) * (1 + k * u)) / (1 - Math.Exp(-k) * (1 + k));
        }

        // From the widget's layout to the large one: starts just after the frame does.
        public static float Mix(float q) { float u = Math.Max(0, Math.Min(1, (q - 0.16f) / 0.46f)); return u * u * (3 - 2 * u); }

        static Bitmap Shadow(int radius)
        {
            int side = 2 * (Pad + radius) + 8;
            var b = new Bitmap(side, side, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var body = new RectangleF(Pad, Pad, side - 2 * Pad, side - 2 * Pad);
                using (var ink = new SolidBrush(Color.FromArgb(7, 0, 0, 0)))
                    for (int k = Pad - 10; k >= 0; k -= 2)
                    {
                        var r = RectangleF.Inflate(body, k, k);
                        r.Offset(0, 8);
                        using (GraphicsPath p = Layered.RoundedRect(r, radius + k)) g.FillPath(ink, p);
                    }
                // nothing under the glass itself, or it would darken the tint
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var clear = new SolidBrush(Color.Transparent))
                using (GraphicsPath p = Layered.RoundedRect(body, radius)) g.FillPath(clear, p);
            }
            return b;
        }

        // Shows the motion in the graphics window. The caller swaps the real windows around it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Run(FanGpu gpu, Rectangle tile, Bitmap smallPicture, float smallRadius, Rectangle big, Bitmap largePicture, float largeRadius, bool back, double ms = 0)
        {
            Rectangle all = Rectangle.Inflate(Rectangle.Union(tile, big), Pad, Pad);
            Compositor c = gpu.Compositor;
            ContainerVisual holder = c.CreateContainerVisual();
            holder.Size = new Vector2(all.Width, all.Height);
            CompositionRoundedRectangleGeometry shape = c.CreateRoundedRectangleGeometry();
            holder.Clip = c.CreateGeometricClip(shape);
            if (LiveBlur.On)
            {
                SpriteVisual blur = c.CreateSpriteVisual();
                blur.Size = holder.Size;
                blur.Brush = gpu.Backdrop();
                holder.Children.InsertAtTop(blur);
            }
            SpriteVisual a = c.CreateSpriteVisual(), b = c.CreateSpriteVisual(), shade = c.CreateSpriteVisual();
            a.Brush = gpu.Upload(smallPicture); b.Brush = gpu.Upload(largePicture);
            holder.Children.InsertAtTop(a); holder.Children.InsertAtTop(b);
            using (Bitmap s = Shadow((int)largeRadius))
            {
                CompositionNineGridBrush nine = c.CreateNineGridBrush();
                nine.Source = gpu.Upload(s);
                nine.SetInsets(Pad + (int)largeRadius);
                nine.IsCenterHollow = true;
                shade.Brush = nine;
            }

            var linear = c.CreateLinearEasingFunction();
            var at3 = c.CreateVector3KeyFrameAnimation();
            var at2 = c.CreateVector2KeyFrameAnimation();
            var size = c.CreateVector2KeyFrameAnimation();
            var corner = c.CreateVector2KeyFrameAnimation();
            var shadeAt = c.CreateVector3KeyFrameAnimation();
            var shadeSize = c.CreateVector2KeyFrameAnimation();
            var lift = c.CreateScalarKeyFrameAnimation();
            var old = c.CreateScalarKeyFrameAnimation();
            var fresh = c.CreateScalarKeyFrameAnimation();
            const int Samples = 90;
            for (int k = 0; k <= Samples; k++)
            {
                float t = k / (float)Samples;
                float p = (float)Curve(t, back), q = back ? 1 - p : p; // q: how far towards the large view
                var o = new Vector2(tile.X + (big.X - tile.X) * q - all.X, tile.Y + (big.Y - tile.Y) * q - all.Y);
                var z = new Vector2(tile.Width + (big.Width - tile.Width) * q, tile.Height + (big.Height - tile.Height) * q);
                float rad = smallRadius + (largeRadius - smallRadius) * q, mix = Mix(q);
                var r = new Vector2(rad, rad);
                var so = new Vector3(o.X - Pad, o.Y - Pad, 0);
                var sz = new Vector2(z.X + 2 * Pad, z.Y + 2 * Pad);
                // the shadow lifts while it moves and is gone at both ends, where the real windows have none
                float high = (float)Math.Sin(Math.PI * Math.Max(0, Math.Min(1, q)));
                if (k == 0)
                {
                    a.Offset = b.Offset = new Vector3(o, 0); a.Size = b.Size = z; shape.Offset = o; shape.Size = z; shape.CornerRadius = r;
                    a.Opacity = 1 - mix; b.Opacity = mix; shade.Offset = so; shade.Size = sz; shade.Opacity = high;
                }
                at3.InsertKeyFrame(t, new Vector3(o, 0), linear); at2.InsertKeyFrame(t, o, linear);
                size.InsertKeyFrame(t, z, linear); corner.InsertKeyFrame(t, r, linear);
                shadeAt.InsertKeyFrame(t, so, linear); shadeSize.InsertKeyFrame(t, sz, linear); lift.InsertKeyFrame(t, high, linear);
                old.InsertKeyFrame(t, 1 - mix, linear); fresh.InsertKeyFrame(t, mix, linear);
            }
            TimeSpan span = TimeSpan.FromMilliseconds(ms > 0 ? ms : back ? CloseMs : OpenMs);
            at3.Duration = at2.Duration = size.Duration = corner.Duration = shadeAt.Duration = shadeSize.Duration = lift.Duration = old.Duration = fresh.Duration = span;
            at3.DelayTime = at2.DelayTime = size.DelayTime = corner.DelayTime = shadeAt.DelayTime = shadeSize.DelayTime = lift.DelayTime = old.DelayTime = fresh.DelayTime = TimeSpan.FromMilliseconds(Start);
            gpu.Root.Children.InsertAtTop(shade);
            gpu.Root.Children.InsertAtTop(holder);
            foreach (SpriteVisual v in new[] { a, b }) { v.StartAnimation("Offset", at3); v.StartAnimation("Size", size); }
            a.StartAnimation("Opacity", old); b.StartAnimation("Opacity", fresh);
            shade.StartAnimation("Offset", shadeAt); shade.StartAnimation("Size", shadeSize); shade.StartAnimation("Opacity", lift);
            shape.StartAnimation("Offset", at2); shape.StartAnimation("Size", size); shape.StartAnimation("CornerRadius", corner);
            gpu.Show(all, false); // drawn, not seen
        }

        // A large view grows in place: it keeps the widget's own corner (the one nearest the screen edge), kept on the screen.
        public static Point Anchor(Rectangle tile, Rectangle area, int wide, int high)
        {
            int ax = tile.Left + tile.Width / 2 < area.Left + area.Width / 2 ? tile.Left : tile.Right - wide;
            int ay = tile.Top + tile.Height / 2 < area.Top + area.Height / 2 ? tile.Top : tile.Bottom - high;
            return new Point(Math.Max(area.Left + 8, Math.Min(area.Right - 8 - wide, ax)), Math.Max(area.Top + 8, Math.Min(area.Bottom - 8 - high, ay)));
        }
    }

    // The Island's view opened by a desktop widget: the same motion from the widget and back to it.
    sealed partial class IslandSheet
    {
        public static DeskWindow DeskFrom;   // the widget, while OpenSheetFromDesk runs
        bool desk, veiled;                   // opened by a widget; hidden while the motion stands in for it
        DeskWindow deskFrom;
        FanGpu deskGpu;

        // The island's pill steps aside for a view of its own, never for one a desktop widget opened.
        public static bool TakesPill { get { return IsOpen && !open.desk; } }

        Rectangle PanelOnScreen()
        {
            return new Rectangle(Left + (int)Math.Round((canvasW - targetW) / 2 * us), Top + (int)Math.Round(4 * us), (int)Math.Round(targetW * us), (int)Math.Round(targetH * us));
        }

        // The view as it looks at rest, cut to its panel.
        Bitmap PanelPicture()
        {
            using (Surface s = IslandCfg.NewSurface(Width, Height))
            {
                // drawn open even while closing, with the glass baked in; the window's own blur is not touched
                bool was = closing; closing = false;
                try { using (Graphics g = s.Begin()) PaintSheet(g, false); }
                finally { closing = was; }
                Rectangle p = PanelOnScreen(); p.Offset(-Left, -Top);
                p.Intersect(new Rectangle(0, 0, Width, Height));
                return s.Bitmap.Clone(p, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            }
        }

        bool DeskMove(bool back, Action done)
        {
            if (deskFrom == null || deskFrom.IsDisposed || Motion.Reduced) return false;
            try
            {
                DropDeskGpu();
                if (back) deskFrom.Refresh(true); // the tile is brought up to date while it is still away
                deskGpu = FanGpu.Take();
                if (deskGpu == null) return false;
                using (Bitmap large = PanelPicture())
                    DeskGlide.Run(deskGpu, deskFrom.Bounds, deskFrom.Picture, DeskArt.Radius * deskFrom.Zoom, PanelOnScreen(), large, 32f * us, back);
                int ms = (int)(back ? DeskGlide.CloseMs : DeskGlide.OpenMs) + DeskGlide.Start;
                FanGpu g = deskGpu;
                // the graphics window takes over from the tile, or from this view; at the end it hands to the other one
                DeskLater(DeskGlide.Lead, () => DeskGlide.Swap(g, true, back ? (Control)this : deskFrom));
                if (back) DeskLater(ms + 16, () => { DeskGlide.Swap(g, false, deskFrom); DeskLater(50, done); });
                else DeskLater(ms + 16, done);
                Program.Log("Widget view " + view.Title + (back ? " collapse" : " expand") + " from " + deskFrom.Bounds);
                return true;
            }
            catch (Exception e) { FanGpu.Fail(e); DropDeskGpu(); veiled = false; return false; }
        }

        void DeskIn()
        {
            Action arrive = () =>
            {
                if (closing) return;
                veiled = false; Redraw();
                DeskGlide.Swap(deskGpu, false, this);
                if (!TestMode) TakeFocus();
                DeskLater(50, DropDeskGpu);
            };
            if (DeskMove(false, arrive)) return;
            veiled = false;
            DeskGlide.Hold(this, false);
            if (deskFrom != null && !deskFrom.IsDisposed) DeskGlide.Hold(deskFrom, true);
            Redraw();
        }

        void DropDeskGpu() { if (deskGpu != null) { deskGpu.Release(); deskGpu = null; } }

        void DeskGone() { DropDeskGpu(); DeskGlide.Hold(deskFrom, false); }

        void DeskLater(int ms, Action work)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (o, e) => { t.Dispose(); if (!IsDisposed) work(); };
            t.Start();
        }
    }
}
