// Hover popup above a dock icon: a live DWM thumbnail + title for each of an app's windows. Click one to focus it.
// Glass is a layered window (the same Launchpad glass as the dock menu). DWM thumbnails can't render onto a layered
// window drawn that way, so a second topmost window (faded by window alpha) sits above it, clipped to the thumbnail tiles.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MacDock
{
    sealed class WindowPreview : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)]
        struct THUMBPROPS
        {
            public int dwFlags; public Win32.RECT rcDestination, rcSource; public byte opacity; public int fVisible, fSourceClientAreaOnly;
        }
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref THUMBPROPS p);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("gdi32.dll")] static extern int CombineRgn(IntPtr dst, IntPtr a, IntPtr b, int mode);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        [DllImport("dwmapi.dll", EntryPoint = "#113")] static extern int DwmpActivateLivePreview(bool enable, IntPtr peekWnd, IntPtr topmostWnd, int type, IntPtr reserved);

        const int XSize = 24;
        const int TileW = 260, ThumbH = 150, TitleH = 30, Pad = 10, Gap = 8, Radius = 14;

        sealed class Tile { public IntPtr Window, Thumb; public Rectangle Cell, Box; public string Title; public bool Minimized; }

        readonly List<Tile> tiles = new List<Tile>();
        readonly Bitmap appIcon;
        readonly Action<IntPtr> focus;
        readonly Action closed;
        readonly Func<Point, bool> keepOpen; // true while the cursor is over the dock icon this popup belongs to
        readonly Font font = Typography.Caption();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly ThumbHost host;
        ThumbHost xo; Surface xs;
        Surface surface;
        Bitmap backdrop;
        int hover = -1;
        bool wasDown = true, xHot;
        Point anchor; Rectangle full;   // anchor + bounds the backdrop covers
        bool dragMode;                  // opened while a file drag was in progress (button held)
        int dwellIdx = -1; DateTime dwellSince;
        DateTime leftSince = DateTime.MinValue, lastPrune = DateTime.UtcNow;
        int curAlpha;            // fade level, 0..255 (fade in on open, out on leave)
        bool closing;            // fading out; Close() once invisible
        IntPtr peeked; DateTime peekSince = DateTime.MaxValue; // Aero Peek of the hovered tile's window
        // Hover mode follows the Windows taskbar: these timings, a slide between icons, peek that follows the pointer.
        const int LeaveMs = 300, GapMs = 150, SlideMs = 150, Rise = 10;
        Point home, slideFrom;                     // resting position and where the current slide started
        DateTime slideAt = DateTime.MinValue;      // MinValue = not sliding
        VsyncDriver slider;                        // one slide step per display refresh
        DateTime gapSince = DateTime.MaxValue;     // peeking, with the pointer between tiles
        bool dismissed, midWas;                    // dismissed: fading out for good (the dock moved to another icon)
        public void Dismiss() { dismissed = true; }
        // "Show previews: On click": stays open until a tile is picked, a press lands outside it, or Esc. Set before Show().
        public bool Pinned;
        public Func<Point, bool> DockPress; // true where a press is the dock's to handle (one of its icons)
        [StructLayout(LayoutKind.Sequential)] struct RAWDEV { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
        [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(RAWDEV[] d, uint n, uint size);
        [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr input, uint cmd, byte[] data, ref uint size, uint headerSize);
        static WindowPreview watcher; // raw input registration is per process: the last pinned preview owns it

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        const int EscKey = 0x4553; // Esc closes the card: a shortcut held only while the card is open

        // Mouse presses anywhere, as raw input: no hook in the input path, and a tap shorter than a timer tick still counts.
        void Watch(bool on)
        {
            if (!on && watcher != this) return;
            watcher = on ? this : null;
            uint flags = on ? 0x100u : 0x1u; // RIDEV_INPUTSINK : RIDEV_REMOVE
            IntPtr to = on ? Handle : IntPtr.Zero;
            RegisterRawInputDevices(new[] { new RAWDEV { Page = 1, Usage = 2, Flags = flags, Target = to } }, 1,(uint)Marshal.SizeOf(typeof(RAWDEV)));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x00FF && Pinned) // WM_INPUT
            {
                var d = new byte[64]; uint size = 64, head = (uint)(8 + 2 * IntPtr.Size);
                if (GetRawInputData(m.LParam, 0x10000003, d, ref size, head) != uint.MaxValue)
                {
                    int type = BitConverter.ToInt32(d, 0), at = (int)head;
                    if (type == 0 && (BitConverter.ToUInt16(d, at + 4) & 0x0155) != 0) // any button went down
                    {
                        NativeMethods.POINT p; NativeMethods.GetCursorPos(out p);
                        PressedAt(new Point(p.X, p.Y));
                    }
                }
            }
            if (m.Msg == 0x0312 && (int)m.WParam == EscKey) { if (Pinned) closing = true; else Close(); return; } // WM_HOTKEY
            base.WndProc(ref m);
        }

        // A press outside the card fades it out; presses on dock icons are left to the dock (it switches previews).
        void PressedAt(Point sp)
        {
            if (!Bounds.Contains(sp) && (DockPress == null || !DockPress(sp))) closing = true;
        }

        public WindowPreview(List<IntPtr> windows, Bitmap icon, Point anchorTopCenter, Action<IntPtr> focus, Func<Point, bool> keepOpen, Action closed)
        {
            this.appIcon = icon; this.focus = focus; this.keepOpen = keepOpen; this.closed = closed;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;

            var sb = new StringBuilder(256);
            foreach (IntPtr h in windows)
            {
                if (!NativeMethods.IsWindow(h)) continue;
                sb.Clear(); Win32.GetWindowText(h, sb, sb.Capacity);
                tiles.Add(new Tile { Window = h, Title = sb.ToString(), Minimized = NativeMethods.IsIconic(h) });
            }
            anchor = anchorTopCenter;
            Layout(false);
            full = Bounds;

            host = new ThumbHost();
            timer.Interval = 30;
            timer.Tick += (s, e) => Poll();
        }

        void Layout(bool shrink)
        {
            int n = Math.Max(1, tiles.Count);
            Rectangle area = Screen.FromPoint(anchor).Bounds;
            int perRow = Math.Max(1, Math.Min(n, (area.Width - 40 - Pad * 2 + Gap) / (TileW + Gap)));
            int rowsN = (n + perRow - 1) / perRow;
            int cellH = TitleH + ThumbH;
            int width = Pad * 2 + perRow * TileW + (perRow - 1) * Gap;
            int height = Pad * 2 + rowsN * cellH + (rowsN - 1) * Gap;
            for (int i = 0; i < tiles.Count; i++)
            {
                int r = i / perRow, c = i % perRow;
                int rowCount = Math.Min(perRow, n - r * perRow); // centre a short last row
                int x0 = Pad + (perRow - rowCount) * (TileW + Gap) / 2;
                tiles[i].Cell = new Rectangle(x0 + c * (TileW + Gap), Pad + r * (cellH + Gap), TileW, cellH);
            }
            int left = Math.Max(area.Left + 4, Math.Min(anchor.X - width / 2, area.Right - width - 4));
            int top = Math.Max(area.Top + 4, anchor.Y - height);
            if (shrink) { left = Math.Max(full.Left, Math.Min(left, full.Right - width)); top = full.Bottom - height; }
            Bounds = new Rectangle(left, top, width, height);
        }

        // Close button: right end of the tile's title row, like the Windows taskbar preview.
        Rectangle XRect(Tile t)
        {
            return new Rectangle(t.Cell.Right - XSize - 6, t.Cell.Top + (TitleH - XSize) / 2 + 2, XSize, XSize);
        }

        static void NoPeek(IntPtr h) { try { int v = 1; DwmSetWindowAttribute(h, 12, ref v, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } } // DWMWA_EXCLUDED_FROM_PEEK

        delegate bool PeekEnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll", EntryPoint = "EnumWindows")] static extern bool PeekEnumWindows(PeekEnumProc proc, IntPtr l);
        [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] static extern uint PeekWindowPid(IntPtr h, out uint pid);

        // Aero Peek hides every top-level window not excluded from it, so exclude all of ours (dock, top bar, island,
        // popups, fans) each time a peek starts; windows can be created at any time.
        static void KeepOwnWindows(IntPtr target)
        {
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            PeekEnumWindows((h, l) => { uint pid; PeekWindowPid(h, out pid); if (pid == me && h != target) NoPeek(h); return true; }, IntPtr.Zero);
        }

        void SetPeek(IntPtr w)
        {
            if (w == peeked) return;
            try
            {
                if (w != IntPtr.Zero) KeepOwnWindows(w);
                if (w == IntPtr.Zero) DwmpActivateLivePreview(false, IntPtr.Zero, Handle, 1, IntPtr.Zero);
                else DwmpActivateLivePreview(true, w, Handle, 1, IntPtr.Zero);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            peeked = w;
        }

        // Closes the window politely (WM_CLOSE, like its own X button) and drops its tile; the card hides when none remain.
        void CloseTile(int i)
        {
            Tile t = tiles[i];
            SetPeek(IntPtr.Zero); peekSince = DateTime.MaxValue;
            try { Win32.PostMessage(t.Window, WinUtil.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            RemoveDead(i);
        }

        // Drops tile i (its window is closing or gone) and relayouts; the card hides when none remain.
        void RemoveDead(int i)
        {
            Tile t = tiles[i];
            if (slideAt != DateTime.MinValue) { slideAt = DateTime.MinValue; timer.Interval = 30; Location = home; }
            if (t.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(t.Thumb); t.Thumb = IntPtr.Zero; }
            tiles.RemoveAt(i);
            hover = -1; xHot = false;
            if (tiles.Count == 0) { Close(); return; }
            Layout(true);
            // Re-pick the hovered tile at the new layout so its X is drawn straight away (no stale/-1 hover).
            try
            {
                NativeMethods.POINT cp; NativeMethods.GetCursorPos(out cp);
                Point c = new Point(cp.X - Bounds.Left, cp.Y - Bounds.Top);
                for (int k = 0; k < tiles.Count; k++) if (tiles[k].Cell.Contains(c)) { hover = k; break; }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            if (backdrop != null)
            {
                try
                {
                    var nb = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (Graphics bg = Graphics.FromImage(nb)) bg.DrawImage(backdrop, new Rectangle(0, 0, Width, Height),
                        new Rectangle(Left - full.Left, Top - full.Top, Width, Height), GraphicsUnit.Pixel);
                    backdrop.Dispose(); backdrop = nb;
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            full = Bounds;
            if (surface != null) { surface.Dispose(); surface = null; }
            host.Bounds = Bounds;
            // Cells moved: drop every registered thumbnail so SetupThumbs re-places them at the new positions.
            foreach (Tile o in tiles) { if (o.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(o.Thumb); o.Thumb = IntPtr.Zero; } o.Box = Rectangle.Empty; }
            SetupThumbs();
            Redraw();
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public new void Show() { ShowFrom(null); }

        // from: the hover preview of the icon the pointer just left. This card takes over its opacity and slides across.
        public void ShowFrom(WindowPreview from)
        {
            int startAlpha = from != null ? from.curAlpha : 0;
            Point fromAt = from != null ? new Point(from.Left + (from.Width - Width) / 2, from.Bottom - Height) : Point.Empty;
            bool moved = from != null;
            if (from != null && !LiveBlur.On) { from.Close(); from = null; } // keep the old card out of the screen grab
            // Grab the blurred desktop at the final position, right before the window appears.
            if (!LiveBlur.On) try
            {
                using (var shot = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    using (Graphics sg = Graphics.FromImage(shot)) sg.CopyFromScreen(Bounds.Location, Point.Empty, Bounds.Size);
                    if (backdrop != null) backdrop.Dispose();
                    backdrop = GlassPanel.BlurBitmap(shot, 20);
                }
            }
            catch { backdrop = null; }
            dragMode = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
            curAlpha = startAlpha;
            home = Location;
            if (!Pinned && !dragMode)
            {
                slideFrom = moved ? fromAt : new Point(home.X, home.Y + Rise);
                Location = slideFrom; slideAt = DateTime.UtcNow; timer.Interval = 15;
            }
            base.Show();
            host.Bounds = Bounds;
            // Alpha and clip go on while still hidden: shown first, it flashed as a black block before its tiles arrived.
            // At least 1, not 0: DWM then composes the thumbnails before the first fade step, so no tile appears empty.
            host.Fade(Math.Max(1, curAlpha));
            SetupThumbs();
            host.Show();
            xo = new ThumbHost(); xo.Bounds = new Rectangle(Left, Top, XSize + 2, XSize + 2);
            xo.Show();
            NoPeek(Handle); NoPeek(host.Handle); NoPeek(xo.Handle);
            Redraw();
            if (dragMode) Pinned = false; // opened under a file drag: leaving still closes it
            if (Pinned) Watch(true);
            timer.Start();
            if (slideAt != DateTime.MinValue) { slider = new VsyncDriver(this, Slide); slider.Wake(); }
            if (from != null) from.Close(); // only now, so there is never a frame without a card
            RegisterHotKey(Handle, EscKey, 0x4000, 0x1B); // after the old card let go of it (MOD_NOREPEAT)
        }

        // Only the position changes: the drawn card is moved (its blur follows each present), never redrawn.
        void Slide()
        {
            if (slideAt == DateTime.MinValue || IsDisposed || surface == null) { slider.Sleep(); return; }
            double k = Math.Min(1.0, (DateTime.UtcNow - slideAt).TotalMilliseconds / SlideMs), e = 1 - Math.Pow(1 - k, 3);
            Location = new Point(slideFrom.X + (int)Math.Round((home.X - slideFrom.X) * e), slideFrom.Y + (int)Math.Round((home.Y - slideFrom.Y) * e));
            host.Location = Location;
            if (k >= 1) { slideAt = DateTime.MinValue; timer.Interval = 30; slider.Sleep(); }
            surface.Present(Handle, Left, Top, (byte)curAlpha);
            DrawX();
        }

        void SetupThumbs()
        {
            IntPtr region = CreateRoundRectRgn(0, 0, 0, 0, 0, 0); // empty
            foreach (Tile t in tiles)
            {
                SIZE src;
                IntPtr th;
                if (t.Thumb != IntPtr.Zero && t.Box.Width > 0) // already registered: only the region changes
                {
                    IntPtr r0 = CreateRoundRectRgn(t.Box.Left, t.Box.Top, t.Box.Right + 1, t.Box.Bottom + 1, 10, 10);
                    CombineRgn(region, region, r0, 2); DeleteObject(r0);
                    continue;
                }
                if (DwmRegisterThumbnail(host.Handle, t.Window, out th) != 0) { t.Minimized = true; continue; }
                if (DwmQueryThumbnailSourceSize(th, out src) != 0 || src.cx <= 0 || src.cy <= 0) { DwmUnregisterThumbnail(th); t.Minimized = true; continue; }
                t.Thumb = th;
                t.Box = Box(t, src.cx, src.cy);
                var p = new THUMBPROPS
                {
                    dwFlags = 0x1 | 0x4 | 0x8, // destination, opacity, visible
                    rcDestination = new Win32.RECT { Left = t.Box.Left, Top = t.Box.Top, Right = t.Box.Right, Bottom = t.Box.Bottom },
                    opacity = 255, fVisible = 1
                };
                DwmUpdateThumbnailProperties(th, ref p);
                IntPtr r = CreateRoundRectRgn(t.Box.Left, t.Box.Top, t.Box.Right + 1, t.Box.Bottom + 1, 10, 10);
                CombineRgn(region, region, r, 2); // RGN_OR
                DeleteObject(r);
            }
            SetWindowRgn(host.Handle, region, true);
        }

        // Fits the window's picture inside the tile's thumbnail area, keeping its aspect ratio.
        static Rectangle Box(Tile t, int sw, int sh)
        {
            int areaW = TileW - 20, areaH = ThumbH - 10;
            double s = Math.Min(Math.Min((double)areaW / sw, (double)areaH / sh), 1.0);
            int w = Math.Max(1, (int)(sw * s)), h = Math.Max(1, (int)(sh * s));
            return new Rectangle(t.Cell.Left + (TileW - w) / 2, t.Cell.Top + TitleH + (areaH - h) / 2, w, h);
        }

        DateTime lastX = DateTime.MinValue;
        void Poll()
        {
            NativeMethods.POINT p; NativeMethods.GetCursorPos(out p);
            Point sp = new Point(p.X, p.Y);
            Rectangle zone = Rectangle.Inflate(Bounds, 6, 0);
            zone.Height += 76; // the gap down to the dock icon keeps the popup open
            bool over = Bounds.Contains(sp);
            if (Pinned) { } // only a pick, an outside press or Esc sets closing
            else if (dismissed) closing = true;
            else if (!over && !keepOpen(sp) && !zone.Contains(sp))
            {
                if (leftSince == DateTime.MinValue) leftSince = DateTime.UtcNow;
                if ((DateTime.UtcNow - leftSince).TotalMilliseconds >= LeaveMs) closing = true;
            }
            else { leftSince = DateTime.MinValue; closing = false; }
            if (closing) SetPeek(IntPtr.Zero);
            int target = closing ? 0 : 255;
            if (curAlpha != target)
            {
                curAlpha = target > curAlpha ? Math.Min(255, curAlpha + 100) : Math.Max(0, curAlpha - (Pinned ? 130 : 70));
                ApplyFade();
                if (closing && curAlpha == 0) { Close(); return; }
            }
            if ((DateTime.UtcNow - lastPrune).TotalMilliseconds >= 400)
            {
                lastPrune = DateTime.UtcNow;
                for (int i = tiles.Count - 1; i >= 0; i--)
                    if (!NativeMethods.IsWindow(tiles[i].Window)) { RemoveDead(i); if (IsDisposed || !Visible) return; }
            }

            if ((Pinned && closing) || dismissed) return;

            int idx = -1;
            if (over)
            {
                Point c = PointToClient(sp);
                for (int i = 0; i < tiles.Count; i++) if (tiles[i].Cell.Contains(c)) { idx = i; break; }
            }
            bool onX = idx >= 0 && !dragMode && XRect(tiles[idx]).Contains(PointToClient(sp));
            if (idx != hover)
            {
                hover = idx; xHot = onX;
                // Windows: once peeking, the next thumbnail is peeked at once; crossing the gap between two keeps the peek.
                bool live = !Pinned && peeked != IntPtr.Zero && over && !closing;
                peekSince = idx >= 0 && !dragMode ? (live ? DateTime.MinValue : DateTime.UtcNow) : DateTime.MaxValue;
                gapSince = live && idx < 0 ? DateTime.UtcNow : DateTime.MaxValue;
                if (!live) SetPeek(IntPtr.Zero);
                SetupThumbs(); Redraw();
            }
            else if (onX != xHot) { xHot = onX; Redraw(); }

            if (hover >= 0 && (DateTime.UtcNow - lastX).TotalMilliseconds >= 120) { lastX = DateTime.UtcNow; DrawX(); } // re-assert the X; closing a window can push it behind the thumbnails
            if (hover >= 0 && hover < tiles.Count && !closing && (DateTime.UtcNow - peekSince).TotalMilliseconds >= (Pinned ? 450 : SystemInformation.MouseHoverTime) && (!xHot || !Pinned)) SetPeek(tiles[hover].Window);
            else if (xHot && Pinned) SetPeek(IntPtr.Zero);
            if (peeked != IntPtr.Zero && hover < 0 && (!over || (DateTime.UtcNow - gapSince).TotalMilliseconds >= GapMs)) SetPeek(IntPtr.Zero);
            bool down = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (dragMode)
            {
                // Spring-loaded: resting a dragged file on a thumbnail brings that window forward so the drop can land on it.
                if (!down) { dragMode = false; wasDown = false; return; }
                if (idx != dwellIdx) { dwellIdx = idx; dwellSince = DateTime.UtcNow; }
                else if (idx >= 0 && (DateTime.UtcNow - dwellSince).TotalMilliseconds >= 500)
                {
                    IntPtr dw = tiles[idx].Window;
                    Close();
                    focus(dw);
                }
                return;
            }
            bool mid = (Win32.GetAsyncKeyState(0x04) & 0x8000) != 0, midPress = mid && !midWas;
            midWas = mid;
            if (!Pinned && midPress && idx >= 0) { CloseTile(idx); return; } // middle-click closes, as on the taskbar
            if (down && !wasDown && onX) { wasDown = true; CloseTile(idx); return; }
            if (down && !wasDown && idx >= 0)
            {
                IntPtr w = tiles[idx].Window;
                SetPeek(IntPtr.Zero);
                Close();
                focus(w);
                return;
            }
            if (Pinned && down && !wasDown) PressedAt(sp); // touch and pen presses may not arrive as raw mouse input
            wasDown = down;
        }

        // The whole thumbnail layer fades with the card. Fading each thumbnail instead blended it with the opaque black host.
        void ApplyFade()
        {
            Redraw(); // first: the card must never trail its thumbnails by a frame
            host.Fade(curAlpha);
        }

        void Redraw()
        {
            if (!IsHandleCreated) return;
            if (surface == null) surface = new Surface(Width, Height);
            LiveBlur.Set(this, new GlassShape(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Radius));
            bool light = Theme.Light;
            Color text = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 244);
            Color tileFill = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255);
            Color hotFill = light ? Color.FromArgb(46, 0, 0, 0) : Color.FromArgb(70, 255, 255, 255);
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                Typography.Prepare(g);
                GlassPanel.DrawLaunchpadGlass(g, new Rectangle(0, 0, Width - 1, Height - 1), Radius, backdrop, Point.Empty);
                if (GlassRim.On) GlassRim.Draw(g, new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f), Radius, 1f, false);
                var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                for (int i = 0; i < tiles.Count; i++)
                {
                    Tile t = tiles[i];
                    using (GraphicsPath gp = Layered.RoundedRect(new RectangleF(t.Cell.Left, t.Cell.Top, t.Cell.Width, t.Cell.Height), 10))
                    using (var b = new SolidBrush(i == hover ? hotFill : tileFill))
                        g.FillPath(b, gp);
                    if (t.Minimized && appIcon != null) // nothing to mirror while minimized: show the app icon instead
                        g.DrawImage(appIcon, new Rectangle(t.Cell.Left + (TileW - 56) / 2, t.Cell.Top + TitleH + (ThumbH - 56) / 2, 56, 56));
                    int tx = t.Cell.Left + 10;
                    if (appIcon != null) { g.DrawImage(appIcon, new Rectangle(tx, t.Cell.Top + (TitleH - 16) / 2 + 2, 16, 16)); tx += 24; }
                    using (var tb = new SolidBrush(text))
                        g.DrawStringAA(t.Title, font, tb, new RectangleF(tx, t.Cell.Top + 2, t.Cell.Right - tx - (i == hover && !dragMode ? XSize + 10 : 8), TitleH), fmt);
                }
            }
            surface.Present(Handle, Left, Top, (byte)curAlpha);
            DrawX();
        }

        // The close button lives on its own topmost layered window above the thumbnail layer (DWM thumbnails can't be clipped).
        void DrawX()
        {
            if (xo == null || !xo.IsHandleCreated) return;
            if (xs == null) xs = new Surface(XSize + 2, XSize + 2);
            bool show = hover >= 0 && hover < tiles.Count && !dragMode;
            if (!show) { xs.Present(xo.Handle, xo.Left, xo.Top, 0); return; }
            Rectangle x = XRect(tiles[hover]);
            using (Graphics g = xs.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(1, 1, XSize, XSize);
                if (xHot)
                    using (GraphicsPath gp = Layered.RoundedRect(new RectangleF(r.Left, r.Top, r.Width, r.Height), 6))
                    using (var xb = new SolidBrush(Color.FromArgb(255, 232, 17, 35))) g.FillPath(xb, gp);
                Color gc = xHot ? Color.White : (Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 244));
                using (var xp = new Pen(gc, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    float m = XSize * 0.33f;
                    g.DrawLine(xp, r.Left + m, r.Top + m, r.Right - m, r.Bottom - m);
                    g.DrawLine(xp, r.Right - m, r.Top + m, r.Left + m, r.Bottom - m);
                }
            }
            xs.Present(xo.Handle, Left + x.Left - 1, Top + x.Top - 1, (byte)curAlpha);
            // Keep the X above the thumbnail host, which can be re-raised after a relayout.
            SetWindowPos(xo.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop(); if (slider != null) slider.Sleep(); Watch(false); SetPeek(IntPtr.Zero); UnregisterHotKey(Handle, EscKey);
            foreach (Tile t in tiles) if (t.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(t.Thumb); t.Thumb = IntPtr.Zero; }
            host.Close(); if (xo != null) xo.Close();
            base.OnFormClosed(e);
            MemTrim.Soon(400);
            if (closed != null) closed();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); if (slider != null) slider.Dispose();host.Dispose(); if (surface != null) surface.Dispose(); if (backdrop != null) backdrop.Dispose(); }
            base.Dispose(disposing);
        }

        sealed class ThumbHost : Form
        {
            [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, int key, byte alpha, int flags);
            public void Fade(int alpha) { SetLayeredWindowAttributes(Handle, 0, (byte)alpha, 2); } // LWA_ALPHA; not for the X's window
            public ThumbHost()
            {
                FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
                BackColor = Color.Black;
            }
            protected override CreateParams CreateParams
            {
                get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x08000000 | 0x20 | 0x80000; return cp; } // tool, no-activate, transparent to mouse, layered
            }
            protected override bool ShowWithoutActivation { get { return true; } }
        }
    }
}
