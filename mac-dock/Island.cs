// Dynamic island at the top-center of the screen. It stays a small black pill and springs open for
// notifications, power events, now-playing media, a hover peek, and the notification list.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm : Form
    {
        enum Mode { Idle, Notif, Power, Panel, Copy, Toast, Timer }

        sealed class Hit
        {
            public Rectangle Rect;
            public Action Click;
            public string Expands;      // the card this tap opens in full (used by the expand test)
        }

        const int CanvasW = 520, TopY = 0;
        static int tallCanvas;   // five or six widget rows need the screen's full height (set by Reposition)
        static int CanvasH { get { return Math.Max((int)(720 * Ds) + 30, tallCanvas); } }
        // Idle: a round dot exactly as tall as the status bar.
        static readonly int IdleW = TopBar.BaseHeight - 10, IdleH = TopBar.BaseHeight - 10;
        // Layout is in design units (see IslandDpi.cs); the monitor's DPI is part of IslandCfg.Scale.
        const float Ds = IslandCfg.DesignDs;
        static int HeaderH { get { return (int)Math.Max(52 * Ds, 43 + 18 * Ds) + IslandTheme.CardInset - 1; } } // clock or battery label, then one gap
        static int MediaH { get { return (int)(46 * Ds); } }
        static int RowSlot { get { return (int)(50 * Ds); } } // room for two full lines with descenders
        static int RowH { get { return RowSlot - 2 + IslandTheme.CardInset; } } // a notification tile and the gap under it
        static int FooterH { get { return (int)(30 * Ds) + 6; } }
        static int TabH { get { return IslandTabCfg.BarOn ? 43 + IslandTheme.CardInset : 0; } } // the tab pill and the gap before the first tile
        readonly Timer timer = new Timer();
        // The pill is an under-damped spring, so it overshoots slightly when it opens, like the real island.
        const double Omega = IslandTheme.OpenSpring, Zeta = 1.0; // open, close and pop-ups: no bounce

        readonly Font nameFont = Typography.Text(9f, Weight.Medium);
        readonly Font bodyFont = Typography.Secondary();
        readonly Font boldFont = Typography.Text(11f, Weight.Semibold);
        readonly Font bigFont = Typography.Display(20f, Weight.Semibold);
        // Swipe a notification row sideways to dismiss it; the rows below slide up to fill the gap.
        struct RowRect { public Rectangle Rect; public NotificationInfo N; public int Index; }
        readonly List<RowRect> rowRects = new List<RowRect>();
        NotificationInfo swipeN;
        int swipeIndex, swipeDir, shiftFrom = 99;
        Spring swipeX = new Spring(0), rowShift = new Spring(0);
        bool swipeDown, swipeDragging, swipeOut, swipeWheel;
        long lastWheelT;
        float swipeStartX, swipeRowW, swipeLastX;
        long swipeLastT;
        double swipeFlick; // px/s, smoothed
        StringFormat fmtLeft, fmtRight;
        bool noPresent;
        Rectangle prevDirty;
        readonly List<Hit> hits = new List<Hit>();
        readonly FrameClock clock = new FrameClock();
        readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>();

        // 120 Hz: a worker waits on the compositor (DwmFlush returns once per display refresh) and posts a
        // Step to the UI thread, so animation runs at the monitor's native rate instead of the ~64 Hz WinForms timer.
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmFlush();
        readonly System.Threading.ManualResetEventSlim gate = new System.Threading.ManualResetEventSlim(false);
        volatile bool animating, closing;
        int pendingFrame;

        Surface surface;
        bool wasBusy;
        Mode mode = Mode.Idle;
        DateTime until, lastHover = DateTime.MinValue;
        NotificationInfo current;
        string powerText;
        Color powerColor;
        bool powerInitialized, lastOnAc, lowShown, veryLowShown;
        string copyText;
        bool clipTab, focusTab;

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        // Spring-driven size of the pill.
        Spring springW = new Spring(IdleW), springH = new Spring(IdleH);
        double targetW = IdleW, targetH = IdleH;
        double curW { get { return springW.Value; } }
        double curH { get { return springH.Value; } }
        int frame;

        // ---------- user size ----------
        // Layout, drawing and hit rects stay in unscaled units; only the window, the surface and the pointer are converted.
        static IslandForm live;
        float shownScale = IslandCfg.Scale;
        static int WinW { get { return (int)Math.Ceiling(CanvasW * IslandCfg.Scale); } }
        static int WinH { get { return (int)Math.Ceiling(CanvasH * IslandCfg.Scale); } }
        new Point PointToClient(Point screenPoint)
        {
            Point p = base.PointToClient(screenPoint);
            float s = IslandCfg.Scale;
            return ToCard(new Point((int)Math.Floor(p.X / s), (int)Math.Floor(p.Y / s)));
        }
        static MouseEventArgs Unscaled(MouseEventArgs e)
        {
            float s = IslandCfg.Scale;
            return new MouseEventArgs(e.Button, e.Clicks, (int)Math.Floor(e.X / s), (int)Math.Floor(e.Y / s), e.Delta);
        }
        public static void RefreshSize()
        {
            IslandForm f = live;
            if (f == null || !f.IsHandleCreated || f.IsDisposed) return;
            try { f.BeginInvoke((Action)(() => { f.Reposition(); f.Redraw(); f.Wake(); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // User toggle (Settings > Menu Bar & Island, "@island on|off"). Off hides the pill and stops its timer; the vsync thread just idles.
        public static volatile bool Enabled = true;
        public static event Action EnabledChanged;
        public static void SetEnabled(bool on) { Enabled = on; var h = EnabledChanged; if (h != null) h(); }

        public void ApplyEnabled()
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (Enabled)
            {
                Reposition();
                if (!Visible) ShowFresh(); else Raise();
                if (!animating) { timer.Start(); }
            }
            else
            {
                mode = Mode.Idle; animating = moving = loopDrawn = false; if (vd != null) vd.Sleep(); timer.Stop();
                if (Visible) Hide();
            }
        }

        public IslandForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            SafeDrop.Attach(this); // file shelf

            Rectangle screen = TopBar.BarScreen().Bounds;
            live = this;
            Bounds = new Rectangle(screen.Left + (screen.Width - WinW) / 2, screen.Top, WinW, WinH);

            Feed.Arrived += OnNotification;
            DriveNotices.Start();
            Feed.Changed += () => { frame = 0; };

            timer.Interval = 50;
            timer.Tick += (s, e) => SlowTick();
            timer.Start();

            vd = new VsyncDriver(this, Step); // per-monitor vblank pacing (follows the monitor the island is on)
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x8; // layered, tool window, no-activate, topmost
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // Windows reports clipboard changes only while clipboard history is switched on.
        IntPtr clipListener;
        void SyncClipListener()
        {
            IntPtr want = ClipOn && IsHandleCreated ? Handle : IntPtr.Zero;
            if (want == clipListener) return;
            if (clipListener != IntPtr.Zero) RemoveClipboardFormatListener(clipListener);
            clipListener = want != IntPtr.Zero && AddClipboardFormatListener(want) ? want : IntPtr.Zero;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { SyncClipListener(); ClipSweep(); Application.ApplicationExit += (s, a) => ClipSweep(); SetCfg.Saved += k => { if (k == "island-clipboard") try { BeginInvoke((Action)SyncClipListener); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            // Warm up fonts, JIT and icon cache with an off-screen panel frame so the first hover doesn't hitch.
            try
            {
                Mode saved = mode; double w = springW.Value, h = springH.Value, tw = targetW, th = targetH;
                mode = Mode.Panel; springW.Value = 420; springH.Value = PanelHeight(); targetW = 420; targetH = springH.Value;
                noPresent = true; Redraw();
                // ...and once through the paths an opening and a close take: cached blit, effects only, half-closed pill.
                Redraw(true); Redraw(); PaintEffects(FxToggles | FxRings | FxShots);
                mode = Mode.Idle; springW.Value = 200; springH.Value = 120; targetW = IdleW; targetH = IdleH; Redraw();
                noPresent = false;
                mode = saved; springW.Value = w; springH.Value = h; targetW = tw; targetH = th;
                hits.Clear(); prevDirty = Rectangle.Empty; landed = false;
            }
            catch { noPresent = false; }
            Redraw();
            Raise();
        }

        VsyncDriver vd;
        double vsyncDt { get { return vd == null ? 1.0 / 60 : vd.Dt; } }

        // Something happened that may change what the island shows: the next frame is painted in full.
        void Wake() { landed = false; StartFrames(); }

        // Switches to vsync-driven frames until the motion settles.
        void StartFrames()
        {
            animating = true;
            timer.Stop();
            if (vd != null) { vd.Limit = 0; vd.Wake(); }
        }

        protected override void Dispose(bool disposing)
        {
            closing = true;
            if (vd != null) vd.Dispose();
            if (fx != null) fx.Dispose();
            if (disposing)
            {
                timer.Dispose();
                if (surface != null) surface.Dispose();
                DropContentCache();
            }
            base.Dispose(disposing);
        }

        // ---------- events ----------

        void OnNotification(NotificationInfo n)
        {
            IslandRules.Saw(n.App);
            if (ToastMirror.On) // top-right banner, alone or beside the Island pop
            {
                if (IslandRules.Listed(n) && IslandRules.Allows("notif"))
                    UpdateToast.Mirror(n, IconFor(n), () => { if (ActivateOwner(n)) Feed.Remove(n); });
                if (ToastMirror.Style != "both") return;
            }
            if (!Enabled || !NotifsOn || mode == Mode.Panel || !IslandRules.Listed(n) || !IslandRules.Allows("notif")) return;
            current = n;
            mode = Mode.Notif;
            until = DateTime.Now.AddSeconds(5.5);
            Wake();
        }

        public void ClosePanel()
        {
            if (mode != Mode.Panel) return;
            mode = Mode.Idle;
            Wake();
        }

        public void TogglePanel()
        {
            if (!Enabled) return;
            if (mode == Mode.Panel)
            {
                mode = Mode.Idle;
            }
            else
            {
                mode = Mode.Panel;
                if (ShelfOn && shelf.Count > 0 && ListedTabs().Contains("files")) { shelfTab = true; clipTab = focusTab = false; }
                Feed.Unread = 0;
                lastHover = DateTime.Now.AddSeconds(4); // stays open a while even if the cursor never enters
                popPending = PopAnim.On;
                PopAnim.Touch();
            }
            perf = PanelPerf.Begin(mode == Mode.Panel ? "bell open" : "bell close");
            Wake();
        }

        PanelPerf perf;

        void ShowPower(string text, Color color, double seconds)
        {
            if (mode == Mode.Panel || mode == Mode.Notif || !IslandRules.Allows("power")) return;
            powerText = text;
            powerColor = color;
            mode = Mode.Power;
            until = DateTime.Now.AddSeconds(seconds);
            Wake();
        }

        void CheckPower()
        {
            if (!SystemInfo.HasBattery) return;
            if (!powerInitialized)
            {
                powerInitialized = true;
                lastOnAc = SystemInfo.OnAc;
                return;
            }

            if (SystemInfo.OnAc != lastOnAc)
            {
                lastOnAc = SystemInfo.OnAc;
                if (IslandCfg.PowerPopOn) ShowPower(SystemInfo.OnAc ? "Charging  " + SystemInfo.BatteryPercent + "%" : "On Battery  " + SystemInfo.BatteryPercent + "%",
                    SystemInfo.OnAc ? Color.FromArgb(48, 209, 88) : Color.White, 3);
            }

            if (!SystemInfo.OnAc && SystemInfo.BatteryPercent <= 20 && !lowShown)
            {
                lowShown = true;
                if (IslandCfg.LowBatteryOn) ShowPower("Battery Low  " + SystemInfo.BatteryPercent + "%", Color.FromArgb(255, 69, 58), 4);
            }
            else if (SystemInfo.OnAc || SystemInfo.BatteryPercent > 25) lowShown = false;

            if (!SystemInfo.OnAc && SystemInfo.BatteryPercent <= 10 && !veryLowShown)
            {
                veryLowShown = true;
                if (PlusCfg.On("battery-10")) ShowPower("Battery Very Low  " + SystemInfo.BatteryPercent + "%", Color.FromArgb(255, 69, 58), 6);
            }
            else if (SystemInfo.OnAc || SystemInfo.BatteryPercent > 15) veryLowShown = false;
        }

        // ---------- state + spring ----------

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        DateTime lastRaise = DateTime.MinValue;
        Mode lastRaiseMode = Mode.Idle;

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Win32.RECT r);

        // Is a visible window above this one over the pill? Hidden helper windows and ones elsewhere on screen don't count:
        // moving above them every 40 ms cost about 4% of a core with the island doing nothing.
        bool Covered()
        {
            float s = IslandCfg.Scale;
            int x = Left + (int)((CanvasW - curW) / 2 * s) - 8, y = Top, w = (int)(curW * s) + 16, h = (int)((curH + 24) * s);
            var pill = new Rectangle(x, y, w, h);
            int n = 0;
            for (IntPtr other = GetWindow(Handle, 3); other != IntPtr.Zero && n < 500; other = GetWindow(other, 3), n++)
            {
                Win32.RECT r;
                if (IsWindowVisible(other) && GetWindowRect(other, out r) && pill.IntersectsWith(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom))) return true;
            }
            return false;
        }

        // The menu bar slots in under this window whenever something raises it, so it never covers the pill (0 = no island to stay under).
        internal static IntPtr BarCeiling
        {
            get
            {
                IslandForm f = live;
                if (f == null || f.IsDisposed || !f.IsHandleCreated) return IntPtr.Zero;
                IntPtr h = f.Handle;
                return IsWindowVisible(h) && (NativeMethods.GetWindowLong(h, -20) & 0x8) != 0 ? h : IntPtr.Zero;
            }
        }

        // The pill's stretch of the top edge: resting the pointer there is for the island, not the auto-hidden status bar.
        internal static bool OwnsTop(int screenX)
        {
            IslandForm f = live;
            if (f == null || f.IsDisposed || !f.Visible) return false;
            float s = IslandCfg.Scale;
            double x = f.Left + (CanvasW - f.curW) / 2 * s;
            return screenX >= x - 8 && screenX <= x + f.curW * s + 8;
        }

        // Keeps the island above every other window, including other topmost ones (the bar, panels, menus, fullscreen apps).
        void Raise()
        {
            if (!IsHandleCreated) return;
            lastRaise = DateTime.Now;
            if (!Covered()) return; // nothing visible is over the pill: no z-order churn
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0002 | 0x0001 | 0x0010 | 0x0200); // NOMOVE|NOSIZE|NOACTIVATE|NOOWNERZORDER
        }

        // Centred at the top of whichever display is the main one now.
        internal void Reposition()
        {
            Rectangle screen = TopBar.BarScreen().Bounds;
            IslandCfg.MonitorDpi = demoDs > 0 ? demoDs : Math.Max(1f, Dpi.Of(screen));
            tallCanvas = IslandStackRows.Requested > 4 ? (int)(screen.Height / IslandCfg.Scale) - 4 : 0;
            if (shownScale != IslandCfg.Scale || Height != WinH)
            {
                shownScale = IslandCfg.Scale; // monitor DPI or user size changed: rebuild the canvas
                DropContentCache();
                if (surface != null) { surface.Dispose(); surface = null; }
                prevDirty = Rectangle.Empty;
                if (Width != WinW || Height != WinH) base.Size = new System.Drawing.Size(WinW, WinH);
                frame = 0;
            }
            int left = screen.Left + (screen.Width - WinW) / 2;
            if (Left != left || Top != screen.Top) Location = new Point(left, screen.Top);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetCursorPos")] static extern bool CursorAt(out NativeMethods.POINT p);

        // The closed island at rest looks around (windows, battery, toasts) about 5 times a second. Each timer tick still
        // reads the pointer, so near the pill every tick is a full step and hover opens as fast as before.
        void SlowTick()
        {
            if (mode == Mode.Idle && !animating && landed && !dragDirty && frame >= 3 && Visible && IslandTime.Now - stepStart < 0.19 && !RestDue && !PointerNear())
            {
                if (loopDrawn && BarsOnly) PaintBars();
                return;
            }
            Step();
        }

        bool PointerNear()
        {
            NativeMethods.POINT p;
            if (!CursorAt(out p)) return true;
            float s = IslandCfg.Scale;
            double half = curW / 2 * s + 160, mid = Left + CanvasW / 2.0 * s;
            return p.X > mid - half && p.X < mid + half && p.Y >= Top - 20 && p.Y < Top + (TopY + curH) * s + 160;
        }

        void Step()
        {
            frame++;
            stepStart = IslandTime.Now;
            bool chores = !popping && ChoresDue(); // the bell fade owns the UI thread for its 0.2 s
            if (chores) Fullscreen.Update();
            if (Fullscreen.Active || IslandEntry.IsOpen || IslandSheet.TakesPill || ScreenCapture.Selecting) // the typing box takes the island's place
            {
                if (Visible) Hide(); // step aside for the fullscreen app; the slow timer keeps polling
                DropContentCache();
                animating = moving = false; if (vd != null) vd.Sleep();
                timer.Interval = Fullscreen.Active ? 250 : 80;
                timer.Start();
                return;
            }
            if (!Visible) ShowFresh();
            if (chores && (IslandTime.Now - lastPlace >= 0.8 || frame < 3)) { lastPlace = IslandTime.Now; Reposition(); }
            if (!popping && !editing && !tabMoving && (mode != lastRaiseMode || (DateTime.Now - lastRaise).TotalMilliseconds > 40)) { lastRaiseMode = mode; Raise(); }
            if (popPending) StartPop();
            if (popping) { StepPop(); if (popping) return; }
            if (chores && !editing && !tabMoving) { CheckPower(); CheckExtras(); TickFeatures(); CheckTools(); }

            NativeMethods.POINT p;
            NativeMethods.GetCursorPos(out p);
            Point local = PointToClient(new Point(p.X, p.Y));
            TabHover(local);
            var pill = new RectangleF((CanvasW - (float)curW) / 2f - 6, TopY - 4, (float)curW + 12, (float)curH + 8);
            bool hover = pill.Contains(local.X, local.Y);
            if (!ShelfOn) shelfTab = dropOver = false;
            if (!ClipOn && clips.Count > 0) ClipClear();
            if (mode != Mode.Panel) { openGroup = null; togDrag = scrubbing = false; }
            // Sliders follow the newest pointer position once per frame, however fast mouse messages arrive.
            if (togDrag) ToggleSlide(local.X);
            if (scrubbing && !gestureScrub) ScrubTo(local.X);
            bool dragging = togDrag || scrubbing;
            if (hover || swipeN != null || dragging) lastHover = DateTime.Now; // stay open while a row is being dragged
            bool wasIdle = mode == Mode.Idle;

            DateTime now = DateTime.Now;
            switch (mode)
            {
                case Mode.Panel:
                    if (!hover && (now - lastHover).TotalSeconds > 0.3) mode = Mode.Idle;
                    break;
                case Mode.Notif:
                case Mode.Power:
                case Mode.Copy:
                case Mode.Toast:
                    if (!HoldDisplayPop(hover) && !BtPairHold() && now > until && !hover && !popDragging && gesture != Gesture.Notif) mode = Mode.Idle;
                    break;
                case Mode.Timer:
                    TimerViewMode(hover, now);
                    break;
                case Mode.Idle:
                    if (hover && !gestureShut && compact == Compact.Timer && timerOn) { OpenTimerRunning(); lastHover = now; break; }
                    if (hover && !gestureShut)
                    {
                        mode = Mode.Panel;
                        shelfTab = ShelfOn && shelf.Count > 0 && ListedTabs().Contains("files"); // held files show first
                        if (shelfTab) clipTab = focusTab = false;
                        Feed.Unread = 0;
                        lastHover = now;
                    }
                    break;
            }

            
            if (bellOpen && mode != Mode.Panel)
            {
                bellOpen = false;
                if (mode == Mode.Idle && PopAnim.On && surface != null && !editing) { openGroup = null; StartPopClose(); return; } // (Wake has already cleared "landed")
            }

            // The panel picks its tab as it opens; doing that now (not on the next poll) avoids a resize a few frames in.
            if (mode == Mode.Panel && hubMode != mode) CheckHub();
            OpenOnAlerts();
            WatchTabs();
            switch (mode)
            {
                case Mode.Idle: targetW = CompactW; targetH = IdleH; break;
                case Mode.Notif: targetW = 440; targetH = NotifHeight(current); break;
                case Mode.Power: targetW = 280; targetH = 48; break;
                case Mode.Copy: targetW = 340; targetH = 48; break;
                case Mode.Toast: targetW = ToastWidth; targetH = ToastHeight; break;
                case Mode.Timer: TimerViewTarget(); break;
                default:
                    targetW = 420; targetH = PanelHeight();
                    break;
            }

            // Frame time: real time, evened out to the refresh interval (VsyncDriver.Frame).
            double dt;
            if (wasBusy)
            {
                double real = clock.Next();
                dt = vd == null ? real : vd.Frame(real);
            }
            else { clock.Reset(); dt = vsyncDt; } // first frame after idling

            double zeta = timerShape && (mode == Mode.Timer || mode == Mode.Idle) ? TimerZeta : Zeta;
            springW.Step(targetW, Omega, zeta, dt);
            springH.Step(targetH, Omega, zeta, dt);
            // The under-damped bounce must never shrink the pill below its idle size.
            if (springW.Value < IdleW) { springW.Value = IdleW; if (springW.Velocity < 0) springW.Velocity = 0; }
            if (springH.Value < IdleH) { springH.Value = IdleH; if (springH.Velocity < 0) springH.Velocity = 0; }

            if (!editing) UseRow(0);
            bool swipeBusy = StepSwipe(dt) | StepGesture(dt);
            // While the panel is changing size its content is drawn once and reused; the small entrance effects wait until it lands.
            bool sizing = mode == Mode.Panel && !(springW.IsSettled(targetW, 0.3) && springH.IsSettled(targetH, 0.3));
            if (editing && mode != Mode.Panel) ExitEdit();
            if (HoldDue()) EnterEdit();
            bool stackBusy = StepStack(dt);
            bool tabsBusy = StepTabs(dt);
            DemoTick();
            bool otherBusy = StepToast(dt) | StepShelf(dt) | StepClip(dt) | StepLenovo(dt) | StepTools(dt) | StepTimerView(dt);
            bool iconBusy = stackBusy || otherBusy;
            fxSliding = stackBusy || tabsBusy;
            bool cached = sizing && !iconBusy && !swipeBusy && !dragging && !dragDirty;
            int fx = cached ? 0 : (StepToggles(dt) ? FxToggles : 0) | (StepRings(dt) ? FxRings : 0) | (StepShots(dt) ? FxShots : 0);
            bool still = springW.IsSettled(targetW, 0.3) && springH.IsSettled(targetH, 0.3) && !swipeBusy;
            if (still) { springW.Snap(targetW); springH.Snap(targetH); }
            bool settled = still && !iconBusy && fx == 0 && !editing && !tabsBusy && demoStart < 0;
            wasBusy = !settled;
            // A panel at rest with only small effects moving repaints just those.
            bool effects = fx != 0 && mode == Mode.Panel && still && !iconBusy;

            // Only repaint when something changes: while moving, for looping effects, or while content is live.
            moving = !settled || dragging;
            bool dirty = dragDirty;
            dragDirty = false;
            // (A cache still held means the last frame was a blit: draw the resting frame live, which also frees it.)
            // The frame that lands is one more blit of the cache, so there is no full repaint between motion and effects.
            // The occasional refresh of clock and stats waits until the effects are over.
            effects &= !dirty && frame >= 3 && !LoopDue;
            bool slid = stackBusy && !otherBusy && (sliding || (landed && !dirty)) && still && mode == Mode.Panel && frame >= 3 && PaintStack();
            if (slid && dirty) dragDirty = true; // painted when the cards come to rest
            sliding = slid;
            if (editing)
            {
                StepEdit(dt);
                if (editing) { landed = still; PaintEdit(); }
                else Redraw();
            }
            else if (tabMoving) PaintTabs();
            else if (slid) { }
            else if (gesture == Gesture.Pending && landed && !dirty && still) { } // fingers down, direction not known yet: nothing to repaint
            else if (effects && landed) PaintEffects(fx);
            else if (effects && content != null) Redraw(true);
            else if (settled && !dirty && frame >= 3 && content == null && BarsOnly && !RestDue) PaintBars();
            // !landed: the springs can reach their target (or hit the idle clamp) in the very step that settles them, and
            // without this last paint the window keeps the in-between shape (an oval, or a wide strip behind the dot).
            else if (dirty || !settled || !landed || content != null || frame < 3 || LoopDue || RestDue) Redraw(cached);
            if (settled) { PrewarmSlides(); PrewarmTabs(); PrewarmEdit(); }
            if (perf != null) { perf.Frame(0); if (still) { perf.End(vsyncDt); perf = null; } }
            Pace(settled ? null : tabMoving ? "tabs" : editing ? EditKind() : slid ? "swipe" : cached ? "open/resize, cached" : mode == Mode.Idle ? "close" : effects ? "effects" : "content moving");
            // Only the playing bars move: repaint just them from the slow timer, about 30 times a second.
            if (settled && !dragging && loopDrawn && BarsOnly)
            {
                animating = false; if (vd != null) vd.Sleep();
                timer.Interval = 30;
                timer.Start();
                return;
            }
            if (!settled || dragging || loopDrawn) // motion, a slider drag or a looping effect keeps vsync frames running
            {
                if (!animating) StartFrames(); // hover/notification started motion from the slow timer: hand over to vsync
                if (vd != null) vd.Limit = 0; // every refresh of its monitor, looping effects too (owner's choice)
                return;
            }
            animating = false; if (vd != null) vd.Sleep();
            // Resolve icons for the rows the panel will show while nothing is moving, so opening never stalls on a shell lookup.
            if (mode == Mode.Idle)
                for (int i = 0, n = Math.Min(3, Feed.History.Count); i < n; i++)
                    if (!iconCache.ContainsKey((Feed.History[i].AppId ?? Feed.History[i].App) ?? "")) { IconFor(Feed.History[i]); break; }
            timer.Interval = mode == Mode.Idle ? 40 : 60;
            timer.Start();
        }

        bool StepSwipe(double dt)
        {
            bool busy = false;
            if (swipeDown && swipeWheel && (System.Diagnostics.Stopwatch.GetTimestamp() - lastWheelT) / (double)System.Diagnostics.Stopwatch.Frequency > 0.12)
                ReleaseSwipe(); // no wheel events for a moment: the fingers lifted
            if (swipeN != null)
            {
                if (swipeDown) busy = swipeDragging; // following the cursor
                else
                {
                    swipeX.Step(swipeOut ? swipeDir * swipeRowW * 1.15 : 0, 24, 1.0, dt);
                    if (swipeOut && Math.Abs(swipeX.Value) >= swipeRowW * 0.95)
                    {
                        NotificationInfo n = swipeN;
                        int index = swipeIndex;
                        swipeN = null;
                        swipeX.Snap(0);
                        if (swipeDir > 0 && IslandRules.SnoozeOn && demoRows == null) IslandRules.Snooze(n.App, 60); else NotifRemove(n);
                        shiftFrom = index; // rows that were below it start one row lower and glide up
                        rowShift.Value = RowHeight(n);
                        rowShift.Velocity = 0;
                        busy = true;
                    }
                    else if (!swipeOut && swipeX.IsSettled(0, 0.3)) { swipeN = null; swipeX.Snap(0); dragDirty = true; } // paint it home
                    else busy = true;
                }
            }
            if (!rowShift.IsSettled(0, 0.3)) { rowShift.Step(0, 22, 1.0, dt); busy = true; }
            else if (rowShift.Value != 0) { rowShift.Snap(0); dragDirty = true; }
            return busy;
        }

        float IdleYOff() { float open = (float)Math.Max(0, Math.Min(1, (curH - IdleH) / 60.0)); float s = IslandCfg.Scale; return (float)(Math.Round(Math.Max(0, (TopBar.BarHeight - 1 - IdleH * s) / 2.0) * (1 - open)) / s); }

        int PanelHeight()
        {
            if (editing) return gallery ? GalleryHeight : EditHeight;
            if (tabMoving) return (int)Math.Round(tabHeldH); // the panel keeps its height while the pages move
            return HeaderH + InsertHeight() + ToggleH + TabH + BodyH + IslandTheme.CardInset - 2 - StackSaved + RowsExtra(); // one size for every card, plus wrapped messages
        }

        // ---------- drawing ----------

        // "cached": the panel is only changing size, so its content is blitted from the cache instead of drawn.
        void Redraw(bool cached = false)
        {
            if (!IsHandleCreated) return;
            if (surface == null) surface = IslandCfg.NewSurface(WinW, WinH);
            float us = IslandCfg.Scale;
            double paintStart = IslandTime.Now;
            loopDrawn = false;
            barsRect = RectangleF.Empty;

            bool wasLanded = landed;
            landed = springW.Value == targetW && springH.Value == targetH;
            if (landed && !wasLanded) prevDirty = Rectangle.Empty; // landing repaints the whole window: nothing stale survives a state change
            if (cached)
            {
                double drawing = IslandTime.Now;
                CacheContent(us); // fills the hit rects too, only when the content changed
                if (IslandTime.Now - drawing > vsyncDt) clock.Reset(); // drawing it is not motion time: the pill must not leap next frame
            }
            else { DropContentCache(); ClearHits(); }
            int blend = 0;
            float grow = 1; // how far the pill has opened towards its target, 0-1 (drives the content's fade and scale)
            Rectangle reveal = Rectangle.Empty, solid = Rectangle.Empty;
            // Clear only where the pill is now or was last frame (plus shadow margin), not the whole canvas.
            var now = Rectangle.Ceiling(new RectangleF((CanvasW - (float)curW) / 2f - 12, TopY - 4, (float)curW + 24, (float)curH + 20 + IdleYOff()));
            Rectangle dirty = prevDirty.IsEmpty ? new Rectangle(0, 0, CanvasW, CanvasH) : Rectangle.Union(prevDirty, now);
            prevDirty = now;
            Rectangle pixels = Rectangle.Ceiling(new RectangleF(dirty.X * us, dirty.Y * us, dirty.Width * us, dirty.Height * us));
            KeepGhost(us); // before the clear: the surface still holds the last frame
            bool shrinking = false; // closing a panel: its inner block is filled black after GDI+ ("closing" is the form's disposed flag)
            using (Graphics g = surface.BeginRegion(pixels))
            {
                g.ScaleTransform(us, us);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;

                var pill = new RectangleF((CanvasW - (float)curW) / 2f, TopY + IdleYOff(), (float)curW, (float)curH);
                if (mode == Mode.Idle && curW < IdleW + 1.5 && curH < IdleH + 1.5) pill = new RectangleF((CanvasW - IdleW) / 2, TopY + IdleYOff(), IdleW, IdleH); // exact pixel-aligned circle
                if (landed) // at rest: snap the edges to whole device pixels so the pill is razor sharp at any DPI
                {
                    float l = (float)Math.Round(pill.Left * us), t = (float)Math.Round(pill.Top * us), r = (float)Math.Round(pill.Right * us), b = (float)Math.Round(pill.Bottom * us);
                    pill = RectangleF.FromLTRB(l / us, t / us, r / us, b / us);
                }
                float radius = Math.Min(pill.Height / 2f, corner); // a true capsule while short; continuous through every morph

                if (cached && !IdleGhost)
                {
                    // Well inside the corners and rim: painted after GDI+ in one pass with the content (BlendContent).
                    float corner = radius * 1.3f + 2;
                    solid = Rectangle.FromLTRB((int)Math.Ceiling((pill.Left + 3) * us), (int)Math.Ceiling((pill.Top + corner) * us),
                        (int)Math.Floor((pill.Right - 3) * us), (int)Math.Floor((pill.Bottom - corner) * us));
                    solid.Intersect(pixels);
                    if (solid.Width <= 4 || solid.Height <= 4) solid = Rectangle.Empty;
                }
                // Closing: the same for the block under the compact content, so a shrinking panel keeps up with the display.
                shrinking = !cached && !IdleGhost && mode == Mode.Idle && !timerShape && curH > IdleH + 60;
                if (shrinking)
                {
                    float corner = radius * 1.3f + 2;
                    solid = Rectangle.FromLTRB((int)Math.Ceiling((pill.Left + 3) * us), (int)Math.Ceiling((pill.Top + Math.Max(corner, (float)IdleH + 4)) * us),
                        (int)Math.Floor((pill.Right - 3) * us), (int)Math.Floor((pill.Bottom - corner) * us));
                    solid.Intersect(pixels);
                    if (solid.Width <= 4 || solid.Height <= 4) solid = Rectangle.Empty;
                }

                if (!IdleGhost)
                using (GraphicsPath path = Continuous(pill, radius))
                {
                    GraphicsState whole = g.Save();
                    if (!solid.IsEmpty)
                        using (var hole = new Region(RectangleF.FromLTRB((solid.Left + 1) / us, (solid.Top + 1) / us, (solid.Right - 1) / us, (solid.Bottom - 1) / us))) g.ExcludeClip(hole);

                    // Faint shadow so the pill separates from dark wallpapers.
                    // Strength follows how open the pill is, so it fades in/out instead of popping.
                    float open = (float)Math.Max(0, Math.Min(1, (curW - IdleW) / 100.0));
                    int shadowA = (int)(22 * open);
                    if (shadowA > 0 && !TimerEdged) // the timer island has a hard edge, no halo
                        using (var sb = new SolidBrush(Color.FromArgb(shadowA, 0, 0, 0)))
                            for (int i = 2; i >= 2; i--)
                            {
                                RectangleF s = pill;
                                s.Inflate(i * 2f, i * 2f);
                                s.Offset(0, i);
                                using (GraphicsPath sp = Continuous(s, radius + i * 2f))
                                    g.FillPath(sb, sp);
                            }

                    using (var fill = new SolidBrush(Color.Black))
                        g.FillPath(fill, path);
                    DrawHubGlow(g, pill, radius);
                    g.Restore(whole);

                    // Content fades in as the pill opens, and is clipped to the pill.
                    float alpha = mode == Mode.Idle && compact == Compact.None ? 1f - Math.Min(1f, open)
                        : (float)Math.Max(0, Math.Min(1, (curW - IdleW) / Math.Max(1, targetW - IdleW)));
                    grow = alpha;
                    alpha *= alpha;

                    // Lay content out on the final (target) rect and let the moving pill reveal it: text no longer
                    // slides and re-rasterises at fractional offsets every frame.
                    float lw = mode == Mode.Idle ? (float)curW : (float)targetW, lh = mode == Mode.Idle ? (float)curH : (float)targetH;
                    if (mode == Mode.Idle && lh > IdleH + 1) // closing: compact content stays pill-sized (never panel-high art and bars) and fades in as the pill arrives. IdleH, not targetH: the first frame still holds the panel's target
                    { alpha *= (float)Math.Max(0, 1 - (curH - IdleH) / (2 * IdleH)); lh = (float)IdleH; }
                    var layout = new RectangleF((float)Math.Round((CanvasW - lw) / 2f), TopY + IdleYOff(), (float)Math.Round(lw), (float)Math.Round(lh));
                    if (cached)
                    {
                        blend = (int)(alpha * 255);
                        reveal = Rectangle.Round(new RectangleF((pill.X + 1) * us, (pill.Y + 1) * us, (pill.Width - 2) * us, (pill.Height - 2) * us));
                    }
                    else
                    {
                        g.SetClip(RectangleF.Inflate(pill, -1f, -1f));
                        if (timerShape && (mode == Mode.Timer || mode == Mode.Idle))
                        {
                            if (mode == Mode.Idle) DrawContent(g, layout, (int)(alpha * 255));
                            DrawTimerView(g, pill, us);
                        }
                        else if (mode != Mode.Idle && grow < 0.995f) // pop-ups swell into place with the pill
                        {
                            float k = 0.85f + 0.15f * grow, cx = pill.Left + pill.Width / 2f, cy = pill.Top + pill.Height / 2f;
                            var st = g.Save();
                            g.TranslateTransform(cx, cy); g.ScaleTransform(k, k); g.TranslateTransform(-cx, -cy);
                            DrawContent(g, layout, (int)(alpha * 255));
                            g.Restore(st);
                        }
                        else DrawContent(g, layout, (int)(alpha * 255));
                        g.ResetClip();
                        if (TimerEdged) DrawTimerEdge(g, pill, radius);
                    }
                }
            }
            if (shrinking && !solid.IsEmpty) surface.OverBlack(null, Point.Empty, solid, 0); // before the ghost fades over it
            if (!cached && !IdleGhost) DrawGhost(new RectangleF((CanvasW - (float)curW) / 2f, TopY + IdleYOff(), (float)curW, (float)curH), Math.Min((float)curH / 2f, corner), us);
            if (cached) BlendContent(reveal, solid, (int)Math.Round(IdleYOff() * us), (byte)blend, grow); // after GDI+ has let go of the surface
            // The closed pill stays solid black; as it opens it turns into dark glass over the live blur.
            var shell = new RectangleF((CanvasW - (float)curW) / 2f, TopY + IdleYOff(), (float)curW, (float)curH);
            IslandGlass.Apply(this, surface, shell, Math.Min(shell.Height / 2f, corner), timerShape && mode != Mode.Panel ? 0 : (curH - IdleH) / 60.0, us); // the timer card stays solid black
            if (fx != null)
            {
                if (Math.Abs(curW - targetW) > 1 || Math.Abs(curH - targetH) > 1) fx.DropFade(); // the pill's own morph is the transition
                fx.Apply(surface, us, pixels);
            }
            if (!noPresent) surface.Present(Handle, Left, Top, 255, pixels);
            lastPaint = IslandTime.Now;
            paintCost = frameCost = lastPaint - paintStart;
        }

        static Color A(Color c, int alpha) { return Color.FromArgb(Math.Max(0, Math.Min(255, c.A * alpha / 255)), c); }

        void DrawContent(Graphics g, RectangleF pill, int alpha)
        {
            if (alpha < 6) return;
            if (mode != Mode.Panel) pill.X += (float)gestureX.Value; // a popup being swiped away
            if (IsPopup && gestureX.Value < 0) alpha = (int)(alpha * Math.Max(0, 1 + gestureX.Value / Math.Max(1, targetW))); // fading as it leaves
            if (alpha < 6) return;
            if (fmtLeft == null)
            {
                fmtLeft = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                fmtRight = new StringFormat(fmtLeft) { Alignment = StringAlignment.Far };
            }
            StringFormat left = fmtLeft, right = fmtRight;
            // Grayscale grid-fit AA: ClearType showed colour fringes on the layered window.
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            Color white = A(Color.White, alpha), gray = A(Color.FromArgb(150, 255, 255, 255), alpha);

            using (var wb = new SolidBrush(white))
            using (var gb = new SolidBrush(gray))
            {
                switch (mode)
                {
                    case Mode.Idle:
                        if (PrivacyActive && !RecLive) DrawPrivacy(g, pill);
                        else if (DrawCompact(g, pill, alpha)) break;
                        else if (MediaCardOn && Feed.Media != null) DrawEqualizer(g, pill, wb, left);
                        else if (ShelfOn && shelf.Count > 0) DrawShelfCount(g, pill, wb);
                        if (compact == Compact.None) DrawIdleTools(g, pill);
                        break;
                    case Mode.Notif:
                        if (current != null) DrawNotification(g, pill, current, wb, gb, left, 0, alpha, true);
                        break;
                    case Mode.Power:
                        DrawPower(g, pill, alpha, left);
                        break;
                    case Mode.Copy:
                        DrawCopy(g, pill, wb, gb, alpha);
                        break;
                    case Mode.Toast:
                        DrawToast(g, pill, wb, gb, alpha);
                        break;
                    case Mode.Timer: break; // DrawTimerView
                    default:
                        DrawPanel(g, pill, wb, gb, left, right, alpha);
                        break;
                }
            }
        }

        void DrawEqualizer(Graphics g, RectangleF pill, Brush brush, StringFormat left)
        {
            bool playing = Feed.Media.Playing;
            if (playing) loopDrawn = true;
            double t = IslandTime.Now / 0.18;
            float x0 = pill.Left + (pill.Width - 15) / 2f;
            for (int i = 0; i < 4; i++)
            {
                float h = playing ? 4 + (float)(8 * Math.Abs(Math.Sin(t + i * 1.4))) : 4;
                g.FillRectangle(Brushes.White, x0 + i * 4, pill.Top + (pill.Height - h) / 2, 3, h);
            }
        }

        // Date and time on the left, battery ring on the right.
        void DrawHeader(Graphics g, RectangleF pill, Brush white, Brush gray, StringFormat left, int alpha)
        {
            g.DrawStringAA(DateTime.Now.ToString("h:mm"), bigFont, white, new RectangleF(pill.Left + 22, pill.Top + 6 * Ds, 90 * Ds, 30 * Ds), left);
            g.DrawStringAA(DateTime.Now.ToString("ddd, d MMM"), nameFont, gray, new RectangleF(pill.Left + 24, pill.Top + 6 * Ds + 30 * Ds, 170 * Ds, 16 * Ds), left);

            if (SystemInfo.HasBattery)
                DrawHeaderBattery(g, pill.Right - 18, pill.Top, SystemInfo.BatteryPercent, SystemInfo.OnAc || SystemInfo.Charging, SystemInfo.Saver, alpha);
            else
                using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawStringAA("AC", nameFont, gray, new RectangleF(pill.Right - 70, pill.Top, 48, HeaderH), sf);
        }

        void DrawMediaPeek(Graphics g, RectangleF pill, float y, Brush white, Brush gray, StringFormat left, int alpha)
        {
            MediaInfo m = Feed.Media;
            float h = MediaH, art = 34 * Ds, ax = pill.Left + 16, ay = pill.Top + y + (h - art) / 2f;
            var ar = new Rectangle((int)ax, (int)ay, (int)art, (int)art);
            using (var path = Layered.RoundedRect(ar, (int)(8 * Ds)))
            {
                Bitmap bmp = m.Art;
                if (bmp != null)
                {
                    var st = g.Save();
                    g.SetClip(path, System.Drawing.Drawing2D.CombineMode.Intersect);
                    var ia = new ImageAttributes();
                    ia.SetColorMatrix(new ColorMatrix { Matrix33 = alpha / 255f });
                    g.DrawImage(bmp, ar, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                    g.Restore(st);
                }
                else
                {
                    using (var fb = new SolidBrush(A(Color.FromArgb(46, 255, 255, 255), alpha))) g.FillPath(fb, path);
                    var cen = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawStringAA("\u266B", bodyFont, white, new RectangleF(ar.X, ar.Y, ar.Width, ar.Height + 1), cen);
                }
            }
            float tx = ax + art + 10 * Ds, bw = 3 * 30 * Ds - 6, tw = pill.Right - tx - bw - 18;
            g.DrawStringAA(m.Title ?? "", bodyFont, white, new RectangleF(tx, pill.Top + y + h / 2f - 17 * Ds, tw, 17 * Ds), left);
            g.DrawStringAA(m.Artist ?? "", nameFont, gray, new RectangleF(tx, pill.Top + y + h / 2f, tw, 16 * Ds), left);

            hits.Add(new Hit { Rect = Rectangle.Round(new RectangleF(ax, ay, tx + tw - ax, art)), Click = () => ExpandCard("media"), Expands = "media" }); // the full view's cover opens the app

            float bx = pill.Right - 14 - bw, by = pill.Top + y + h / 2f;
            DrawMediaButton(g, bx, by, 0, alpha, MediaFeed.Previous);
            DrawMediaButton(g, bx + 30 * Ds, by, m.Playing ? 1 : 2, alpha, MediaFeed.TogglePlayPause);
            DrawMediaButton(g, bx + 60 * Ds, by, 3, alpha, MediaFeed.Next);
        }
        // kind: 0 previous, 1 pause, 2 play, 3 next
        void DrawMediaButton(Graphics g, float cx, float cy, int kind, int alpha, Action click)
        {
            hits.Add(new Hit { Rect = new Rectangle((int)cx, (int)(cy - 15 * Ds), (int)(30 * Ds), (int)(30 * Ds)), Click = click });
            string[] symbol = { "backward", "pause", "play", "forward" };
            IslandGlyphs.DrawSharp(g, symbol[Math.Max(0, Math.Min(3, kind))], cx + 15 * Ds, cy, 0.85f, A(Color.White, alpha));
        }

        // What a notification shows: the sender's avatar for a chat or mail message, else the app's icon.
        Bitmap IconFor(NotificationInfo n)
        {
            ChatAvatars.Ready = PhotoReady;
            Bitmap app = AppIconFor(n);
            return ChatAvatars.For(n, app) ?? app;
        }

        // The app's own icon (icon pack first, then the shell's icon for its AppUserModelID); cached.
        Bitmap AppIconFor(NotificationInfo n)
        {
            string key = (n.AppId ?? n.App) ?? "";
            Bitmap bmp;
            if (iconCache.TryGetValue(key, out bmp)) return bmp;
            bmp = null;
            try
            {
                string id = n.AppId;
                if (Pwa.IsWebAppId(id) && IconChoice.Mode(Pwa.TargetFor(id), n.App) != "pack") bmp = Pwa.IconForId(id, n.App); // web apps keep their own icon
                else if (IconPack.Enabled) bmp = IconPack.ForName(n.App);
                if ((bmp == null || ShellIcons.IsBlank(bmp)) && !string.IsNullOrEmpty(id))
                {
                    bool isPath = id.IndexOf(':') == 1 || id.StartsWith("\\\\") || id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                    bmp = isPath ? ShellIcons.Load(id, 128) : ShellIcons.Load(ShellIcons.AppsFolderPrefix + id, 128);
                    if (ShellIcons.IsBlank(bmp) && !isPath) bmp = ShellIcons.Load(id, 128);
                }
                if (bmp != null && ShellIcons.IsBlank(bmp)) bmp = null;
                if (bmp == null) bmp = ShellIcons.Generic(n.App, 128);
            }
            catch { try { bmp = ShellIcons.Generic(n.App, 128); } catch { bmp = null; } }
            iconCache[key] = bmp;
            return bmp;
        }

        static Color AppColor(string app)
        {
            int hash = 17;
            foreach (char c in app ?? "") hash = hash * 31 + c;
            Color[] palette =
            {
                Color.FromArgb(10, 132, 255), Color.FromArgb(48, 209, 88), Color.FromArgb(255, 159, 10),
                Color.FromArgb(191, 90, 242), Color.FromArgb(255, 69, 58), Color.FromArgb(100, 210, 255)
            };
            return palette[Math.Abs(hash) % palette.Length];
        }

        // Draws one notification: colored initial badge, app name, title, body.

        // GDI+ DrawString does no font fallback, so emoji came out as blanks/boxes. Draw emoji runs with Segoe UI Emoji.
        readonly System.Collections.Generic.Dictionary<float, Font> emojiFonts = new System.Collections.Generic.Dictionary<float, Font>();
        static bool IsEmojiAt(string s, int i)
        {
            char c = s[i];
            if (char.IsSurrogate(c)) return true;
            return c == '\u200D' || c == '\uFE0F' || (c >= '\u2190' && c <= '\u2BFF') || c == '\u00A9' || c == '\u00AE' || c == '\u3030' || c == '\u303D' || c == '\u3297' || c == '\u3299' || c == '\u203C' || c == '\u2049' || c == '\u2122' || c == '\u2139';
        }
        void DrawRich(Graphics g, string text, Font font, Brush brush, RectangleF r, StringFormat fmt)
        {
            if (string.IsNullOrEmpty(text)) return;
            bool any = false;
            for (int i = 0; i < text.Length; i++) if (IsEmojiAt(text, i)) { any = true; break; }
            if (!any) { g.DrawStringAA(text, font, brush, r, fmt); return; }
            Font ef;
            if (!emojiFonts.TryGetValue(font.Size, out ef)) { ef = Typography.SystemFont("Segoe UI Emoji", font.Size, FontStyle.Regular, font.Unit); emojiFonts[font.Size] = ef; }
            float x = r.Left;
            int pos = 0;
            while (pos < text.Length && x < r.Right)
            {
                bool em = IsEmojiAt(text, pos);
                int end = pos;
                while (end < text.Length && IsEmojiAt(text, end) == em) end++;
                string run = text.Substring(pos, end - pos);
                Font f = em ? ef : font;
                float w = g.MeasureString(run, f, PointF.Empty, StringFormat.GenericTypographic).Width + (em ? 2 : 0);
                g.DrawStringAA(run, f, brush, new RectangleF(x, r.Top, r.Right - x, r.Height), fmt);
                x += w;
                pos = end;
            }
        }

        void DrawNotification(Graphics g, RectangleF pill, NotificationInfo n, Brush white, Brush gray, StringFormat left, float yOffset, int alpha, bool large)
        {
            if (large) { DrawLargeNotification(g, pill, n, white, left, alpha); return; }
            const float d = 34;
            float cx = pill.Left + 16, cy = pill.Top + yOffset + 6;
            Bitmap icon = IconFor(n);
            if (icon != null)
            {
                var ia = new ImageAttributes();
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = alpha / 255f });
                g.DrawImage(icon, new Rectangle((int)cx, (int)cy, (int)d, (int)d), 0, 0, icon.Width, icon.Height, GraphicsUnit.Pixel, ia);
            }
            else
            {
                using (var badge = new SolidBrush(A(AppColor(n.App), alpha)))
                    g.FillEllipse(badge, cx, cy, d, d);
                string initial = string.IsNullOrEmpty(n.App) ? "!" : n.App.Substring(0, 1).ToUpperInvariant();
                var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawStringAA(initial, boldFont, white, new RectangleF(cx, cy, d, d + 1), center);
            }

            float tx = cx + d + 12, tw = pill.Right - tx - 16;
            {
                DrawRich(g, n.Title, boldFont, white, new RectangleF(tx, pill.Top + yOffset + 3, tw - 60, 22), left);
                DrawRich(g, n.Body.Length > 0 ? n.Body : n.App, nameFont, gray, new RectangleF(tx, pill.Top + yOffset + 25, tw - 60, 18), left);
            }
        }

        // Expanded island: date/time + battery ring, media controls, notifications with icons, Clear pill.
        void DrawPanel(Graphics g, RectangleF pill, Brush white, Brush gray, StringFormat left, StringFormat right, int alpha)
        {
            DrawHeader(g, pill, white, gray, left, alpha);
            float y = HeaderH;
            y += DrawInserts(g, pill, y, white, gray, alpha);

            if (TogglesOn) { DrawToggles(g, pill, y, alpha); y += ToggleH; }
            DrawTabs(g, pill, y, white, gray, alpha);
            y += TabH;
            DrawTabBody(g, pill, y, white, gray, left, right, alpha);
        }

        // Everything under the tab pill (also drawn into the cached layers the tab swipe moves).
        void DrawTabBody(Graphics g, RectangleF pill, float y, Brush white, Brush gray, StringFormat left, StringFormat right, int alpha)
        {
            if (cardTab != null && CurrentTab == cardTab) { DrawCardTab(g, pill, y, white, gray, alpha); return; }
            if (shelfTab || focusTab || clipTab || (appsTab && AppsTabOn))
            {
                int body = BodyH;
                DrawTile(g, new RectangleF(pill.Left + IslandTheme.CardInset - (float)gestureX.Value, pill.Top + y, pill.Width - 2 * IslandTheme.CardInset, body - 2), alpha);
                RectangleF inner = RectangleF.Inflate(pill, -6, 0);
                if (shelfTab) DrawShelf(g, inner, y + Math.Max(4, (body - ShelfHeight()) / 2), white, gray, alpha);
                else if (focusTab) DrawFocus(g, inner, y + 4 * Ds, white, gray, alpha);
                else if (clipTab) DrawClipboard(g, inner, y + (clips.Count == 0 ? (body - 28) / 2 : 6), white, gray, alpha);
                else DrawApps(g, inner, y + Math.Max(4, (body - AppsHeight()) / 2), white, gray, alpha);
                return;
            }

            if (editing) return; // the card list is composited over this (PaintEdit)
            DrawFeatures(g, pill, ref y, white, gray, left, alpha);
            List<NotificationInfo> list = FitRows(NotifRows());
            if (list.Count == 0)
            {
                if (IslandStack.On ? IslandStack.Shown().Count > 0 : MediaCardOn && Feed.Media != null) return;
                DrawTile(g, new RectangleF(pill.Left + IslandTheme.CardInset - (float)gestureX.Value, pill.Top + y, pill.Width - 2 * IslandTheme.CardInset, Math.Max(28, BodyH - 2 - HubHomeHeight())), alpha);
                y += Math.Max(0, (BodyH - HubHomeHeight() - 28) / 2);
                var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawStringAA(NotifsOn ? "No notifications" : "Notifications are off", bodyFont, gray, new RectangleF(pill.Left, pill.Top + y, pill.Width, 28), center);
                return;
            }

            int rows = list.Count;
            for (int i = 0; i < rows; i++)
            {
                NotificationInfo n = list[i];
                float shift = i >= shiftFrom ? (float)rowShift.Value : 0;
                float ry = y + shift;
                int rh = RowHeight(n);
                y += rh;
                rowRects.Add(new RowRect { Rect = new Rectangle((int)pill.Left, (int)(pill.Top + ry), (int)pill.Width, rh), N = n, Index = i });

                // Each row is one unit (background, icon, text, time); a swiped one slides and uncovers "Clear".
                float ox = n == swipeN ? (float)swipeX.Value : 0;
                var tile = new RectangleF(pill.Left + IslandTheme.CardInset - (float)gestureX.Value, pill.Top + ry, pill.Width - 2 * IslandTheme.CardInset, rh - IslandTheme.CardInset);
                if (ox != 0) DrawClearAction(g, tile, ox, alpha);
                tile.X += ox;
                // A row on its way out fades as it slides.
                int ra = n == swipeN && swipeOut ? (int)(alpha * Math.Max(0, 1 - Math.Abs(ox) / Math.Max(1f, swipeRowW))) : alpha;
                DrawRowTile(g, tile, ra);
                RectangleF moved = pill;
                moved.X += ox;
                using (var rw = new SolidBrush(A(Color.White, ra)))
                using (var rg = new SolidBrush(A(Color.FromArgb(150, 255, 255, 255), ra)))
                    DrawPlainRow(g, moved, n, ra == alpha ? white : rw, ra == alpha ? gray : rg, left, right, ry);
                DrawGroupBadge(g, moved.Left + IslandTheme.CardInset + 10 + 30 * Ds, pill.Top + ry + (rh - IslandTheme.CardInset - 30 * Ds) / 2f, GroupCount(n), ra);
            }
            y += shiftFrom <= rows ? (float)rowShift.Value : 0;

            // Quiet text button
            var clear = new Rectangle((int)(pill.Left + pill.Width / 2 - 45 * Ds), (int)(pill.Top + y), (int)(90 * Ds), (int)(24 * Ds));
            bool less = openGroup != null;
            hits.Add(new Hit { Rect = clear, Click = less ? (Action)(() => openGroup = null) : Feed.ClearAll });
            var mid = new StringFormat(left) { Alignment = StringAlignment.Center };
            g.DrawStringAA(less ? "Show less" : "Clear", nameFont, gray, new RectangleF(clear.Left, clear.Top, clear.Width, clear.Height), mid);
        }

        // One plain line: title on the left, time on the right.
        void DrawPlainRow(Graphics g, RectangleF pill, NotificationInfo n, Brush white, Brush gray, StringFormat left, StringFormat right, float ry)
        {
            // App icon, then the title with "App: preview" under it, and the time on the right.
            float top = pill.Top + ry, h = RowHeight(n) - IslandTheme.CardInset, d = 30 * Ds, ix = pill.Left + IslandTheme.CardInset + 10, iy = top + (h - d) / 2f;
            Bitmap icon = IconFor(n);
            if (icon != null)
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = ((SolidBrush)white).Color.A / 255f });
                    g.DrawImage(icon, Rectangle.Round(new RectangleF(ix, iy, d, d)), 0, 0, icon.Width, icon.Height, GraphicsUnit.Pixel, ia);
                }
            else
            {
                using (var badge = new SolidBrush(AppColor(n.App))) g.FillEllipse(badge, ix, iy, d, d);
                var c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawStringAA(string.IsNullOrEmpty(n.App) ? "!" : n.App.Substring(0, 1).ToUpperInvariant(), boldFont, white, new RectangleF(ix, iy, d, d + 1), c);
            }
            // A picture sits at the far right, and the time moves in to make room for it.
            Bitmap shot = NotifPhotos.Get(n.Image, PhotoReady);
            float edge = pill.Right - IslandTheme.CardInset - 10, end = edge - (shot == null ? 0 : d + 8);
            if (shot != null) NotifPhotos.Draw(g, shot, new RectangleF(edge - d, iy, d, d), 7 * Ds, ((SolidBrush)white).Color.A);
            float tx = ix + d + 10, tw = end - 70 * Ds - tx;
            bool photo = NotifPhotos.IsPhotoOnly(n);
            string sub = photo ? "Photo" : OneLine(string.IsNullOrEmpty(n.Body) ? n.App : n.App + ": " + n.Body);
            // Line boxes come from the fonts themselves, so neither line is ever clipped at any DPI.
            float th = (float)Math.Ceiling(bodyFont.GetHeight(g)) + 2, sh = (float)Math.Ceiling(nameFont.GetHeight(g)) + 2, ly = top + (RowH - IslandTheme.CardInset - th - sh) / 2f;
            RowText wrapped = RowWrap(n);
            DrawRich(g, OneLine(n.Title), bodyFont, white, new RectangleF(tx, ly, tw, th), left);
            float mark = photo ? 18 * Ds : 0;
            if (photo) IslandSharp.Stack(g, "photo", tx + 7 * Ds, ly + th + sh / 2f, 0.6f * Ds, ((SolidBrush)gray).Color);
            if (wrapped.Lines < 2) DrawRich(g, sub, nameFont, gray, new RectangleF(tx + mark, ly + th, tw - mark, sh), left);
            else
                using (var wrap = new StringFormat(StringFormat.GenericTypographic))
                {
                    wrap.Trimming = StringTrimming.EllipsisWord;
                    wrap.FormatFlags = StringFormatFlags.LineLimit;
                    g.DrawStringAA(wrapped.Sub, wrapped.Font, gray, new RectangleF(tx, ly + th, end - tx, wrapped.Lines * wrapped.Line + 2), wrap);
                }
            g.DrawStringAA(n.Time.ToString("h:mm tt"), nameFont, gray, new RectangleF(end - 70 * Ds, wrapped.Lines < 2 ? top : ly, 70 * Ds, wrapped.Lines < 2 ? h : th), right); // beside the title once the message wraps
        }
        float swipeRaw; // wheel travel before the rubber band
        // Rightwards means snooze; with snooze off there is nothing that way, so the row only gives a little.
        static float RowOffset(float x) { return x > 0 && !IslandRules.SnoozeOn ? Rubber(x, 60) : x; }

        // The red action behind a swiped row: it fills what the row has uncovered.
        void DrawClearAction(Graphics g, RectangleF tile, float ox, int alpha)
        {
            float w = Math.Min(tile.Width, Math.Abs(ox) - 6);
            if (w < 2) return;
            var r = new RectangleF(ox < 0 ? tile.Right - w : tile.Left, tile.Top, w, tile.Height);
            bool snooze = ox > 0 && IslandRules.SnoozeOn;
            using (GraphicsPath p = Continuous(r, IslandTheme.CardRadius))
            using (var b = new SolidBrush(A(snooze ? Color.FromArgb(94, 92, 230) : Color.FromArgb(255, 69, 58), alpha)))
                g.FillPath(b, p);
            if (w < (snooze ? 62 : 46) * Ds) return;
            using (var wb = new SolidBrush(A(Color.White, (int)(alpha * Math.Min(1, (w - 46 * Ds) / (20 * Ds))))))
            using (var mid = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(snooze ? "Snooze" : "Clear", boldFont, wb, r, mid);
        }

        // A message with line breaks would otherwise draw as several lines inside a one-line box.
        static string OneLine(string s) { return s == null ? "" : s.Replace("\r", "").Replace('\n', ' '); }
        // ---------- clicks ----------

        // Fingers (or the mouse button) lifted: dismiss if dragged far enough or flicked, otherwise spring back.
        void ReleaseSwipe()
        {
            swipeDown = swipeDragging = swipeWheel = false;
            float dx = (float)swipeX.Value;
            bool flick = Math.Abs(swipeFlick) > 900 && Math.Sign(swipeFlick) == Math.Sign(dx) && Math.Abs(dx) > 12;
            swipeOut = (dx < 0 || IslandRules.SnoozeOn) && (Math.Abs(dx) > swipeRowW * 0.35f || flick);
            swipeDir = dx < 0 ? -1 : 1;
            // Leaving: the spring takes over the finger's speed. Returning: it starts from rest, so there is no bounce.
            swipeX.Velocity = swipeOut && swipeFlick * swipeDir > 0 ? Math.Max(-4000, Math.Min(4000, swipeFlick)) : 0;
        }

        // Two-finger horizontal touchpad swipe (or a tilt wheel) over a row drags it like the mouse does.
        // The fingers' release is the end of the wheel events: none for ~120 ms.
        void OnHorizontalWheel(int delta)
        {
            if (mode != Mode.Panel || editing) return;
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            if (swipeN == null)
            {
                Point p = PointToClient(Cursor.Position);
                foreach (RowRect r in rowRects)
                {
                    if (!r.Rect.Contains(p)) continue;
                    swipeN = r.N;
                    swipeIndex = r.Index;
                    swipeRowW = r.Rect.Width;
                    swipeDown = swipeDragging = swipeWheel = true;
                    swipeOut = false;
                    swipeFlick = 0;
                    swipeRaw = 0;
                    swipeX.Snap(0);
                    lastWheelT = t;
                    break;
                }
                if (swipeN == null) return;
            }
            else if (!swipeDown || !swipeWheel) return; // mouse drag, or a release animation, is in progress

            float px = delta / 120f * 60f;
            double secs = Math.Max(0.004, (t - lastWheelT) / (double)System.Diagnostics.Stopwatch.Frequency);
            swipeFlick = swipeFlick * 0.5 + px / secs * 0.5;
            lastWheelT = t;
            swipeRaw += px;
            swipeX.Value = RowOffset(swipeRaw);
            swipeX.Velocity = 0;
            Wake();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x031D) { OnClipboardChanged(); m.Result = IntPtr.Zero; return; }
            if (m.Msg == 0x02E0) { Reposition(); m.Result = IntPtr.Zero; return; } // WM_DPICHANGED: layout is ours, ignore the suggested rect
            if (TimerWheel(ref m)) { m.Result = IntPtr.Zero; return; }
            if (LevelWheel(ref m)) { m.Result = IntPtr.Zero; return; }
            if (PinchWheel(ref m)){ m.Result = IntPtr.Zero; return; }
            if ((m.Msg == 0x020A || m.Msg == 0x020E) && CardWheel(ref m)) { m.Result = IntPtr.Zero; return; }
            if ((m.Msg == 0x020A || m.Msg == 0x020E) && GestureWheel(ref m)) { m.Result = IntPtr.Zero; return; } // touchpad gestures
            if (m.Msg == 0x020E) // WM_MOUSEHWHEEL
            {
                OnHorizontalWheel((short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == 0x0312 && ToolHotkey(m.WParam.ToInt32())) return; // WM_HOTKEY
            base.WndProc(ref m);
        }

        // Brings the app that sent this notification forward (restoring it if minimized), or starts it. False when the
        // sender can't be worked out, so the notification is kept.
        bool ActivateOwner(NotificationInfo n)
        {
            string id = n == null ? null : n.AppId;
            if (string.IsNullOrEmpty(id)) return false;
            try
            {
                // A toast that carries a link opens it (WhatsApp, Telegram and Teams style deep links); a toast that carries
                // an activation argument has the app launched with that same argument, so it opens the right chat.
                if (!string.IsNullOrEmpty(n.Launch))
                {
                    Uri link;
                    bool protocol = string.Equals(n.ActivationType, "protocol", StringComparison.OrdinalIgnoreCase);
                    if ((protocol || Uri.IsWellFormedUriString(n.Launch, UriKind.Absolute)) && Pwa.IsSafeLink(n.Launch, out link))
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); return true; }
                        catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    }
                    else if (!protocol)
                    {
                        bool installed;
                        lock (AppDirectory.Names) installed = AppDirectory.Names.ContainsKey(id);
                        // Only Store apps (their id has "!") take an argument this way; others just get opened below.
                        if (installed && id.IndexOf('!') > 0 && Pwa.ActivateWithArguments(id, n.Launch)) return true;
                    }
                }

                IntPtr window = Pwa.FindWindow(id, true); // windows carry the AppUserModelID their toasts use
                if (window != IntPtr.Zero) { WinUtil.Focus(window); return true; }

                string target = null;
                lock (AppDirectory.Names) if (AppDirectory.Names.ContainsKey(id)) target = ShellIcons.AppsFolderPrefix + id;
                if (target == null && (id.IndexOf('\\') >= 0 || id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) && System.IO.File.Exists(id)) target = id;
                return target != null && Pwa.Launch(target);
            }
            catch { return false; }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            e = Unscaled(e);
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && DisplayPopMouseDown(e)) return;
            if (e.Button == MouseButtons.Left && TimerViewMouseDown(e)) return;
            if (e.Button == MouseButtons.Left) PopMouseDown(e);
            if (e.Button == MouseButtons.Left && mode == Mode.Panel && swipeN == null && QuickPressDown(e.Location)) return;
            if (e.Button == MouseButtons.Left && mode != Mode.Panel) Fx.Down(e.Location);
            if (e.Button != MouseButtons.Left || mode != Mode.Panel || swipeN != null) return;
            if (editing) { EditMouseDown(e); return; }
            editPressDone = false;
            ToolsPointer(e.Location, true);
            StripMouseDown(e);
            if (ControlsMouseDown(e) || ScrubMouseDown(e)) return;
            if (ToggleMouseDown(e)) return;
            Fx.Down(e.Location);
            foreach (Hit h in hits)
                if (h.Rect.Contains(e.Location)) { StackMouseDown(e); return; } // a plain click goes to the button; a drag swipes the cards
            if (ShelfMouseDown(e) || ClipMouseDown(e) || StackMouseDown(e)) return;
            foreach (RowRect r in rowRects)
            {
                if (!r.Rect.Contains(e.Location)) continue;
                swipeN = r.N;
                swipeIndex = r.Index;
                swipeRowW = r.Rect.Width;
                swipeStartX = swipeLastX = e.X;
                swipeLastT = System.Diagnostics.Stopwatch.GetTimestamp();
                swipeFlick = 0;
                swipeDown = true;
                swipeDragging = swipeOut = false;
                swipeX.Snap(0);
                break;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            e = Unscaled(e);
            base.OnMouseMove(e);
            if (editing) { EditMouseMove(e); return; }
            if (TimerViewMouseMove(e)) return;
            Fx.Move(e.Location);
            ToolsPointer(e.Location, false);
            TabHover(e.Location);
            if (DisplayPopMouseMove(e)) return;
            if (PopMouseMove(e)) return;
            if (PinOutMouseMove(e) || ControlsMouseMove(e) || ScrubMouseMove(e) || StripMouseMove(e)) return;
            if (ToggleMouseMove(e) || ClipMouseMove(e) || ShelfMouseMove(e) || StackMouseMove(e)) return;
            if (!swipeDown || swipeWheel) return;
            float dx = e.X - swipeStartX;
            if (!swipeDragging && Math.Abs(dx) > 4) swipeDragging = true; // below that it's still a click
            if (!swipeDragging) return;

            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            double secs = (t - swipeLastT) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (secs > 0.0005) { swipeFlick = swipeFlick * 0.5 + (e.X - swipeLastX) / secs * 0.5; swipeLastT = t; swipeLastX = e.X; }
            swipeX.Value = RowOffset(dx);
            swipeX.Velocity = 0;
            Wake();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            e = Unscaled(e);
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (fx != null) fx.Up();
            shelfPressed = false;
            if (DisplayPopMouseUp()) return; // a slider drag is never also a click
            if (PopMouseUp(e)) return;
            if (TimerViewMouseUp(e)) return;
            if (editing || editPressDone) { editPressDone = false; EditDrop(); return; } // the long press and edit taps are not clicks
            if (PinOutMouseUp() || ControlsMouseUp() || ScrubMouseUp(e)) return;
            if (ToggleMouseUp() || ClipMouseUp(e)) { Wake(); return; }
            if (StackMouseUp(e)) return;

            if (swipeDown && !swipeWheel)
            {
                if (swipeDragging)
                {
                    ReleaseSwipe();
                    Wake();
                    return; // a drag is never also a click
                }
                swipeDown = false;
                swipeN = null;
            }

            foreach (Hit h in hits)
            {
                if (h.Rect.Contains(e.Location))
                {
                    if (clickProbe) { probeHit = true; return; } // test hook: delivered, not acted on
                    if (HubCfg.Sounds) IslandSounds.Action();
                    TapPulse();
                    Fx.Fade(surface);
                    h.Click();
                    Wake();
                    return;
                }
            }

            // A click on a notification shows its quick look; with that off, it opens the app and the notification goes away.
            if (mode == Mode.Panel)
            {
                foreach (RowRect r in rowRects)
                {
                    if (!r.Rect.Contains(e.Location)) continue;
                    if (!NotifExpand(r.N) && !QuickLook(r.N) && ActivateOwner(r.N)) Feed.Remove(r.N);
                    Wake();
                    return;
                }
            }

            switch (mode)
            {
                case Mode.Notif:
                    if (current != null && ActivateOwner(current)) Feed.Remove(current);
                    mode = Mode.Idle;
                    break;
                case Mode.Toast:
                    if (toastKind == ToastBtPair && btAsk != null) break; // the pairing card waits for an answer
                    { Action tc = toastClick; toastClick = null; if (tc != null) tc(); }
                    mode = Mode.Idle;
                    break;
                case Mode.Timer: // the empty part of the card opens the whole panel
                    if (tvRuler) break;
                    mode = Mode.Panel;
                    Feed.Unread = 0;
                    lastHover = DateTime.Now;
                    break;
                case Mode.Idle:
                    mode = Mode.Panel;
                    Feed.Unread = 0;
                    lastHover = DateTime.Now;
                    break;
                case Mode.Panel:
                    break;
            }
            Wake();
        }
    }
}
