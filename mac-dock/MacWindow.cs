// The window behind MacDock's own small apps. It behaves like Activity Monitor (TaskMgr.cs): native title bar, glass,
// grow-in on open, shrink-out on close, genie minimize / maximize / restore, and its own dock tile.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    partial class MacWindow : Form
    {
        // ---------- which windows are ours (read from the genie and dock threads) ----------
        static readonly Dictionary<IntPtr, string> open = new Dictionary<IntPtr, string>();
        public static bool IsOne(IntPtr h) { lock (open) return open.ContainsKey(h); }
        public static string TargetOf(IntPtr h) { string t; lock (open) return open.TryGetValue(h, out t) ? t : null; }

        // ---------- the apps: their dock, Launchpad and search names and icons, by target ----------
        public static string NameOf(string target)
        {
            if (target == QuickLook.Target) return "Quick Look";
            if (target == NotesApp.Target) return "Notes";
            if (target == CalculatorApp.Target) return "Calculator";
            if (target == RemindersApp.Target) return "Reminders";
            if (target == CalendarApp.Target) return "Calendar";
            if (target == PCManagerApp.Target) return "PC Manager";
            if (target == CcSheetWindow.Target) return "Edit Controls";
            return null;
        }

        public static Bitmap IconOf(string target)
        {
            if (target == QuickLook.Target) return QuickLook.AppIcon(256);
            if (target == NotesApp.Target) return NotesApp.AppIcon(256);
            if (target == CalculatorApp.Target) return CalculatorApp.AppIcon(256);
            if (target == RemindersApp.Target) return RemindersApp.AppIcon(256);
            if (target == CalendarApp.Target) return CalendarApp.AppIcon(256);
            if (target == PCManagerApp.Target) return PCManagerApp.AppIcon(256);
            if (target == CcSheetWindow.Target) return CcSheetWindow.AppIcon(256);
            return null;
        }

        // Name and AppsFolder-style id of every app that is switched on.
        public static List<KeyValuePair<string, string>> Apps()
        {
            var list = new List<KeyValuePair<string, string>>();
            if (NotesApp.Enabled) list.Add(new KeyValuePair<string, string>("Notes", NotesApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)));
            if (CalculatorApp.Enabled) list.Add(new KeyValuePair<string, string>("Calculator", CalculatorApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)));
            if (RemindersApp.Enabled) list.Add(new KeyValuePair<string, string>("Reminders", RemindersApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)));
            if (CalendarApp.Enabled) list.Add(new KeyValuePair<string, string>("Calendar", CalendarApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)));
            if (PCManagerApp.Enabled) list.Add(new KeyValuePair<string, string>("PC Manager", PCManagerApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)));
            return list;
        }

        // Pwa.Launch hands "macdock:" ids here. May be called from any thread.
        public static bool Open(string id)
        {
            var dock = DockForm.Instance;
            if (dock == null) return false;
            dock.BeginInvoke((Action)(() =>
            {
                try { if (ShellIcons.AppsFolderPrefix + id == NotesApp.Target) NotesApp.OpenWindow(); else if (ShellIcons.AppsFolderPrefix + id == CalculatorApp.Target) CalculatorApp.OpenWindow(); else if (ShellIcons.AppsFolderPrefix + id == RemindersApp.Target) RemindersApp.OpenWindow(); else if (ShellIcons.AppsFolderPrefix + id == CalendarApp.Target) CalendarApp.OpenWindow(); else if (ShellIcons.AppsFolderPrefix + id == PCManagerApp.Target) PCManagerApp.OpenWindow(); }
                catch (Exception ex) { Program.Log(ex); }
            }));
            return true;
        }

        // The same frosted macOS menu as the dock and the menu bar.
        protected MenuPopup popup;
        protected void ShowMenu(List<MenuEntry> entries, Point screen)
        {
            if (popup != null && !popup.IsDisposed) popup.Close();
            popup = new MenuPopup(entries, screen, 0, () => popup = null);
            popup.Show();
        }

        // A menu row; its action runs after the menu has gone.
        protected MenuEntry Row(string text, Action action)
        {
            return MenuEntry.Item(text, null, action == null ? (Action)null : () => { if (!IsDisposed) BeginInvoke(action); });
        }

        protected static void Say(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags extra = TextFormatFlags.Default)
        {
            if (string.IsNullOrEmpty(s)) return;
            s = Typography.Safe(s);
            g.TextRenderingHint = f.SizeInPoints >= 14f ? System.Drawing.Text.TextRenderingHint.AntiAlias : System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; // GDI takes its smoothing from this: grayscale, no colour fringes on see-through windows
            TextRenderer.DrawText(g, s, Typography.FontFor(f, s), r, c, extra | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.PreserveGraphicsClipping);
        }

        [StructLayout(LayoutKind.Sequential)] struct GRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out GRect r);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out GRect r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, int flags);

        readonly string target;
        readonly System.Windows.Forms.Timer themeTick = new System.Windows.Forms.Timer { Interval = 2000 };
        bool lastLight;

        float scale;
        protected float S { get { if (scale == 0) scale = Dpi.Of(Screen.FromPoint(Cursor.Position)); return scale; } }
        protected int P(float v) { return (int)Math.Round(v * S); }

        protected MacWindow(string dockTarget)
        {
            target = dockTarget;
            Unify(this);
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            KeyPreview = true;
            Opacity = 0;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            // Icon.FromHandle doesn't own the HICON: keep an owned copy and destroy the handle, or every window leaks a GDI handle.
            try
            {
                using (Bitmap b = IconOf(target))
                    if (b != null)
                        using (var small = new Bitmap(b, 64, 64))
                        {
                            IntPtr h = small.GetHicon();
                            try { using (Icon borrowed = Icon.FromHandle(h)) { Icon owned = (Icon)borrowed.Clone(); Icon = owned; Disposed += (s, e) => owned.Dispose(); } }
                            finally { DestroyIcon(h); }
                        }
            }
            catch (Exception ex) { Program.Log(ex); }
            lastLight = Theme.Light;
            BackColor = Back;
            themeTick.Tick += (s, a) => { if (Theme.Light != lastLight) { lastLight = Theme.Light; BackColor = Back; Reskin(); Dark(); Invalidate(true); } ApplyGlass(); };
        }

        protected static Color Back { get { return Theme.Light ? Color.FromArgb(246, 246, 248) : Color.FromArgb(30, 30, 32); } }
        protected static Color Ink { get { return Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 242); } }
        protected static readonly Color Accent = Color.FromArgb(10, 132, 255);
        protected virtual void Reskin() { }

        // Unified title bar (macOS): the native caption takes the window's own colour, so there is no seam above the content.
        internal static void Unify(Form f)
        {
            Action paint = () => { if (!f.IsHandleCreated) return; try { Color c = f.BackColor; int v = c.R | (c.G << 8) | (c.B << 16); DwmSetWindowAttribute(f.Handle, 35, ref v, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }; // DWMWA_CAPTION_COLOR
            f.HandleCreated += (s, e) => paint(); f.BackColorChanged += (s, e) => paint();
        }

        void Dark() { try { int dark = Theme.Light ? 0 : 1; DwmSetWindowAttribute(Handle, 20, ref dark, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            lock (open) open[Handle] = target;
            try { int off = 1; DwmSetWindowAttribute(Handle, 3, ref off, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // our own open / close animation
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            Dark();
            try { LiveBlur.Warm(this, 8f * S); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        protected override void OnHandleDestroyed(EventArgs e) { lock (open) open.Remove(Handle); base.OnHandleDestroyed(e); }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            themeTick.Start();
            DressText(this);
            Refresh(); // painted while still invisible, so nothing flashes
            StartAnim(true);
        }

        protected virtual void Opened() { } // the open animation has finished: work that would stall it starts here

        // ---------- open / close: the same compositor animation as Activity Monitor ----------
        double fade;
        bool closing, closeNow, animOpen;
        Bitmap popShot;
        Point popAt;

        bool MakePop()
        {
            try
            {
                GRect w, v;
                if (!GetWindowRect(Handle, out w) || DwmGetWindowAttribute(Handle, 9, out v, 16) != 0) return false;
                int fw = v.Right - v.Left, fh = v.Bottom - v.Top;
                if (fw < 40 || fh < 40) return false;
                using (var whole = new Bitmap(w.Right - w.Left, w.Bottom - w.Top, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(whole))
                    {
                        IntPtr dc = g.GetHdc();
                        bool ok = PrintWindow(Handle, dc, 2);
                        g.ReleaseHdc(dc);
                        if (!ok) return false;
                    }
                    popShot = new Bitmap(fw, fh, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(popShot))
                    using (var round = Round(new Rectangle(0, 0, fw, fh), WindowState == FormWindowState.Maximized ? 1 : (int)(8 * S)))
                    using (var brush = new TextureBrush(whole))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        brush.TranslateTransform(w.Left - v.Left, w.Top - v.Top);
                        g.FillPath(brush, round);
                    }
                }
                popAt = new Point(v.Left, v.Top);
                return true;
            }
            catch (Exception ex) { Program.Log(ex); popShot = null; return false; }
        }

        // A window may grow out of a point on screen (Quick Look), or only cross-fade when it replaces its predecessor.
        protected virtual Point PopOrigin { get { return Point.Empty; } }
        protected virtual bool Swapping { get { return false; } }
        protected void Vanish() { closeNow = true; Close(); }
        VsyncDriver swapDriver;

        void SwapIn(Action done)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            swapDriver = new VsyncDriver(this, () =>
            {
                if (IsDisposed) return;
                double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / (140 * Motion.Scale));
                fade = Tokens.EaseOut(t); ApplyGlass();
                if (t >= 1) { swapDriver.Sleep(); done(); }
            });
            swapDriver.Wake();
        }

        void StartAnim(bool opening)
        {
            animOpen = opening;
            Action done = () =>
            {
                if (IsDisposed || animOpen != opening) return;
                if (opening) { fade = 1; ApplyGlass(); Opened(); } else { closeNow = true; Close(); }
                popShot = null; // the compositor thread may still be reading it: the collector frees it
            };
            if (opening && Swapping && Motion.Scale > 0) { SwapIn(done); return; }
            Point from = PopOrigin;
            if (!from.IsEmpty && Motion.Scale > 0 && MakePop())
            {
                Action hide = null;
                if (!opening) hide = () => { if (!IsDisposed) { fade = 0; ApplyGlass(); } };
                if (Genie.Pop(popShot, new Rectangle(popAt, popShot.Size), opening, (int)((opening ? Tokens.PopOpenMs : Tokens.PopCloseMs) * Motion.Scale), (float)RestOpacity, hide, done, from)) return;
            }
            if (LiveBlur.On && Motion.Scale > 0)
            {
                LiveBlur.Ramp(opening, (int)((opening ? Tokens.PopOpenMs : Tokens.PopCloseMs) * Motion.Scale), () => !IsDisposed && animOpen == opening, k => { fade = k; ApplyGlass(); }, done);
                return;
            }
            if (Motion.Scale > 0 && MakePop())
            {
                Action covered = null;
                if (!opening) covered = () => { if (!IsDisposed) { fade = 0; ApplyGlass(); } };
                if (Genie.Pop(popShot, new Rectangle(popAt, popShot.Size), opening, (int)((opening ? Tokens.PopOpenMs : Tokens.PopCloseMs) * Motion.Scale), (float)RestOpacity, covered, done)) return;
            }
            fade = opening ? 1 : 0; ApplyGlass();
            BeginInvoke(done);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!closeNow && (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.None) && Visible && WindowState != FormWindowState.Minimized)
            {
                e.Cancel = true;
                if (!closing) { closing = true; OnLeaving(); StartAnim(false); }
                return;
            }
            base.OnFormClosing(e);
        }

        protected virtual void OnLeaving() { } // the close animation is about to play: stop sound, save

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            themeTick.Dispose();
            if (swapDriver != null) swapDriver.Dispose();
            try { LiveBlur.Set(this); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            base.OnFormClosed(e);
        }

        // Same buffered Graphics reaches OnPaint: smooth text on these see-through (layered) windows, otherwise DrawString comes out jagged.
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            base.OnPaintBackground(e);
        }

        // ---------- glass ----------
        protected virtual double RestOpacity { get { return !LiveBlur.On ? 1 : Theme.Light ? 0.92 : 0.90; } }
        bool zooming, settling;

        void ApplyGlass()
        {
            if (!IsHandleCreated || IsDisposed || !Visible) return;
            double o = (zooming || settling ? 1 : RestOpacity) * fade;
            if (Math.Abs(Opacity - o) > 0.002) Opacity = o;
            if (!LiveBlur.On || zooming || fade < 0.12) { LiveBlur.Set(this); return; }
            GRect w, f;
            if (!GetWindowRect(Handle, out w)) return;
            if (DwmGetWindowAttribute(Handle, 9, out f, 16) != 0) f = w;
            float radius = WindowState == FormWindowState.Maximized ? 0 : 8f * S;
            LiveBlur.Set(this, new GlassShape(new RectangleF(f.Left - w.Left, f.Top - w.Top, f.Right - f.Left, f.Bottom - f.Top), radius));
            LiveBlur.Presented(Handle, (byte)Math.Round(255 * fade));
        }

        internal void ZoomDone()
        {
            zooming = false; settling = true; ApplyGlass();
            var t = new System.Windows.Forms.Timer { Interval = 150 };
            t.Tick += (s, a) => { t.Dispose(); settling = false; ApplyGlass(); };
            t.Start();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            Arrange(); ApplyGlass(); Invalidate(); Update();
        }

        protected override void OnMove(EventArgs e) { base.OnMove(e); ApplyGlass(); }

        protected virtual void Arrange() { }

        Rectangle ZoomTarget(bool grow)
        {
            if (grow) return Screen.FromControl(this).WorkingArea;
            Rectangle r = RestoreBounds; int b = P(6);
            return new Rectangle(r.X + b, r.Y, r.Width - 2 * b, r.Height - b);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0112) // WM_SYSCOMMAND
            {
                int what = (int)(m.WParam.ToInt64() & 0xFFF0);
                bool grow = what == 0xF030 && WindowState == FormWindowState.Normal, shrink = what == 0xF120 && WindowState == FormWindowState.Maximized;
                if (grow || shrink)
                {
                    zooming = true; ApplyGlass();
                    if (Genie.Zoom(Handle, () => { zooming = true; ApplyGlass(); WindowState = grow ? FormWindowState.Maximized : FormWindowState.Normal; Refresh(); }, ZoomTarget(grow))) return;
                    zooming = false; ApplyGlass();
                }
                IntPtr own = Handle;
                if (what == 0xF020 && WindowState != FormWindowState.Minimized && Genie.TryMinimize(own, () => NativeMethods.ShowWindowAsync(own, 6))) return;
                if (what == 0xF120 && WindowState == FormWindowState.Minimized && Genie.TryRestore(own, () => NativeMethods.ShowWindowAsync(own, 9))) return;
            }
            base.WndProc(ref m);
        }

        protected static GraphicsPath Round(RectangleF r, float rad)
        {
            var gp = new GraphicsPath(); float d = Math.Max(1, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
            gp.AddArc(r.X, r.Y, d, d, 180, 90); gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90); gp.CloseFigure();
            return gp;
        }
    }
}
