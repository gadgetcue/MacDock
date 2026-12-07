// Minimized windows as their own dock items (like macOS "minimize into a separate tile"): a snapshot taken as the window
// minimizes, with the app's icon in the corner. Click restores the window.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class MinimizedDock
    {
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        static readonly Dictionary<IntPtr, Bitmap> shots = new Dictionary<IntPtr, Bitmap>();
        static readonly Dictionary<IntPtr, Bitmap> composed = new Dictionary<IntPtr, Bitmap>();

        public static bool On { get { return SetCfg.GetBool("minimize-to-dock", true); } }

        // With the genie effect the tile's slot is made before the window flies into it ("expected": the window may not be
        // minimized yet), its picture stays hidden while the effect draws that window, and tiles stay in the order the
        // windows were minimized, so none of them changes place when the dock is rebuilt.
        static readonly Dictionary<IntPtr, int> order = new Dictionary<IntPtr, int>(), expected = new Dictionary<IntPtr, int>(), hidden = new Dictionary<IntPtr, int>();
        static int next;

        static bool Live(Dictionary<IntPtr, int> until, IntPtr h)
        {
            lock (order) { int t; if (!until.TryGetValue(h, out t)) return false; if (unchecked(Environment.TickCount - t) < 0) return true; until.Remove(h); return false; }
        }
        public static void Expect(IntPtr h) { lock (order) { if (!order.ContainsKey(h)) order[h] = ++next; expected[h] = Environment.TickCount + 1500; } }
        public static bool Expected(IntPtr h) { return Live(expected, h); }
        public static void Hide(IntPtr h) { lock (order) hidden[h] = Environment.TickCount + 2500; } // never for good, whatever happens
        public static void Unhide(IntPtr h) { lock (order) hidden.Remove(h); }
        public static bool Hidden(IntPtr h) { return Live(hidden, h); }
        public static int Order(IntPtr h) { lock (order) { int n; if (!order.TryGetValue(h, out n)) order[h] = n = ++next; return n; } }
        public static void Forget(IntPtr h) { lock (order) { order.Remove(h); expected.Remove(h); hidden.Remove(h); } }
        public static void Keep(ICollection<IntPtr> tiles) { lock (order) foreach (IntPtr h in order.Keys.ToList()) if (!tiles.Contains(h)) order.Remove(h); }

        // The picture the effect flew into the tile becomes the tile's picture (premultiplied BGRA, w x h).
        public static void Use(IntPtr hwnd, IntPtr bits, int w, int h)
        {
            try
            {
                float s = Math.Min(160f / w, 160f / h);
                var small = new Bitmap(Math.Max(1, (int)(w * s)), Math.Max(1, (int)(h * s)), PixelFormat.Format32bppPArgb);
                using (var full = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits))
                using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(full, 0, 0, small.Width, small.Height); }
                lock (shots)
                {
                    Bitmap old; if (shots.TryGetValue(hwnd, out old)) old.Dispose();
                    shots[hwnd] = small;
                    composed.Remove(hwnd);
                }
                if (IsIconic(hwnd)) Save(hwnd);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // Called from the minimize hook, before the window is gone. The capture runs on a worker so a hung app can't stall the dock.
        public static void Capture(IntPtr hwnd) { Capture(hwnd, false); }
        static void Capture(IntPtr hwnd, bool quiet)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    RECT r; if (!GetWindowRect(hwnd, out r)) return;
                    int w = r.Right - r.Left, h = r.Bottom - r.Top;
                    if (w < 40 || h < 40 || w > 10000 || h > 10000) { if (!quiet) Program.Log("MINDOCK capture: window already minimized, keeping the last snapshot"); return; }
                    var full = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(full))
                    {
                        IntPtr dc = g.GetHdc();
                        bool ok; try { ok = PrintWindow(hwnd, dc, 2 /*PW_RENDERFULLCONTENT*/); } finally { g.ReleaseHdc(dc); }
                        if (!ok) { full.Dispose(); if (!quiet) Program.Log("MINDOCK capture: PrintWindow failed"); return; }
                    }
                    if (Blank(full)) { full.Dispose(); if (!quiet) Program.Log("MINDOCK capture: blank frame"); return; } // already minimized: Windows gave an empty frame
                    float s = Math.Min(160f / w, 160f / h);
                    var small = new Bitmap(Math.Max(1, (int)(w * s)), Math.Max(1, (int)(h * s)), PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(full, 0, 0, small.Width, small.Height); }
                    full.Dispose(); if (!quiet) Program.Log("MINDOCK capture ok " + w + "x" + h);
                    lock (shots)
                    {
                        Bitmap old; if (shots.TryGetValue(hwnd, out old)) old.Dispose(); else if (quiet) Program.Log("MINDOCK snapshot of front window " + hwnd + " " + w + "x" + h);
                        shots[hwnd] = small;
                        composed.Remove(hwnd); // rebuilt on next use; the old tile may still be on screen, so it is not disposed here
                    }
                    if (IsIconic(hwnd)) Save(hwnd);
                    if (!quiet) { var d = DockForm.Instance; if (d != null && d.IsHandleCreated) d.BeginInvoke((Action)d.RebuildSoon); }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        static IntPtr lastFg; static long lastAt; static readonly uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        // By the time Windows reports a minimize the window is often already gone, so the window in front is snapshotted
        // now and then (on a worker); a minimize then has a recent picture to show.
        public static void Track()
        {
            try
            {
                if (!On) return;
                IntPtr fg = GetForegroundWindow(); uint pid;
                if (fg == IntPtr.Zero || IsIconic(fg) || !IsWindowVisible(fg)) return;
                GetWindowThreadProcessId(fg, out pid); if (pid == self) return;
                long now = Environment.TickCount;
                if (fg == lastFg && now - lastAt < 6000) return;
                lastFg = fg; lastAt = now;
                Capture(fg, true);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Windows gives no picture of a window that is already minimized, so every open window without one is snapshotted
        // while it still can be (also ones never in front, e.g. minimized all at once). Two per call; a failure is retried.
        static readonly Dictionary<IntPtr, int> tried = new Dictionary<IntPtr, int>();
        public static void Fill(IEnumerable<IntPtr> windows)
        {
            int left = 2, now = Environment.TickCount;
            foreach (IntPtr h in windows)
            {
                if (IsIconic(h) || !IsWindowVisible(h)) continue;
                lock (shots) if (shots.ContainsKey(h)) continue;
                int at; if (tried.TryGetValue(h, out at) && unchecked(now - at) < 10000) continue;
                tried[h] = now; Capture(h, true);
                if (--left == 0) return;
            }
        }

        // The pictures of minimized windows are also kept on disk, so a restarted (updated) dock still has them.
        static readonly string cache = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "minimized");
        static string CacheFile(IntPtr h) { uint pid; GetWindowThreadProcessId(h, out pid); return Path.Combine(cache, h.ToInt64() + "_" + pid + ".png"); }

        static void Save(IntPtr h)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Bitmap copy;
                    lock (shots) { Bitmap s; if (!shots.TryGetValue(h, out s)) return; copy = new Bitmap(s); }
                    using (copy) { Directory.CreateDirectory(cache); copy.Save(CacheFile(h), ImageFormat.Png); }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // a cache only
            });
        }

        static Bitmap Load(IntPtr h)
        {
            try
            {
                string f = CacheFile(h);
                if (!File.Exists(f)) return null;
                using (var stream = new MemoryStream(File.ReadAllBytes(f)))
                using (var img = new Bitmap(stream))
                {
                    var b = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppPArgb); // a copy: img needs the stream
                    using (Graphics g = Graphics.FromImage(b)) g.DrawImage(img, new Rectangle(0, 0, b.Width, b.Height));
                    return b;
                }
            }
            catch { return null; }
        }

        // Once per run: drops pictures from before this sign-in (window handles are reused) and of windows now gone.
        static bool swept;
        static void Sweep()
        {
            if (swept) return;
            swept = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!Directory.Exists(cache)) return;
                    DateTime boot = DateTime.UtcNow.AddMilliseconds(-(double)GetTickCount64());
                    foreach (string f in Directory.GetFiles(cache, "*.png"))
                    {
                        long h;
                        if (File.GetLastWriteTimeUtc(f) < boot || !long.TryParse(Path.GetFileName(f).Split('_')[0], out h) || !IsWindow(new IntPtr(h))) File.Delete(f);
                    }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
        }

        static bool Blank(Bitmap b)
        {
            int dark = 0, n = 0;
            for (int y = b.Height / 8; y < b.Height; y += Math.Max(1, b.Height / 8))
                for (int x = b.Width / 8; x < b.Width; x += Math.Max(1, b.Width / 8))
                { Color c = b.GetPixel(x, y); n++; if (c.A == 0 || (c.R + c.G + c.B) < 6) dark++; }
            return n > 0 && dark == n;
        }

        // A window that is already minimized with no snapshot: PrintWindow on it is empty, but DWM still has its picture.
        // It is drawn as a DWM thumbnail on a window of ours far off screen, and that window is read back. UI thread only.
        [StructLayout(LayoutKind.Sequential)] struct THUMBSIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] struct THUMBPROPS { public int dwFlags; public RECT rcDestination, rcSource; public byte opacity; public int fVisible, fSourceClientAreaOnly; }
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out THUMBSIZE size);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref THUMBPROPS p);

        sealed class OffScreen : Form
        {
            public OffScreen() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = Color.Black; }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams { get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x08000000; return cp; } } // tool, no-activate
        }

        static bool reading; // one at a time
        static void FromDwm(IntPtr hwnd)
        {
            var dock = DockForm.Instance;
            int at, now = Environment.TickCount;
            if (reading || dock == null || dock.InvokeRequired || (tried.TryGetValue(hwnd, out at) && unchecked(now - at) < 10000)) return;
            reading = true; tried[hwnd] = now;
            OffScreen host = null; IntPtr thumb = IntPtr.Zero;
            Action done = () => { if (thumb != IntPtr.Zero) DwmUnregisterThumbnail(thumb); if (host != null) host.Dispose(); reading = false; };
            try
            {
                Rectangle all = SystemInformation.VirtualScreen;
                host = new OffScreen { Bounds = new Rectangle(all.Left - 2000, all.Top, 160, 160) };
                THUMBSIZE src;
                if (DwmRegisterThumbnail(host.Handle, hwnd, out thumb) != 0 || DwmQueryThumbnailSourceSize(thumb, out src) != 0 || src.cx < 40 || src.cy < 40) { done(); return; }
                float s = Math.Min(160f / src.cx, 160f / src.cy);
                int w = Math.Max(1, (int)(src.cx * s)), h = Math.Max(1, (int)(src.cy * s));
                host.Show();
                host.Bounds = new Rectangle(all.Left - 2000, all.Top, w, h);
                var p = new THUMBPROPS { dwFlags = 0x1 | 0x4 | 0x8, rcDestination = new RECT { Right = w, Bottom = h }, opacity = 255, fVisible = 1 };
                DwmUpdateThumbnailProperties(thumb, ref p);
                var wait = new System.Windows.Forms.Timer { Interval = 250 }; // DWM needs a few frames to draw it
                wait.Tick += (o, e) =>
                {
                    wait.Dispose();
                    try
                    {
                        var shot = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                        bool ok;
                        using (Graphics g = Graphics.FromImage(shot))
                        {
                            IntPtr dc = g.GetHdc();
                            try { ok = PrintWindow(host.Handle, dc, 2 /*PW_RENDERFULLCONTENT*/); } finally { g.ReleaseHdc(dc); }
                        }
                        if (!ok || Blank(shot)) { shot.Dispose(); return; } // tried again on a later rebuild
                        lock (shots)
                        {
                            if (shots.ContainsKey(hwnd)) { shot.Dispose(); return; }
                            shots[hwnd] = shot; composed.Remove(hwnd);
                        }
                        Save(hwnd);
                        dock.RebuildSoon();
                    }
                    catch (Exception ex) { Program.Log(ex); }
                    finally { done(); }
                };
                wait.Start();
            }
            catch (Exception ex) { Program.Log(ex); done(); }
        }

        // 96 px dock tile: the snapshot fitted and rounded, the app icon at the bottom right. The app icon alone only
        // until a picture has been read.
        public static Bitmap Tile(IntPtr hwnd, Bitmap appIcon)
        {
            lock (shots)
            {
                Bitmap c; if (composed.TryGetValue(hwnd, out c)) return c;
                Bitmap shot; shots.TryGetValue(hwnd, out shot);
                if (shot == null && (shot = Load(hwnd)) != null) shots[hwnd] = shot;
                if (shot == null) { if (IsIconic(hwnd)) FromDwm(hwnd); return appIcon; }
                const int S = 96;
                c = new Bitmap(S, S, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(c))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    float sc = Math.Min((S - 8f) / shot.Width, (S - 8f) / shot.Height);
                    var r = new RectangleF((S - shot.Width * sc) / 2, (S - shot.Height * sc) / 2, shot.Width * sc, shot.Height * sc);
                    using (var path = new GraphicsPath())
                    {
                        float d = 12;
                        path.AddArc(r.Left, r.Top, d, d, 180, 90); path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90); path.CloseFigure();
                        g.SetClip(path); g.DrawImage(shot, r); g.ResetClip();
                    }
                    if (appIcon != null) g.DrawImage(appIcon, S - 40, S - 40, 38, 38);
                }
                composed[hwnd] = c;
                if (IsIconic(hwnd)) Save(hwnd);
                return c;
            }
        }

        public static void Prune()
        {
            Sweep();
            lock (shots)
                foreach (IntPtr h in new List<IntPtr>(shots.Keys))
                    if (!IsWindow(h))
                    {
                        shots[h].Dispose(); shots.Remove(h); composed.Remove(h); tried.Remove(h);
                        try { if (Directory.Exists(cache)) foreach (string f in Directory.GetFiles(cache, h.ToInt64() + "_*.png")) File.Delete(f); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    }
        }
        [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    }

    sealed partial class DockForm
    {
        // Makes sure the window's tile has its slot (dock grown, the other icons gliding aside) with its picture hidden,
        // and says where the slot's centre ends up on screen. Empty: there is no tile to fly to.
        internal Point ReserveTile(IntPtr hwnd)
        {
            if (!MinimizedDock.On || !ShowDockOn || !Visible || dragItem != null) return Point.Empty;
            MinimizedDock.Expect(hwnd);
            MinimizedDock.Hide(hwnd);
            Item tile = TileOf(hwnd);
            if (tile == null)
            {
                Item owner = items.Find(x => x.Kind == Kind.App && x.Handles.Contains(hwnd));
                var title = new System.Text.StringBuilder(256); Win32.GetWindowText(hwnd, title, title.Capacity);
                tile = new Item { Kind = Kind.Minimized, Section = 3, Target = "min|" + hwnd.ToInt64(), Handles = new System.Collections.Generic.List<IntPtr> { hwnd },
                    Label = title.Length > 0 ? title.ToString() : (owner != null ? owner.Label : "Window") };
                tile.Icon = MinimizedDock.Tile(hwnd, owner != null ? owner.Icon : null) ?? Logo();
                var list = new System.Collections.Generic.List<Item>(items); // a copy: the effect's thread reads the old one
                int at = list.FindLastIndex(x => x.Kind == Kind.Minimized) + 1;
                if (at == 0) { at = list.FindLastIndex(x => x.Kind == Kind.Trash); if (at < 0) at = list.Count; }
                list.Insert(at, tile);
                Reflow(list);
            }
            else Redraw();
            RectangleF r = tile.Rect;
            return new Point(Left + (int)(r.Left - (float)tile.Shift.Value + r.Width / 2), Top + (int)(r.Top + r.Height / 2));
        }

        Item TileOf(IntPtr hwnd) { return items.Find(x => x.Kind == Kind.Minimized && x.Handles.Contains(hwnd)); }

        // The effect has landed (or was stopped): the tile shows its picture; a restored window's tile goes.
        internal void SettleTile(IntPtr hwnd)
        {
            MinimizedDock.Unhide(hwnd);
            Item tile = TileOf(hwnd);
            if (tile == null) return;
            if (!NativeMethods.IsIconic(hwnd) && !MinimizedDock.Expected(hwnd))
            {
                MinimizedDock.Forget(hwnd);
                var list = new System.Collections.Generic.List<Item>(items);
                list.Remove(tile);
                Reflow(list);
                return;
            }
            Item owner = items.Find(x => x.Kind == Kind.App && x.Handles.Contains(hwnd));
            tile.Icon = MinimizedDock.Tile(hwnd, owner != null ? owner.Icon : null) ?? tile.Icon;
            Redraw();
        }

        internal void HideTile(IntPtr hwnd) { if (TileOf(hwnd) != null) { MinimizedDock.Hide(hwnd); Redraw(); } }

        // The items changed: lay them out again, the ones that stay gliding from where they were.
        void Reflow(System.Collections.Generic.List<Item> list)
        {
            var was = new System.Collections.Generic.Dictionary<Item, float>();
            foreach (Item it in items) was[it] = Left + it.Rect.Left;
            items = list;
            hoverIndex = -1;
            for (int i = 0; i < items.Count; i++) items[i].SepBefore = i > 0 && (items[i - 1].Section != items[i].Section || (items[i].Entry != null && items[i].Entry.SepBefore));
            FitCanvas();
            LayoutItems();
            bool slid = false;
            if (!Motion.Reduced)
                foreach (Item it in items)
                {
                    float x;
                    if (!was.TryGetValue(it, out x)) continue;
                    float d = x - (Left + it.Rect.Left);
                    if (Math.Abs(d) > 0.5f) { it.Shift.Value += d; slid = true; }
                }
            if (slid) { LayoutItems(); animTimer.Interval = 16; if (!animTimer.Enabled) animTimer.Start(); }
            Redraw();
        }
    }
}
