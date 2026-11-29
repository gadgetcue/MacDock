// macOS-style "fan" stack for the Downloads folder: the newest files fan out in an arc above the dock icon.
// A layered, per-pixel-alpha window (no glass panel, like the Dock's stacks); click an item to open it.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class DownloadsFan : Form
    {
        const int MaxItems = 10, IconSize = 60, Step = 66, LabelH = 22, WinW = 900, Margin = 16;
        // Grid: the newest GridMax items, GridRows rows of them on screen at a time (the wheel scrolls up to older ones),
        // under a header with the folder's name and "Open in Explorer".
        const int GridMax = 60, GridRows = 4, HeaderH = 34, GridMinW = 320;
        static int LimitFor(string style) { return style == "grid" ? GridMax : MaxItems; }

        sealed class FanItem
        {
            public string Path, Name; public bool IsDir;
            public Bitmap Icon; public Bitmap Thumb; public double Hot;
            public Rectangle Rect; // final icon rect (window coordinates)
            public double Angle; public string Label;   // label tilt in degrees (follows the arc, like the Dock)
        }

        readonly List<FanItem> items = new List<FanItem>();
        readonly Func<Point, bool> keepOpen;
        readonly Action closed;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Font font = Typography.Text(9.5f);
        DateTime born = DateTime.UtcNow;
        Surface surface;
        Point origin;      // dock icon centre in window coordinates
        int hover = -1;
        bool wasDown = true, dirty = true;
        volatile bool thumbsReady;
        DateTime leftSince = DateTime.MaxValue;

        public static bool IsDownloads(string target)
        {
            try
            {
                string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                return string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(target)).TrimEnd('\\'), dl.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // Items (with their shell icons) are cached per folder and re-read only when the folder changes, so reopening is instant.
        sealed class Loaded { public DateTime Stamp; public int Limit; public List<FanItem> List; public volatile bool ThumbsDone; }
        static readonly Dictionary<string, Loaded> cache = new Dictionary<string, Loaded>(StringComparer.OrdinalIgnoreCase);
        volatile List<FanItem> arrived;
        volatile bool loading;
        const int Cols = 5, CellW = 104, GPad = 14;
        int CellH { get { return IconSize + 34; } }
        int StepFor { get { return style == "list" ? 64 : Step; } }

        string folder; Loaded cur; int thumbTick, retryTick;
        static readonly HashSet<string> inflight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A cached list is good while the folder is unchanged and it holds at least `limit` items (a fan's ten are not enough for a grid).
        static Loaded Cached(string folder, int limit)
        {
            DateTime stamp = DateTime.MinValue;
            try { stamp = Directory.GetLastWriteTimeUtc(folder); } catch { }
            Loaded hit;
            lock (cache) cache.TryGetValue(folder, out hit);
            return hit != null && hit.Stamp == stamp && hit.Limit >= limit ? hit : null;
        }

        // Reads the folder's newest items and their icons on a background thread. Called early (when the cursor nears a
        // folder icon, and at startup) so the fan usually has everything ready the moment it opens.
        public static void Prefetch(string folder)
        {
            int limit = LimitFor(GetStyle());
            if (Cached(folder, limit) != null) return;
            lock (inflight) { if (!inflight.Add(folder)) return; }
            var loader = new Thread(() =>
            {
                try
                {
                    DateTime stamp = DateTime.MinValue;
                    try { stamp = Directory.GetLastWriteTimeUtc(folder); } catch { }
                    var list = new List<FanItem>();
                    try
                    {
                        foreach (FileSystemInfo f in new DirectoryInfo(folder).EnumerateFileSystemInfos()
                            .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                            .Where(f => { string e = f.Extension.ToLowerInvariant(); return e != ".crdownload" && e != ".tmp" && e != ".part" && e != ".partial"; })
                            .OrderByDescending(f => f.CreationTimeUtc > f.LastWriteTimeUtc ? f.CreationTimeUtc : f.LastWriteTimeUtc)
                            .Take(limit))
                            list.Add(new FanItem { Path = f.FullName, Name = f.Name, IsDir = f is DirectoryInfo });
                    }
                    catch { }
                    // The newest ten get their icons before the list is published, so a fan (and a grid's bottom rows) opens complete;
                    // the rest of a grid fill in while it is already up, then the thumbnails, newest first.
                    for (int k = 0; k < list.Count && k < MaxItems; k++) list[k].Icon = IconFor(list[k]);
                    var ld = new Loaded { Stamp = stamp, Limit = limit, List = list };
                    lock (cache) cache[folder] = ld;
                    for (int k = MaxItems; k < list.Count; k++) list[k].Icon = IconFor(list[k]);
                    foreach (FanItem it in list.Where(x => !x.IsDir).ToList())
                    { try { it.Thumb = MakeThumb(it.Path); } catch { } }
                    ld.ThumbsDone = true;
                }
                finally { lock (inflight) inflight.Remove(folder); }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            loader.SetApartmentState(ApartmentState.STA); // shell thumbnail providers (video frames) need an STA thread
            loader.Start();
        }

        public DownloadsFan(string folder, Point anchorTopCenter, Func<Point, bool> keepOpen, Action closed)
        {
            t0 = clk.ElapsedTicks; this.keepOpen = keepOpen; this.closed = closed;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
            style = GetStyle();
            labelsLeft = true;

            // The window is sized for a full stack up front, so it can appear before any file has been read.
            int height = style == "grid" ? GridRows * CellH + GPad * 2 + HeaderH + 12 : MaxItems * StepFor + IconSize + 40;
            Rectangle area = Screen.FromPoint(anchorTopCenter).WorkingArea;
            int left = Math.Max(area.Left, Math.Min(anchorTopCenter.X - 580, area.Right - WinW));
            int top = Math.Max(area.Top, anchorTopCenter.Y - height);
            Bounds = new Rectangle(left, top, WinW, anchorTopCenter.Y - top);
            height = Bounds.Height;
            origin = new Point(anchorTopCenter.X - left, height);

            this.folder = folder;
            if (style == "grid") title = DisplayName(folder);
            Loaded hit = Cached(folder, LimitFor(style));
            if (hit != null) { cur = hit; items.AddRange(hit.List.Take(LimitFor(style))); Layout(); }
            else { loading = true; Prefetch(folder); }

            Log("ctor done " + ((clk.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0") + "ms cached=" + (hit != null));
        }

        // Places the icons: the Dock's curved fan, a straight list, or a grid panel.
        void Layout()
        {
            int n = Math.Max(1, items.Count), height = Height;
            bool grid = style == "grid";
            int step = StepFor, rowsN = (n + Cols - 1) / Cols;
            int pw = Math.Min(Cols, n) * CellW + GPad * 2;
            panel = new Rectangle(Math.Max(6, Math.Min(WinW - pw - 6, origin.X - pw / 2)), height - rowsN * CellH - GPad * 2 - 6, pw, rowsN * CellH + GPad * 2);
            int inset = 0;
            if (grid)
            {
                // At most GridRows rows (fewer on a short screen) under the header; older rows scroll into view from above.
                int rowsVis = Math.Max(1, Math.Min(rowsN, Math.Min(GridRows, (height - GPad * 2 - HeaderH - 6) / CellH)));
                inset = (Math.Max(pw, GridMinW) - pw) / 2; // a short row sits centred under the header
                pw = Math.Max(pw, GridMinW);
                int ph = rowsVis * CellH + GPad * 2 + HeaderH;
                panel = new Rectangle(Math.Max(6, Math.Min(WinW - pw - 6, origin.X - pw / 2)), height - ph - 6, pw, ph);
                viewport = new Rectangle(panel.Left, panel.Top + HeaderH, panel.Width, panel.Height - HeaderH);
                maxScroll = (rowsN - rowsVis) * CellH;
                scroll = scrollTo = 0;
            }
            for (int i = 0; i < items.Count; i++)
            {
                items[i].Hot = 0;
                if (grid)
                {
                    int r = i / Cols, c = i % Cols;
                    int cx = panel.Left + GPad + inset + c * CellW + CellW / 2;
                    int ty = panel.Bottom - GPad - (r + 1) * CellH;
                    items[i].Rect = new Rectangle(cx - IconSize / 2, ty + 2, IconSize, IconSize);
                }
                else
                {
                    // Newest (index 0) sits lowest, closest to the dock; the stack bends to the right.
                    double curve = style == "list" ? 0 : 2.5;
                    int cx = origin.X + (int)(Math.Pow(i, 1.6) * curve);
                    cx = Math.Max(IconSize / 2 + 4, Math.Min(WinW - IconSize / 2 - 4, cx));
                    int cy = height - IconSize / 2 - 6 - i * step;
                    items[i].Rect = new Rectangle(cx - IconSize / 2, cy - IconSize / 2, IconSize, IconSize);
                    // Labels lean along the arc: flat near the dock, tilting up toward the top (about 17 degrees at the 10th item).
                    double dx = style == "list" ? 0 : 1.6 * curve * Math.Pow(Math.Max(i, 0.01), 0.6);
                    items[i].Angle = style == "list" ? 0 : Math.Min(18.0, 1.0 + 1.9 * i);
                    items[i].Label = FitName(items[i].Name, (items[i].Rect.Left - 14 - 10) / Math.Cos(items[i].Angle * Math.PI / 180) - 16 - 6);
                }
            }
            moreRect = Rectangle.Empty;
            if (grid && items.Count > 0)
            {
                // "Open in Explorer" on the right of the grid's header.
                int mw = TextRenderer.MeasureText("Open in Explorer", font, new Size(int.MaxValue, 100), TextFormatFlags.NoPadding).Width + 24;
                moreRect = new Rectangle(panel.Right - GPad - mw + 8, panel.Top + (HeaderH - LabelH) / 2 + 2, mw, LabelH);
            }
            else if (!grid && items.Count > 0)
            {
                // "Open in Explorer" button on the next slot above the stack (the Dock's "More in Finder" arrow circle).
                int i = items.Count;
                double curve = style == "list" ? 0 : 2.5;
                int cx = Math.Max(IconSize / 2 + 4, Math.Min(WinW - IconSize / 2 - 4, origin.X + (int)(Math.Pow(i, 1.6) * curve)));
                int cy = height - IconSize / 2 - 6 - i * step;
                if (cy >= 26) moreRect = new Rectangle(cx - 22, cy - 22, 44, 44);
            }
        }
        Rectangle moreRect; bool moreHot, pressMore; double moreGrow; // 0..1 hover growth of the arrow button, eased like the file icons

        bool labelsLeft;
        string style;
        Rectangle panel;
        Rectangle viewport;        // grid: the rows below the header; items are clipped to it
        double scroll, scrollTo;   // grid: px the rows are moved down to bring older (higher) rows into view, eased toward scrollTo
        int maxScroll;
        string title;              // grid header: the folder's display name

        static readonly Dictionary<string, string> titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The folder's name as Explorer shows it ("Downloads", or its localized name), for the grid's header.
        static string DisplayName(string folder)
        {
            lock (titles) { string t; if (titles.TryGetValue(folder, out t)) return t; }
            string name = null;
            try
            {
                var info = new NativeMethods.SHFILEINFO();
                if (NativeMethods.SHGetFileInfo(folder, 0, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf(info), 0x200 /*SHGFI_DISPLAYNAME*/) != IntPtr.Zero) name = info.szDisplayName;
            }
            catch { }
            if (string.IsNullOrEmpty(name)) name = Path.GetFileName(folder.TrimEnd('\\'));
            lock (titles) titles[folder] = name;
            return name;
        }

        // Grid: the wheel scrolls up to older downloads, one row per notch. The window never takes focus; the wheel reaches it
        // through Windows' "scroll inactive windows when hovering", which sends it to the window under the pointer.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x020A /*WM_MOUSEWHEEL*/ && style == "grid")
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (maxScroll > 0) { scrollTo = Math.Max(0, Math.Min(maxScroll, scrollTo + delta * CellH / 120.0)); dirty = true; }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        readonly Font titleFont = Typography.Text(10.5f, Weight.Semibold);

        // Grid header: the folder's name and "Open in Explorer" over a hairline; and a thin scroll bar when there are more rows than fit.
        void DrawGridChrome(Graphics g, int a)
        {
            var near = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            var mid = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            string t = Typography.Safe(title ?? "");
            var tr = new RectangleF(panel.Left + GPad + 4, panel.Top + 2, Math.Max(10, moreRect.Left - panel.Left - GPad - 12), HeaderH - 2);
            using (var tb = new SolidBrush(Color.FromArgb(a, 250, 250, 252))) g.DrawString(t, Typography.FontFor(titleFont, t), tb, tr, near);
            if (moreHot)
                using (GraphicsPath gp = Layered.RoundedRect(moreRect, LabelH / 2f))
                using (var hb = new SolidBrush(Color.FromArgb(a * 150 / 255, 10, 110, 230))) g.FillPath(hb, gp);
            using (var lb = new SolidBrush(moreHot ? Color.FromArgb(a, 255, 255, 255) : Color.FromArgb(a, 110, 175, 255)))
                g.DrawString("Open in Explorer", font, lb, moreRect, mid);
            using (var hl = new Pen(Color.FromArgb(a * 40 / 255, 255, 255, 255)))
                g.DrawLine(hl, panel.Left + 12, panel.Top + HeaderH - 1, panel.Right - 12, panel.Top + HeaderH - 1);
            if (maxScroll > 0)
            {
                float track = viewport.Height - 2 * GPad, bar = Math.Max(24f, track * viewport.Height / (viewport.Height + maxScroll));
                float y = viewport.Top + GPad + (track - bar) * (float)(1 - scroll / maxScroll); // the newest rows are at the bottom, and so is the bar at first
                using (GraphicsPath sb = Layered.RoundedRect(new RectangleF(panel.Right - 8, y, 4, bar), 2))
                using (var b = new SolidBrush(Color.FromArgb(a * 80 / 255, 255, 255, 255))) g.FillPath(b, sb);
            }
        }

        // Where item i sits now: its laid-out rect, moved by the grid's scroll.
        Rectangle Placed(int i)
        {
            Rectangle r = items[i].Rect;
            if (style == "grid") r.Offset(0, (int)Math.Round(scroll));
            return r;
        }

        static string StyleFile { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fanstyle.txt"); } }
        public static string GetStyle()
        {
            try { string s = File.ReadAllText(StyleFile).Trim().ToLowerInvariant(); if (s == "grid" || s == "list") return s; } catch { }
            return "fan";
        }
        public static void SetStyle(string s) { try { File.WriteAllText(StyleFile, s); } catch { } }

        // Never blank: the shell icon, then the shell's image factory, then the generic icon for the file type (or folder), then a lettered tile.
        static Bitmap IconFor(FanItem it)
        {
            Bitmap b = null;
            try { b = DockForm.LoadShellIcon(it.Path, 0, 0); } catch { }
            if (b != null && !ShellIcons.IsBlank(b)) return UncornerIcon(b);
            Program.Log("FAN icon fallback: " + it.Path + (b == null ? " (null)" : " (blank)"));
            try { Bitmap f = ShellIcons.Load(it.Path, 96); if (f != null && !ShellIcons.IsBlank(f)) return f; } catch { }
            try
            {
                // By type only (the file itself may be unreadable, offline or a broken shortcut): .zip, .exe, folder...
                string key = it.IsDir ? "folder" : (Path.GetExtension(it.Path).Length > 0 ? Path.GetExtension(it.Path) : "file");
                Bitmap g = DockForm.LoadShellIcon(key, 0x10 /*SHGFI_USEFILEATTRIBUTES*/, it.IsDir ? 0x10u : 0x80u);
                if (g != null && !ShellIcons.IsBlank(g)) return g;
            }
            catch { }
            return ShellIcons.Generic(it.Name, 96);
        }

        // A file without a big icon (old installers ship 32/48 px ones only) comes back from the jumbo image list as that small icon in
        // the top-left corner of an empty square, and drew as a speck. Cut the icon out at its own standard size, so it fills the item
        // like the others. (The shell's image factory scales it up too, but draws a grey frame around it.)
        static Bitmap UncornerIcon(Bitmap b)
        {
            try
            {
                int maxX = -1, maxY = -1;
                var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int stride = Math.Abs(d.Stride);
                    var buf = new byte[stride * b.Height];
                    System.Runtime.InteropServices.Marshal.Copy(d.Scan0, buf, 0, buf.Length);
                    for (int y = 0; y < b.Height; y++)
                        for (int x = 0; x < b.Width; x++)
                            if (buf[y * stride + x * 4 + 3] > 8) { if (x > maxX) maxX = x; if (y > maxY) maxY = y; }
                }
                finally { b.UnlockBits(d); }
                int used = Math.Max(maxX, maxY) + 1;
                if (maxX < 0 || used > b.Width * 0.55 || b.Width != b.Height) return b; // a full-size icon: leave it
                int side = new[] { 16, 20, 24, 32, 40, 48, 64, 72, 96, 128 }.FirstOrDefault(s => s >= used);
                if (side == 0 || side > b.Width) side = used;
                Bitmap c = b.Clone(new Rectangle(0, 0, side, side), b.PixelFormat);
                b.Dispose();
                return c;
            }
            catch { return b; }
        }

        static bool IsImage(string p)
        {
            string e = Path.GetExtension(p).ToLowerInvariant();
            return e == ".png" || e == ".jpg" || e == ".jpeg" || e == ".bmp" || e == ".gif"
                || e == ".mp4" || e == ".mov" || e == ".mkv" || e == ".avi" || e == ".webm" || e == ".wmv" || e == ".m4v"; // videos: the shell gives a frame
        }

        static bool IsVideo(string p)
        {
            string e = Path.GetExtension(p).ToLowerInvariant();
            return e == ".mp4" || e == ".mov" || e == ".mkv" || e == ".avi" || e == ".webm" || e == ".wmv" || e == ".m4v";
        }

        // Windows pads thumbnails to a square with transparent bars; trim them so the picture keeps its real aspect ratio.
        static Bitmap TrimPadding(Bitmap t)
        {
            int minX = t.Width, minY = t.Height, maxX = -1, maxY = -1;
            for (int y = 0; y < t.Height; y++)
                for (int x = 0; x < t.Width; x++)
                    if (t.GetPixel(x, y).A > 12) { if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y; }
            if (maxX < 0 || (minX == 0 && minY == 0 && maxX == t.Width - 1 && maxY == t.Height - 1)) return null;
            return t.Clone(new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1), t.PixelFormat);
        }

        // Scales a thumbnail down to the icon square, keeping its shape.
        static Bitmap FitThumb(Bitmap t)
        {
            double sc = Math.Min((double)IconSize / t.Width, (double)IconSize / t.Height);
            int w = Math.Max(1, (int)(t.Width * sc)), h = Math.Max(1, (int)(t.Height * sc));
            var o = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(o)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(t, 0, 0, w, h); }
            return o;
        }

        // Everything that is not a plain image or video (PDF, PSD/AI, HEIC/WebP, Office files...): the preview Explorer shows for it,
        // when Windows has a thumbnail provider for the type. Thumbnail-only, so a type without one keeps its icon instead of getting
        // the icon framed like a picture, and no GDI+ fallback (it can't decode these, and reading whole files to try is slow).
        static Bitmap MakeDocThumb(string path)
        {
            string e = Path.GetExtension(path).ToLowerInvariant();
            if (e == ".lnk" || e == ".url" || e == ".website") return null; // shortcuts keep their own icon
            using (Bitmap t0 = ShellIcons.LoadThumbOnly(path, IconSize))
            {
                if (t0 == null || ShellIcons.IsBlank(t0)) return null;
                Bitmap trimmed = null;
                try { trimmed = TrimPadding(t0); } catch { } // the shell pads a page to a square: keep the page's own shape
                try { return FitThumb(trimmed ?? t0); }
                finally { if (trimmed != null) trimmed.Dispose(); }
            }
        }

        static Bitmap MakeThumb(string path)
        {
            if (!IsImage(path)) return MakeDocThumb(path);
            // The shell's cached thumbnail decodes outside GDI+. Decoding big images with GDI+ on this background thread held GDI+'s
            // process-wide lock for seconds and froze every dock paint (the "folder click hangs" stall).
            try
            {
                using (Bitmap t0 = ShellIcons.LoadThumb(path, IconSize))
                {
                    Bitmap trimmed = null;
                    try
                    {
                        if (t0 != null)
                        {
                            Size? real = MediaSize.Probe(path); // true shape from the file header
                            trimmed = real.HasValue ? MediaSize.CropToAspect(t0, real.Value) : null;
                            if (trimmed == null) trimmed = TrimPadding(t0); // unknown format: trim transparent padding instead
                        }
                    }
                    catch { }
                    Bitmap t = trimmed ?? t0;
                    try { if (t != null) return FitThumb(t); }
                    finally { if (trimmed != null) trimmed.Dispose(); }
                }
            }
            catch { }
            if (IsVideo(path)) return null; // no shell frame: keep the file icon (GDI+ can't decode video)
            if (new FileInfo(path).Length > 3 * 1024 * 1024) return null;
            // Read the bytes first: GDI+ holds a process-wide lock while it pulls from a stream, so a slow or cloud-backed file read inside
            // Image.FromStream froze every dock paint (and the dock) until the read ended.
            byte[] raw; using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { raw = new byte[(int)Math.Min(fs.Length, 3L * 1024 * 1024)]; int got = 0, n; while (got < raw.Length && (n = fs.Read(raw, got, raw.Length - got)) > 0) got += n; if (got < raw.Length) Array.Resize(ref raw, got); }
            using (var ms = new MemoryStream(raw))
            using (Image img = Image.FromStream(ms, false, false))
            {
                double s = Math.Min((double)IconSize / img.Width, (double)IconSize / img.Height);
                int w = Math.Max(1, (int)(img.Width * s)), h = Math.Max(1, (int)(img.Height * s));
                var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, 0, 0, w, h);
                }
                return bmp;
            }
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        // Startup warm-up: build one fan off screen (window handle, JIT, first GDI+ draw) so the first real folder click opens instantly.
        public static void Warm(string folder)
        {
            try
            {
                var f = new DownloadsFan(folder, new Point(-30000, -30000), p => false, () => { });
                IntPtr h = f.Handle; f.Draw(); f.Dispose();
            }
            catch { }
        }

        static List<string> benchFrames;
        // `MacDock.exe --fan-bench <folder>`: opens the fan on its own for 5 s and writes frame timings to scratch\fanbench.txt.
        public static int Bench(string folder)
        {
            Application.EnableVisualStyles(); benchFrames = new List<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Prefetch(folder); int lim = LimitFor(GetStyle()); for (int w = 0; w < 60 && Cached(folder, lim) == null; w++) Thread.Sleep(50); sw.Restart();
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            var f = new DownloadsFan(folder, new Point(wa.Left + wa.Width / 2, wa.Bottom - 10), p => true, () => { });
            f.Pinned = true;
            long maxGap = 0, lastTick = 0; var gapClock = System.Diagnostics.Stopwatch.StartNew();
            var probe = new System.Windows.Forms.Timer { Interval = 15 };
            probe.Tick += (s, e) => { long now = gapClock.ElapsedMilliseconds; if (lastTick > 0) maxGap = Math.Max(maxGap, now - lastTick); lastTick = now; };
            var end = new System.Windows.Forms.Timer { Interval = 5000 };
            end.Tick += (s, e) =>
            {
                end.Stop(); probe.Stop();
                string r = "items=" + f.items.Count + " frames=" + f.drawN + " avg=" + (f.drawN > 0 ? f.drawSum / f.drawN : 0).ToString("0.0") + "ms max=" + f.drawMax.ToString("0.0") + "ms uiMaxGap=" + maxGap + "ms total=" + sw.ElapsedMilliseconds + "ms";
                try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch", "fanbench.txt"), r + Environment.NewLine + string.Join(Environment.NewLine, benchFrames.Take(60))); } catch { }
                if (!f.IsDisposed) f.Close(); // Esc or a drag may have closed it already
                Application.ExitThread();
            };
            f.Show(); probe.Start(); end.Start();
            Application.Run();
            return 0;
        }

        public new void Show()
        {
            Log("Show after ctor " + ((clk.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0") + "ms");
            born = DateTime.UtcNow; // restart the clock: building a big folder (Downloads) can take longer than the animation itself
            base.Show();
            Draw();
            born = DateTime.UtcNow; // start the fan-out from the first frame actually on screen (window creation used to eat most of the 240 ms animation)
            if (vsync == null) { vsync = new VsyncDriver(this, Poll); vsync.Wake(); } // one step per display refresh, steady frame pacing
        }

        // 0..1 progress of item i's fan-out (staggered), with a little overshoot.
        // 0..1 how far open the fan is (drives the dock tile's fade and scale, so both move together).
        public double Presence
        {
            get
            {
                if (closeStart != DateTime.MinValue) return Math.Max(0, Math.Min(1, Progress(0)));
                double t = Math.Max(0, Math.Min(1, (DateTime.UtcNow - born).TotalMilliseconds / 240.0));
                return t * t * (3 - 2 * t);
            }
        }

        double Progress(int i)
        {
            if (closeStart != DateTime.MinValue)
            {
                double cu = Math.Max(0, Math.Min(1, (DateTime.UtcNow - closeStart).TotalMilliseconds / 110.0));
                return 1 - cu * cu * (3 - 2 * cu); // folds back into the dock icon
            }
            double t = ((DateTime.UtcNow - born).TotalMilliseconds - i * 6) / 240.0;
            t = Math.Max(0, Math.Min(1, t));
            double cu3 = 1 - t;
            return 1 - cu3 * cu3 * cu3; // easeOutCubic: fast launch from the folder, soft landing, no bounce (as in the recording)
        }

        bool Animating { get { if (closeStart != DateTime.MinValue) return true; return (DateTime.UtcNow - born).TotalMilliseconds < items.Count * 6 + 260; } }

        RectangleF CurrentRect(int i)
        {
            double p = Progress(i);
            Rectangle r = Placed(i);
            double ox = origin.X - IconSize / 2.0, oy = origin.Y - IconSize / 2.0;
            // Like the Dock: icons grow out of the dock icon while sliding up the arc.
            double sc = 0.35 + 0.65 * Math.Max(0, Math.Min(1, p));
            float sz = (float)(IconSize * sc);
            double cx = ox + (r.Left - ox) * p + IconSize / 2.0, cy = oy + (r.Top - oy) * p + IconSize / 2.0;
            return new RectangleF((float)(cx - sz / 2.0), (float)(cy - sz / 2.0), sz, sz);
        }

        VsyncDriver vsync;


        void Poll()
        {
            Program.Mark = "fan-poll"; if (IsDisposed) return;
            if (closeStart != DateTime.MinValue)
            {
                if ((DateTime.UtcNow - closeStart).TotalMilliseconds >= 120) { closeDone = true; Close(); return; }
                Draw(); return;
            }
            if (menuOpen || dragging) return;
            NativeMethods.POINT p; NativeMethods.GetCursorPos(out p);
            Point sp = new Point(p.X, p.Y), c = new Point(p.X - Left, p.Y - Top);
            if (scroll != scrollTo) { double sd = scrollTo - scroll; scroll = Math.Abs(sd) < 0.5 ? scrollTo : scroll + sd * 0.35; dirty = true; }

            int idx = -1;
            if (!Animating && (style != "grid" || viewport.Contains(c))) // grid rows scrolled out of view can't be hovered
                for (int i = 0; i < items.Count; i++)
                    if (HitRect(i).Contains(c)) { idx = i; break; }
            if (idx != hover) { hover = idx; dirty = true; }
            bool mh = !Animating && !moreRect.IsEmpty && moreRect.Contains(c);
            if (mh != moreHot) { moreHot = mh; dirty = true; }
            for (int k = 0; k < items.Count; k++) { double tgt = k == hover ? 1 : 0, d = tgt - items[k].Hot; if (Math.Abs(d) > 0.01) { items[k].Hot += d * 0.3; dirty = true; } else items[k].Hot = tgt; }
            { double mt = moreHot ? 1 : 0, md = mt - moreGrow; if (Math.Abs(md) > 0.01) { moreGrow += md * 0.3; dirty = true; } else moreGrow = mt; }

            bool near = keepOpen(sp) || idx >= 0 || moreHot || Animating;
            if (!near && items.Any((it) => Rectangle.Inflate(HitRect(items.IndexOf(it)), 6, 6).Contains(c))) near = true;
            if (!near && style == "grid" && panel.Contains(c)) near = true; // the header and the gaps between cells are part of the grid
            if (!near && !Pinned)
            {
                if (leftSince == DateTime.MaxValue) leftSince = DateTime.UtcNow;
                if ((DateTime.UtcNow - leftSince).TotalMilliseconds > 250) { Close(); return; }
            }
            else leftSince = DateTime.MaxValue;

            bool rdown = (Win32.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (rdown && !wasRDown && idx >= 0) { wasRDown = true; ShowItemMenu(items[idx], sp); return; }
            wasRDown = rdown;
            bool down = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (down && !wasDown)
            {
                if (idx >= 0) { pressIdx = idx; pressPt = sp; }
                else if (moreHot) { pressMore = true; pressIdx = -1; }
                // A click anywhere else closes the stack, also one opened by a click (as on macOS). The dock's column is left to the
                // dock, where a click on this folder folds it; a click on the grid's own panel keeps it.
                else { pressIdx = -1; if (!keepOpen(sp) && !(style == "grid" && panel.Contains(c))) { Close(); return; } }
            }
            else if (down && pressIdx >= 0 && (Math.Abs(sp.X - pressPt.X) > 6 || Math.Abs(sp.Y - pressPt.Y) > 6))
            {
                // Dragging an item out: drop it on the Recycle Bin icon, Explorer, the desktop...
                string path = items[pressIdx].Path;
                pressIdx = -1; dragging = true;
                // Out of the way as soon as the drag starts (as on macOS), so the file can also be dropped on whatever the stack covered.
                try { Hide(); } catch { }
                try { DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Move | DragDropEffects.Copy | DragDropEffects.Link); } catch { }
                dragging = false;
                Close();
                return;
            }
            else if (!down && wasDown && pressMore)
            {
                pressMore = false;
                if (moreHot) { Close(); Open(folder); return; }
            }
            else if (!down && wasDown && pressIdx >= 0)
            {
                int pi = pressIdx; pressIdx = -1;
                if (pi == idx) { string path = items[pi].Path; Close(); Open(path); return; }
            }
            wasDown = down;
            if ((Win32.GetAsyncKeyState(0x1B) & 0x8000) != 0) { Close(); return; } // Esc closes it however it was opened

            if (loading)
            {
                Loaded ld = Cached(folder, LimitFor(style));
                if (ld != null) { cur = ld; arrived = ld.List; }
                else if (++retryTick % 30 == 0) Prefetch(folder); // a fan's ten loading meanwhile are too few for a grid: ask again once that is done
            }
            var got = arrived;
            if (got != null) { Log("items arrived +" + ((clk.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0") + "ms"); arrived = null; if (cur == null) cur = Cached(folder, LimitFor(style)); items.AddRange(got.Take(LimitFor(style))); Layout(); loading = false; born = DateTime.UtcNow; hover = -1; dirty = true; }
            if (cur != null && !cur.ThumbsDone && (++thumbTick % 6) == 0) dirty = true; // thumbnails are still arriving
            if (dirty || Animating) Draw();
        }

        // Icon plus its label pill.
        Rectangle HitRect(int i)
        {
            Rectangle r = Placed(i);
            if (style == "grid") return new Rectangle(r.Left - 22, r.Top - 4, r.Width + 44, r.Height + 28);
            int lw = LabelWidth(items[i]);
            return labelsLeft ? Rectangle.Union(r, new Rectangle(r.Left - lw - 12, r.Top + (r.Height - LabelH) / 2, lw + 12, LabelH))
                              : Rectangle.Union(r, new Rectangle(r.Right, r.Top + (r.Height - LabelH) / 2, lw + 12, LabelH));
        }

        // In the reference each label sits a little above its item's centre, more so up the arc (about 2 px at the bottom to 18 px at the top for a 58 px item).
        int LabelLift(int i) { return style != "fan" ? 0 : (int)Math.Round(IconSize * (i <= 5 ? 0.0073 * i * i : 0.18 + 0.045 * (i - 5))); }

        string FitName(string name, double maxW)
        {
            if (TextRenderer.MeasureText(name, font, new Size(int.MaxValue, 100), TextFormatFlags.NoPadding).Width <= maxW) return name;
            int n = name.Length;
            while (n > 1 && TextRenderer.MeasureText(name.Substring(0, n) + "…", font, new Size(int.MaxValue, 100), TextFormatFlags.NoPadding).Width > maxW) n--;
            return name.Substring(0, n).TrimEnd() + "…";
        }

        string Display(FanItem it)
        {
            return it.Label ?? it.Name;
        }

        int LabelWidth(FanItem it)
        {
            return TextRenderer.MeasureText(Display(it), font).Width + 16;
        }

        DateTime closeStart = DateTime.MinValue; bool closeDone;
        public bool Pinned; // opened by a click: stays until the arrow tile (or the folder) is clicked
        bool wasRDown = true, menuOpen, dragging;
        int pressIdx = -1;
        Point pressPt;

        void ShowItemMenu(FanItem it, Point at)
        {
            string path = it.Path;
            bool isDir = it.IsDir;
            menuOpen = true;
            var list = new List<MenuEntry>
            {
                MenuEntry.Item(it.Name.Length > 28 ? it.Name.Substring(0, 25) + "..." : it.Name, null, null), // header
                MenuEntry.Sep(),
                MenuEntry.Item("Open", null, () => Open(path)),
                MenuEntry.Item("Show in Folder", null, () => { ThreadPool.QueueUserWorkItem(_ => { try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { } }); }),
                MenuEntry.Item("Copy Path", null, () => { try { Clipboard.SetText(path); } catch { } }),
                MenuEntry.Sep(),
                isDir ? MenuEntry.Item("Copy Name", null, () => { try { Clipboard.SetText(it.Name); } catch { } }) : MenuEntry.Item("Send with LocalSend", null, () => LocalSendPopup.Open(new[] { path })),
                MenuEntry.Item("Move to Recycle Bin", null, () =>
                {
                    try
                    {
                        if (isDir) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    catch { }
                })
            };
            // Same frosted popup as the dock's own menu; it is shown after the fan, so it stacks above it.
            MenuPopup menu = null;
            menu = new MenuPopup(list, at, 0, () => { menuOpen = false; if (!IsDisposed && !Pinned) BeginInvoke((Action)(() => Close())); });
            menu.launchpadGlass = true;
            Rectangle area = Screen.FromPoint(at).Bounds;
            menu.Top = Math.Max(area.Top + 4, at.Y - menu.Height - 8);
            menu.Show();
            // Force the menu above the fan inside the topmost band.
            Action raise = () => { try { if (!menu.IsDisposed && menu.IsHandleCreated) SetWindowPos(menu.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); } catch { } };
            raise();
            BeginInvoke(raise);
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        static void Open(string path)
        {
            // ShellExecute can block for ~1s (Explorer handshake); never run it on the UI thread or the fan's close animation and the dock freeze.
            var t = new Thread(() => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { } }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        static readonly System.Diagnostics.Stopwatch clk = System.Diagnostics.Stopwatch.StartNew();
        long t0, drawN; double drawSum, drawMax;
        static readonly bool Dbg = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fan.debug"));
        static void Log(string s) { if (!Dbg) return; try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fan.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine); } catch { } }
        void Draw()
        { Program.Mark = "fan-draw";
            if (!IsHandleCreated) return;
            dirty = false; long dt0 = clk.ElapsedTicks;
            if (surface == null) surface = new Surface(Width, Height);
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = Animating ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBicubic; // cheaper filtering while moving keeps every frame under the refresh interval
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center, Trimming = StringTrimming.None, FormatFlags = StringFormatFlags.NoWrap };
                if (style == "grid" && items.Count > 0)
                {
                    double pp = Math.Max(0, Math.Min(1, Progress(0)));
                    int pa = (int)(235 * Math.Min(1, pp * 2));
                    // The panel grows out of the dock icon.
                    float k = (float)(0.2 + 0.8 * Math.Min(1, pp));
                    var pr2 = new RectangleF(origin.X + (panel.Left - origin.X) * k, panel.Bottom - panel.Height * k, panel.Width * k, panel.Height * k);
                    using (GraphicsPath gp = Layered.RoundedRect(pr2, 18))
                    {
                        using (var b = new SolidBrush(Color.FromArgb(pa * 250 / 255, 28, 28, 34))) g.FillPath(b, gp);
                        using (var pen = new Pen(Color.FromArgb(pa / 3, 255, 255, 255))) g.DrawPath(pen, gp);
                    }
                    if (pp > 0.6) DrawGridChrome(g, (int)(255 * Math.Min(1, (pp - 0.6) / 0.4)));
                }
                if (style == "grid") g.SetClip(viewport); // rows scrolled past the header or the panel's bottom are cut off there
                for (int n = items.Count - 1; n >= 0; n--) // far ones first so near ones overlap them; hovered one is drawn last (on top)
                {
                    int i = n;
                    if (hover >= 0 && hover < items.Count)
                    {
                        if (n == 0) i = hover;
                        else if (n <= hover) i = n - 1;
                    }
                    FanItem it = items[i];
                    if (style == "grid" && !viewport.IntersectsWith(HitRect(i))) continue; // a row scrolled out of view
                    double pr = Math.Max(0, Math.Min(1, Progress(i)));
                    RectangleF rf = CurrentRect(i);
                    bool hot = i == hover;
                    float pop = 1f; { float gI = (float)(IconSize * 0.34 * it.Hot); pop = (rf.Width + 2 * gI) / Math.Max(1f, rf.Width); rf.Inflate(gI, gI); }
                    Rectangle r = Rectangle.Round(rf);
                    int alpha = (int)(255 * Math.Min(1, pr * 1.6));

                    Bitmap img = it.Thumb ?? it.Icon;
                    if (img != null)
                    {
                        RectangleF dst = rf;
                        if (it.Thumb != null) { float tw = it.Thumb.Width * pop, th = it.Thumb.Height * pop; dst = new RectangleF(rf.Left + (rf.Width - tw) / 2f, rf.Top + (rf.Height - th) / 2f, tw, th); } // picture thumbnails pop on hover like the icons
                        var rotSaved = g.Save();
                        double rot = style == "fan" ? it.Angle * 0.6 : 0; // thumbnails lean a few degrees like the Dock's, following the arc
                        if (rot != 0) { g.TranslateTransform(dst.Left + dst.Width / 2f, dst.Top + dst.Height / 2f); g.RotateTransform((float)rot); g.TranslateTransform(-(dst.Left + dst.Width / 2f), -(dst.Top + dst.Height / 2f)); }
                        using (var ia = new System.Drawing.Imaging.ImageAttributes())
                        {
                            var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = alpha / 255f };
                            ia.SetColorMatrix(cm);
                            if (it.Thumb != null)
                            {
                                float rad = Math.Max(3f, 0.1f * Math.Max(dst.Width, dst.Height));
                                using (GraphicsPath tp = Layered.RoundedRect(new RectangleF(dst.Left, dst.Top, dst.Width, dst.Height), rad))
                                using (GraphicsPath sp2 = Layered.RoundedRect(new RectangleF(dst.Left + 1, dst.Top + 3, dst.Width, dst.Height), rad))
                                using (var sh = new SolidBrush(Color.FromArgb(alpha / 4, 0, 0, 0)))
                                using (var pen = new Pen(Color.FromArgb(alpha / 3, 255, 255, 255)))
                                using (var tbr = new TextureBrush(img, new Rectangle(0, 0, img.Width, img.Height), ia))
                                {
                                    tbr.WrapMode = WrapMode.Clamp;
                                    tbr.TranslateTransform(dst.Left, dst.Top); tbr.ScaleTransform(dst.Width / (float)img.Width, dst.Height / (float)img.Height);
                                    g.FillPath(sh, sp2); g.FillPath(tbr, tp); g.DrawPath(pen, tp);
                                }
                            }
                            else g.DrawImage(img, new[] { new PointF(dst.Left, dst.Top), new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) }, new Rectangle(0, 0, img.Width, img.Height), GraphicsUnit.Pixel, ia);
                        }
                        g.Restore(rotSaved);
                    }

                    if (style == "grid")
                    {
                        if (pr > 0.5)
                        {
                            int la = (int)(255 * Math.Min(1, (pr - 0.5) / 0.5));
                            var gf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                            var lr = new Rectangle(r.Left + r.Width / 2 - 48, r.Bottom + 3, 96, 20);
                            if (hot)
                                using (GraphicsPath gp = Layered.RoundedRect(lr, 6))
                                using (var hb = new SolidBrush(Color.FromArgb(la * 150 / 255, 10, 110, 230))) g.FillPath(hb, gp);
                            using (var tb = new SolidBrush(Color.FromArgb(la, 250, 250, 252)))
                                g.DrawString(it.Name, font, tb, lr, gf);
                        }
                    }
                    else if (pr > 0.55)
                    {
                        int lw = LabelWidth(it);
                        int la = (int)(255 * Math.Min(1, (pr - 0.55) / 0.45));
                        Rectangle lr = labelsLeft ? new Rectangle(r.Left - lw - 14, r.Top + (r.Height - LabelH) / 2 - LabelLift(i), lw, LabelH)
                                                  : new Rectangle(r.Right + 10, r.Top + (r.Height - LabelH) / 2 - LabelLift(i), lw, LabelH);
                        // Rotate about the label's end next to the icon, so each label leans along the arc.
                        var saved = g.Save();
                        if (it.Angle != 0)
                        {
                            float px = labelsLeft ? lr.Right : lr.Left, py = lr.Top + lr.Height / 2f;
                            g.TranslateTransform(px, py); g.RotateTransform((float)(labelsLeft ? it.Angle : -it.Angle)); g.TranslateTransform(-px, -py);
                            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                        }
                        using (GraphicsPath gp = Layered.RoundedRect(lr, LabelH / 2f))
                        using (var b = new SolidBrush(Color.FromArgb(hot ? la * 215 / 255 : la * 190 / 255, hot ? 52 : 30, hot ? 52 : 30, hot ? 58 : 34)))
                        using (var rim = new Pen(Color.FromArgb(la * 55 / 255, 255, 255, 255), 1f))
                            { g.FillPath(b, gp); g.DrawPath(rim, gp); }
                        using (var tb = new SolidBrush(Color.FromArgb(la, 250, 250, 252)))
                            { string dn = Typography.Safe(Display(it)); g.DrawString(dn, Typography.FontFor(font, dn), tb, lr, fmt); }
                        g.Restore(saved);
                    }
                }
                g.ResetClip();
                if (style != "grid" && !moreRect.IsEmpty && items.Count > 0) // the grid has its "Open in Explorer" in the header
                {
                    // The arrow button grows out of the folder icon with the file icons, and shrinks back on close.
                    double mp = Math.Max(0, Math.Min(1, Progress(items.Count)));
                    if (mp > 0.01)
                    {
                        float ms = (float)((0.35 + 0.65 * mp) * (1 + 0.34 * moreGrow)); // grows on hover like the file icons
                        float mcx = (float)(origin.X + (moreRect.Left + moreRect.Width / 2f - origin.X) * mp), mcy = (float)(origin.Y + (moreRect.Top + moreRect.Height / 2f - origin.Y) * mp);
                        int mal = (int)(255 * Math.Min(1, mp * 1.6));
                        var mst = g.Save();
                        g.TranslateTransform(mcx, mcy); g.ScaleTransform(ms, ms);
                        var mr = new Rectangle(-moreRect.Width / 2, -moreRect.Height / 2, moreRect.Width, moreRect.Height);
                        using (var b = new SolidBrush(Color.FromArgb((moreHot ? 225 : 190) * mal / 255, 70, 70, 78)))
                        using (var pen = new Pen(Color.FromArgb(70 * mal / 255, 255, 255, 255)))
                        { g.FillEllipse(b, mr); g.DrawEllipse(pen, mr); }
                        // Vector arrow: creating a "Segoe UI Symbol" Font for the glyph took ~6.6 s on this machine (GDI+ font lookup) on every
                        // fan open, freezing the dock on each folder click. A drawn path costs nothing.
                        using (var ap = new Pen(Color.FromArgb(235 * mal / 255, 255, 255, 255), 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        {
                            float u = mr.Width / 44f;
                            // Curved "➦"-style arrow: a thick shaft bending up from lower left, ending in a filled head pointing right.
                            ap.Width = Math.Max(2.4f, 3.4f * u);
                            g.DrawBezier(ap, new PointF(-9 * u, 9 * u), new PointF(-9.5f * u, -1 * u), new PointF(-6 * u, -5 * u), new PointF(3 * u, -5 * u));
                            using (var hb = new SolidBrush(ap.Color)) g.FillPolygon(hb, new[] { new PointF(1.5f * u, -12 * u), new PointF(11.5f * u, -5 * u), new PointF(1.5f * u, 2 * u) });
                        }
                        g.Restore(mst);
                    }
                    if (moreHot)
                    {
                        int mw = TextRenderer.MeasureText("Open in Explorer", font, new Size(int.MaxValue, 100), TextFormatFlags.NoPadding).Width + 28;
                        double ma = style == "list" ? 0 : Math.Min(18.0, 1.0 + 1.9 * items.Count);
                        int rise = (int)(mw * Math.Sin(ma * Math.PI / 180)); // how far the tilt lifts the pill's left end
                        var lr = new Rectangle(Math.Max(4, moreRect.Left - 14 - mw), Math.Max(rise + 2, moreRect.Top + (moreRect.Height - LabelH) / 2 - 10), mw, LabelH); // left of the button, nudged up clear of the top file label
                        var ms = g.Save();
                        float mpx = lr.Right, mpy = lr.Top + lr.Height / 2f;
                        g.TranslateTransform(mpx, mpy); g.RotateTransform((float)ma); g.TranslateTransform(-mpx, -mpy);
                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                        using (GraphicsPath gp = Layered.RoundedRect(lr, LabelH / 2f)) using (var b = new SolidBrush(Color.FromArgb(235, 60, 60, 66))) g.FillPath(b, gp);
                        using (var tb = new SolidBrush(Color.FromArgb(250, 250, 252))) g.DrawString("Open in Explorer", font, tb, lr, fmt);
                        g.Restore(ms);
                    }
                }
                if (items.Count == 0 && !loading)
                {
                    using (var b = new SolidBrush(Color.FromArgb(220, 38, 38, 42)))
                    using (GraphicsPath gp = Layered.RoundedRect(new RectangleF(origin.X - 80, Height - 70, 160, 28), 8))
                        g.FillPath(b, gp);
                    using (var tb = new SolidBrush(Color.White))
                        g.DrawString("Folder is empty", font, tb, new RectangleF(origin.X - 80, Height - 70, 160, 28), fmt);
                }
            }
            Program.Mark = "fan-present"; long te = clk.ElapsedTicks; surface.Present(Handle, Left, Top, 255); Program.Mark = "fan-idle";
            double dd = (clk.ElapsedTicks - dt0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency, ppr = (clk.ElapsedTicks - te) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            drawN++; drawSum += dd; if (dd > drawMax) drawMax = dd;
            if (benchFrames != null) benchFrames.Add(((clk.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0") + "ms draw=" + dd.ToString("0.0"));
            if (drawN <= 3 || drawN % 20 == 0) Log("frame " + drawN + " draw=" + dd.ToString("0.0") + "ms (present " + ppr.ToString("0.0") + "ms) avg=" + (drawSum / drawN).ToString("0.0") + " max=" + drawMax.ToString("0.0"));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!closeDone && !IsDisposed && IsHandleCreated && Visible && items.Count > 0 && style != "grid" && e.CloseReason == CloseReason.UserClosing)
            {
                if (closeStart == DateTime.MinValue) { closeStart = DateTime.UtcNow; hover = -1; moreHot = false; for (int k = 0; k < items.Count; k++) items[k].Hot = 0; }
                e.Cancel = true; return;
            }
            if (Dbg) { string st = Environment.StackTrace; int k = st.IndexOf("OnFormClosing"); Log("closing from: " + st.Substring(Math.Max(0, k), Math.Min(600, st.Length - Math.Max(0, k))).Replace(Environment.NewLine, " | ")); }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (vsync != null) { vsync.Dispose(); vsync = null; }
            timer.Stop();
            base.OnFormClosed(e);
            if (closed != null) closed();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose(); if (surface != null) surface.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
