// The dock's own macOS-style folder: shown while a pinned folder's icon is loading, and when Windows can't
// give one (drive asleep, unplugged or busy). Vector drawn at the dock's icon size, so it stays sharp.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace MacDock
{
    static class FolderArt
    {
        // Folders whose icon failed: tried again after 2, 4, 8 ... then every 60 s until Windows delivers it.
        sealed class Miss { public int Count, At; }
        static readonly Dictionary<string, Miss> missed = new Dictionary<string, Miss>(StringComparer.OrdinalIgnoreCase);

        // The folder's shell icon, else the drawn folder (never the app logo or a generic file icon).
        public static Bitmap Load(string path)
        {
            Bitmap b = null;
            try { if (!TestFail(path) && Directory.Exists(path)) b = DockForm.LoadShellIcon(path, 0, 0); }
            catch (Exception ex) { Program.Log(ex); }
            if (b != null && ShellIcons.IsBlank(b)) { b.Dispose(); b = null; }
            lock (missed)
            {
                Miss m;
                bool known = missed.TryGetValue(path, out m);
                if (b != null)
                {
                    if (known) { missed.Remove(path); Program.Log("folder icon recovered " + path); }
                    return b;
                }
                if (!known) { missed[path] = m = new Miss(); Program.Log("folder icon unavailable, drawing it and retrying " + path); }
                m.At = unchecked(Environment.TickCount + Math.Min(60000, 2000 << Math.Min(m.Count++, 5)));
            }
            return Draw(DockForm.IconSourcePx);
        }

        // True once per due retry.
        public static bool RetryDue(string path)
        {
            lock (missed)
            {
                Miss m;
                if (!missed.TryGetValue(path, out m) || unchecked(Environment.TickCount - m.At) < 0) return false;
                m.At = unchecked(Environment.TickCount + 60000); // the worker sets the real next time
                return true;
            }
        }

        // Test hook: <exe folder>\scratch\foldericon.test holds how many loads of each folder fail after a start.
        static int testFails = -1;
        static readonly Dictionary<string, int> tested = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static bool TestFail(string path)
        {
            lock (tested)
            {
                if (testFails < 0)
                {
                    testFails = 0;
#if SELFTEST
                    try { string f = Path.Combine(AppPaths.ExeDir, "scratch", "foldericon.test"); if (File.Exists(f)) int.TryParse(File.ReadAllText(f).Trim(), out testFails); }
                    catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
#endif
                }
                int n; tested.TryGetValue(path, out n);
                if (n >= testFails) return false;
                tested[path] = n + 1;
                return true;
            }
        }

        public static Bitmap Draw(int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.ScaleTransform(size / 256f, size / 256f);

                // Back panel with its tab.
                using (var back = new GraphicsPath())
                {
                    back.AddArc(16, 38, 36, 36, 180, 90);
                    back.AddArc(76, 38, 24, 24, 270, 50);
                    back.AddBezier(97.7f, 40.8f, 108, 50, 110, 62, 126, 62);
                    back.AddArc(204, 62, 36, 36, 270, 90);
                    back.AddArc(204, 182, 36, 36, 0, 90);
                    back.AddArc(16, 182, 36, 36, 90, 90);
                    back.CloseFigure();
                    using (var br = new LinearGradientBrush(new RectangleF(0, 36, 256, 186), Color.FromArgb(52, 154, 222), Color.FromArgb(38, 132, 204), 90f))
                        g.FillPath(br, back);
                }
                // Front flap, lighter, with a highlight along its top edge.
                using (GraphicsPath front = Round(new RectangleF(16, 80, 224, 138), 18))
                using (var br = new LinearGradientBrush(new RectangleF(0, 79, 256, 140), Color.FromArgb(129, 212, 250), Color.FromArgb(70, 170, 234), 90f))
                    g.FillPath(br, front);
                using (var pen = new Pen(Color.FromArgb(190, 196, 238, 255), 2.5f))
                {
                    g.DrawArc(pen, 17.5f, 81.5f, 33, 33, 180, 90);
                    g.DrawLine(pen, 34, 81.5f, 222, 81.5f);
                    g.DrawArc(pen, 205.5f, 81.5f, 33, 33, 270, 90);
                }
            }
            return bmp;
        }

        static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = radius * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
