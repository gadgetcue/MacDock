// THE shared screenshot helper (island, dock widget, menu bar, Control Center all go through it).
//   ScreenCapture.Take(ShotKind.Region, delaySeconds, save);   // call on a UI thread
//   ShotKind.Repeat re-shoots the last selected area. done: a caller's own preview.
// Region and window picking is ShotPicker.cs.
// save = true: PNG in the chosen folder (ShotFolder.cs) and on the clipboard. false: clipboard only.
// Taken is raised (on the calling UI thread) after every successful capture; CountdownLeft is > 0 during a delay.
// Recording lives in Capture.cs.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    enum ShotKind { Full, Monitor, Region, Window, Repeat, Rect }

    sealed class Shot
    {
        public Bitmap Image;        // owned by the receiver of Taken; clone it to keep it past the next capture
        public string Path;         // null for clipboard-only
        public ShotKind Kind;
        public Rectangle Area;      // screen coordinates
    }

    static partial class ScreenCapture
    {
        public static event Action<Shot> Taken;
        public static bool SaveToFile { get { return SetCfg.GetBool("capture-save", true); } set { SetCfg.SetBool("capture-save", value); } }


        static System.Windows.Forms.Timer wait;
        static DateTime due;
        static bool selecting;
        public static int CountdownLeft { get { return wait == null ? 0 : Math.Max(0, (int)Math.Ceiling((due - DateTime.Now).TotalSeconds)); } }
        public static void CancelCountdown() { if (wait != null) { wait.Stop(); wait.Dispose(); wait = null; } }

        public static bool Selecting { get { return selecting; } }

        // The last area picked with Region, in screen coordinates (empty: none yet).
        static Rectangle? lastRegion; // saved off the UI thread: the settings write can wait on a busy disk
        public static Rectangle LastRegion
        {
            get
            {
                if (lastRegion != null) return lastRegion.Value;
                string[] p = (SetCfg.Get("capture-region") ?? "").Split(',');
                int x, y, w, h;
                if (p.Length != 4 || !int.TryParse(p[0], out x) || !int.TryParse(p[1], out y) || !int.TryParse(p[2], out w) || !int.TryParse(p[3], out h) || w < 1 || h < 1) return Rectangle.Empty;
                return new Rectangle(x, y, w, h);
            }
            set
            {
                lastRegion = value;
                ThreadPool.QueueUserWorkItem(_ => SetCfg.Set("capture-region", value.X + "," + value.Y + "," + value.Width + "," + value.Height, false));
            }
        }

        public static void Take(ShotKind kind, int delaySeconds, bool save, Action<Shot> done = null, Rectangle rect = default(Rectangle))
        {
            if (selecting || grabbing) return;
            CancelCountdown();
            if (CaptureCard.CloseCurrent()) Native.DwmFlush(); // the previous popup must not be in the new picture
            if (kind == ShotKind.Repeat)
            {
                rect = LastRegion;
                rect.Intersect(SystemInformation.VirtualScreen);
                kind = rect.IsEmpty ? ShotKind.Region : ShotKind.Rect;
            }
            if (delaySeconds <= 0) { Run(kind, save, done, rect); return; }
            due = DateTime.Now.AddSeconds(delaySeconds);
            wait = new System.Windows.Forms.Timer { Interval = 100 };
            bool counting = true;
            wait.Tick += (s, e) =>
            {
                if (counting)
                {
                    if (DateTime.Now < due) return;
                    counting = false;
                    wait.Interval = 400; // let the countdown leave the screen
                    return;
                }
                CancelCountdown();
                Run(kind, save, done, rect);
            };
            wait.Start();
        }

        static void Run(ShotKind kind, bool save, Action<Shot> done, Rectangle rect)
        {
            try
            {
                Rectangle all = SystemInformation.VirtualScreen;
                Rectangle area = kind == ShotKind.Monitor ? Screen.FromPoint(Cursor.Position).Bounds : kind == ShotKind.Rect ? Rectangle.Intersect(rect, all) : all;
                if (area.Width < 1 || area.Height < 1) return;
                var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb);
                Grab(bmp, area);
                if (kind == ShotKind.Region || kind == ShotKind.Window)
                {
                    selecting = true;
                    var picker = new ShotPicker(bmp, all, kind == ShotKind.Window);
                    picker.FormClosed += (s, e) =>
                    {
                        selecting = false;
                        Rectangle picked = picker.Picked;
                        picked.Intersect(new Rectangle(Point.Empty, bmp.Size));
                        if (picked.Width > 2 && picked.Height > 2)
                        {
                            if (picker.PickedWindow != IntPtr.Zero || picker.PickedRadius > 0 || picker.PickedDesktop) kind = ShotKind.Window; // the area picker's Window chip
                            var onScreen = new Rectangle(picked.X + all.X, picked.Y + all.Y, picked.Width, picked.Height);
                            if (kind == ShotKind.Region) LastRegion = onScreen;
                            try
                            {
                                Bitmap crop = Copy(bmp, picked);
                                float radius = picker.PickedRadius; bool shadow = picker.PickedShadow; IntPtr window = picker.PickedWindow;
                                ShotKind shotKind = kind;
                                if (radius <= 0 && shotKind != ShotKind.Window) Finish(crop, shotKind, save, done, onScreen);
                                else Compose(() =>
                                {
                                    if (radius > 0) using (crop) return Decorate(crop, radius, radius / DeskArt.Radius, shadow);
                                    Bitmap image = WindowImage(window, shadow);
                                    if (image == null) return crop;
                                    crop.Dispose(); return image;
                                }, image => Finish(image, shotKind, save, done, onScreen));
                            }
                            catch (Exception ex) { Fail(ex); }
                        }
                        bmp.Dispose();
                    };
                    picker.Show();
                    picker.Activate();
                    return;
                }
                Finish(bmp, kind, save, done, area);
            }
            catch (Exception e) { selecting = false; Fail(e); }
        }

        static bool grabbing; // Still waits on this thread, which still takes messages (a second hotkey)

        // GDI first, then each monitor as Windows composes it (Windows.Graphics.Capture): GDI gives black for video and
        // games on hardware overlays and fails on some full-screen apps. DRM-protected video is black either way.
        static void Grab(Bitmap bmp, Rectangle area)
        {
            grabbing = true;
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    Exception gdi = null;
                    try { g.CopyFromScreen(area.Location, Point.Empty, area.Size); } catch (Exception e) { gdi = e; }
                    g.CompositingMode = CompositingMode.SourceCopy;
                    bool all = true;
                    foreach (Screen s in Screen.AllScreens)
                    {
                        if (!s.Bounds.IntersectsWith(area)) continue;
                        using (Bitmap still = RecEngine.Still(s.Bounds))
                        {
                            if (still == null || still.Size != s.Bounds.Size) { all = false; continue; }
                            g.DrawImage(still, new Rectangle(s.Bounds.X - area.X, s.Bounds.Y - area.Y, s.Bounds.Width, s.Bounds.Height), new Rectangle(Point.Empty, still.Size), GraphicsUnit.Pixel);
                        }
                    }
                    if (gdi != null && !all) throw gdi;
                }
            }
            finally { grabbing = false; }
        }

        // The window picture and its soft shadow take over half a second: built off the UI thread, shown on it.
        static void Compose(Func<Bitmap> build, Action<Bitmap> show)
        {
            Form ui = DockForm.Instance;
            if (ui == null || !ui.IsHandleCreated) { show(build()); return; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Bitmap image = build();
                    ui.BeginInvoke((Action)(() => { try { show(image); } catch (Exception ex) { Fail(ex); } }));
                }
                catch (Exception ex) { Fail(ex); }
            });
        }

        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);

        // The window alone (even where others cover it), with rounded corners and an optional soft shadow.
        // null: Windows gave no picture, so the caller keeps the crop of the frozen desktop.
        static Bitmap WindowImage(IntPtr window, bool shadow)
        {
            if (window == IntPtr.Zero) return null;
            Bitmap raw = RecEngine.Still(window);
            if (raw == null) return null;
            using (raw)
            {
                float s = Math.Max(96u, GetDpiForWindow(window)) / 96f;
                return Decorate(raw, Native.IsZoomed(window) ? 0 : 8 * s, s, shadow);
            }
        }

        static Bitmap Decorate(Bitmap raw, float radius, float s, bool shadow)
        {
                int pad = shadow ? (int)(40 * s) : 0, drop = shadow ? (int)(12 * s) : 0;
                var result = new Bitmap(raw.Width + pad * 2, raw.Height + pad * 2, PixelFormat.Format32bppPArgb);
                var body = new RectangleF(pad, pad - drop / 2, raw.Width, raw.Height);
                using (Graphics g = Graphics.FromImage(result))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    int steps = (int)(28 * s);
                    for (int i = shadow ? steps : 0; i > 0; i--)
                        using (var path = Layered.RoundedRect(Rectangle.Round(new RectangleF(body.X - i, body.Y + drop - i, body.Width + i * 2, body.Height + i * 2)), radius + i))
                        using (var b = new SolidBrush(Color.FromArgb(Math.Max(1, (int)(5f * (steps - i + 1) / steps / s)), 0, 0, 0)))
                            g.FillPath(b, path);
                    using (var tex = new TextureBrush(raw))
                    {
                        tex.TranslateTransform(body.X, body.Y);
                        if (radius <= 0) g.FillRectangle(tex, body);
                        else using (var path = Layered.RoundedRect(Rectangle.Round(body), radius)) g.FillPath(tex, path);
                    }
                }
                return result;
        }

        static void Fail(Exception e) { Program.Log("Screenshot: " + e.Message); Toast("Screenshot failed: " + e.Message); }

        // UI thread: only the preview happens here; the clipboard and the file are CaptureSave.cs, off this thread.
        static void Finish(Bitmap bmp, ShotKind kind, bool save, Action<Shot> done, Rectangle area)
        {
            var shot = new Shot { Image = bmp, Kind = kind, Area = area, Path = save ? Provisional() : null };
            Persist(Copy(bmp, new Rectangle(Point.Empty, bmp.Size)), shot);
            Action<Shot> h = done ?? Taken;
            if (h != null) h(shot);
            else CaptureCard.Show(shot); // takes over bmp
        }
    }
}
