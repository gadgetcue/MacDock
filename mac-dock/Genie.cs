// The macOS "genie" effect: when a window is minimized it is sucked down into its dock icon, and when it is restored from
// the dock it flows back out. We draw ONE copy of the window (a screen copy taken while a single stand-in thumbnail shows
// the window, kept for the restore) as one bitmap per frame. One bitmap, one window, one update per frame: nothing can double up.
//
// The system's own minimize animation is switched off per window in advance (DWMWA_TRANSITIONS_FORCEDISABLED, see Calm) and
// for the session. A restore from the dock plays the effect first and restores the real window underneath the last frame
// (see TryRestore). Restores started elsewhere (Alt+Tab, the app itself) are not animated: the real window would show
// before we hear about it, and then show twice. Other apps' windows are never hidden or restyled.
//
// The flight is drawn by the graphics card (GenieGpu.cs); with "Use GPU rendering" off, or where that fails, the processor
// draws it into a layered window (the code below).
//
// Everything here runs on its own thread (events, overlay, frames), so a busy dock never makes the effect stutter or start
// late. The dock's UI thread only calls Install, Uninstall, Abort and TryRestore.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    static class Genie
    {
        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder text, int count);
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPLACEMENT
        {
            public int length, flags, showCmd;
            public POINT ptMinPosition, ptMaxPosition;
            public RECT rcNormalPosition;
        }

        const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016, EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
        const int GWL_EXSTYLE = -20, GWL_STYLE = -16;
        const int WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_CAPTION = 0xC00000;
        const int WPF_RESTORETOMAXIMIZED = 2;

        static IntPtr hook, fgHook, moveHook, menuHook, goneHook;
        static readonly List<IntPtr> ownHooks = new List<IntPtr>(); // the same events from this process, for the Settings window only
        static WinEventProc proc; // kept alive for as long as the hook is installed
        static volatile GenieOverlay overlay; // one overlay window on the effect's thread, reused, so an effect starts without delay
        static System.Threading.Thread thread;
        static readonly uint self = (uint)Process.GetCurrentProcess().Id;

        // The system's own minimize/restore animation plays under the effect and shows as extra frames. While the effect is on,
        // switch it off for this session (not persisted, so a crash or logon puts the user's setting back); restore it on exit.
        [StructLayout(LayoutKind.Sequential)] struct ANIMATIONINFO { public uint cbSize; public int iMinAnimate; }
        [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, ref ANIMATIONINFO info, uint winIni);
        static bool animSuppressed; static int animOriginal = 1;

        static void SyncSystemAnimation(bool want)
        {
            try
            {
                if (want == animSuppressed) return;
                var ai = new ANIMATIONINFO { cbSize = (uint)Marshal.SizeOf(typeof(ANIMATIONINFO)) };
                if (want)
                {
                    if (!SystemParametersInfo(0x48, ai.cbSize, ref ai, 0)) return; // SPI_GETANIMATION
                    animOriginal = ai.iMinAnimate;
                    if (animOriginal == 0 && SetCfg.GetBool("anim-suppressed", false)) { animOriginal = 1; animSuppressed = false; }
                    if (animOriginal == 0) return; // the user already has it off
                    ai.iMinAnimate = 0;
                    if (SystemParametersInfo(0x49, ai.cbSize, ref ai, 0)) { animSuppressed = true; SetCfg.SetBool("anim-suppressed", true); } // SPI_SETANIMATION, session only
                }
                else
                {
                    ai.iMinAnimate = animOriginal;
                    SystemParametersInfo(0x49, ai.cbSize, ref ai, 0);
                    animSuppressed = false; SetCfg.SetBool("anim-suppressed", false);
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Maximizing or restoring the Settings window ('change', which also repaints it; UI thread): a picture of the window
        // as it was grows or shrinks to the new size on the graphics card while the real window, hidden, changes and paints
        // underneath; it is shown once the picture is there. No black, no fade. False: the caller changes the window itself.
        public static bool Zoom(IntPtr hwnd, Action change, Rectangle target = default(Rectangle))
        {
            GenieOverlay o = overlay;
            if (o == null || !SetCfg.GetBool("genie", true) || Fullscreen.Active || !o.CanZoom) return false;
            return Post(() => { if (!o.Zoom(hwnd, change, target)) { var d = DockForm.Instance; if (d != null) d.BeginInvoke(change); } });
        }
        // A window's own open / close animation, run by the compositor (see GenieGpu.Pop). 'covered' runs once the picture
        // is up (closing: hide the window), 'done' when it has finished; both on the UI thread. False: not available.
        public static bool Pop(Bitmap picture, Rectangle at, bool open, int ms, float solid, Action covered, Action done, Point from = default(Point))
        {
            GenieOverlay o = overlay;
            if (o == null || Fullscreen.Active || !o.CanZoom) return false;
            return Post(() =>
            {
                if (o.Pop(picture, at, open, ms, solid, covered, done, from)) return;
                var d = DockForm.Instance;
                if (d != null) d.BeginInvoke(new Action(() => { if (covered != null) covered(); done(); }));
            });
        }
        public static void Install()
        {
            if (thread != null) return;
            thread = new System.Threading.Thread(Run) { IsBackground = true, Name = "genie", Priority = System.Threading.ThreadPriority.AboveNormal };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
        }

        static void Run()
        {
            try
            {
                Application.ThreadException += (s, e) => { Program.Log(e.Exception); AbortHere(); }; // per thread
                var o = new GenieOverlay();
                proc = OnEvent;
                SyncSystemAnimation(SetCfg.GetBool("genie", true));
                hook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                moveHook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                goneHook = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                menuHook = SetWinEventHook(EVENT_SYSTEM_MENUSTART, EVENT_SYSTEM_MENUEND, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                foreach (var range in new[] { new[] { EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND }, new[] { EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND }, new[] { EVENT_SYSTEM_MENUSTART, EVENT_SYSTEM_MENUEND },
                    new[] { EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE }, new[] { EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE } })
                    ownHooks.Add(SetWinEventHook(range[0], range[1], IntPtr.Zero, proc, self, 0, WINEVENT_OUTOFCONTEXT));
                overlay = o;
                o.Prepare();
                var keys = new Timer { Interval = 15 };
                keys.Tick += (s, e) => { try { Keys(); } catch (Exception ex) { Program.Log(ex); } };
                keys.Start();
                Ready(GetForegroundWindow());
                Application.Run();
            }
            catch (Exception ex) { Program.Log(ex); }
        }
        // Windows starts its own minimize animation before we hear about the minimize, and it cannot be cancelled afterwards, so
        // it has to be off for the window in advance: a window that is about to be minimized is the foreground one.
        static readonly System.Collections.Generic.List<IntPtr> calmed = new System.Collections.Generic.List<IntPtr>();
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_OBJECT_LOCATIONCHANGE = 0x800B, EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_HIDE = 0x8003;
        static readonly Dictionary<IntPtr, Rectangle> seenAt = new Dictionary<IntPtr, Rectangle>(); // the effect's thread only

        // Where a window was last seen on screen.
        internal static bool LastSeen(IntPtr hwnd, out Rectangle at) { return seenAt.TryGetValue(hwnd, out at); }

        static void Note(IntPtr hwnd)
        {
            if (!seenAt.ContainsKey(hwnd) && GetAncestor(hwnd, 2) != hwnd) return; // top-level windows only
            Rectangle at, was;
            if (!VisibleRect(hwnd, out at) || at.X < -30000 || (seenAt.TryGetValue(hwnd, out was) && was == at)) return;
            seenAt[hwnd] = at;
            var o = overlay;
            if (o != null) o.Moved(hwnd, at);
        }
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetWindowRect(IntPtr hwnd, int attr, out RECT value, int size);

        // The window as it is seen (without the invisible resize borders); only meaningful while it is not minimized.
        internal static bool VisibleRect(IntPtr hwnd, out Rectangle rect)
        {
            rect = Rectangle.Empty;
            RECT r;
            if (IsIconic(hwnd) || DwmGetWindowRect(hwnd, 9, out r, 16) != 0) return false; // DWMWA_EXTENDED_FRAME_BOUNDS
            rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            // Maximized windows with their own title bars (Notepad) report a frame reaching past the screen area they show.
            if (IsZoomed(hwnd)) rect = Rectangle.Intersect(rect, Screen.FromHandle(hwnd).WorkingArea);
            return rect.Width > 40 && rect.Height > 40;
        }

        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr hwnd);

        // The title bar's minimize button: second to the left of the close button (46 x 32 each at 100%), with some slack.
        static bool OnMinimizeButton(IntPtr hwnd, Rectangle seen, POINT p)
        {
            if (!seen.Contains(p.X, p.Y) || p.Y >= seen.Top + 80) return false;
            int dpi = GetDpiForWindow(hwnd);
            double s = (dpi > 0 ? dpi : 96) / 96.0;
            return p.Y < seen.Top + 44 * s && p.X >= seen.Right - 150 * s && p.X < seen.Right - 96 * s;
        }

        // Windows hides a minimizing window before it tells anyone, so a click on the minimize button would leave a blank
        // frame. While the pointer is on that button the stand-in (the same live picture, click-through) lies over the
        // window, so nothing changes when the window goes. No mouse hook: the pointer's move events are enough.
        // Minimizing from the keyboard: the stand-in goes over the front window while a Windows key is held (Win+Down) or
        // its system menu is open (Alt+Space, N), so there is no blank then either. Only whether those keys are down is
        // asked; there is no keyboard hook. A window that an app minimizes by itself gives no warning.
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        const uint EVENT_SYSTEM_MENUSTART = 0x0004, EVENT_SYSTEM_MENUEND = 0x0005;
        static bool winHeld, menuOpen;
        static int letGo; // when to take the stand-in away again; 0: nothing pending
        static int winSince;

        static bool Down(int key) { return (GetAsyncKeyState(key) & 0x8000) != 0; }

        static void Keys()
        {
            var o = overlay;
            if (o == null) return;
            if (!winHeld && backAt == 0 && letGo == 0 && !SetCfg.GetBool("genie", true)) return; // effect off: no key is asked about
            bool win = Down(0x5B) || Down(0x5C);
            if (win && !winHeld) winSince = Environment.TickCount;
            // Windows can report a Win key that was let go on the lock screen as still down: not held for ever.
            bool hold = win && unchecked(Environment.TickCount - winSince) < 8000;
            // Snapping moves the window: the stand-in must not stay where it was.
            if (hold && (Down(0x25) || Down(0x26) || Down(0x27))) o.Unhover();
            // For as long as Win is held, not only when it goes down: after Win+Down has taken a maximized window down (or
            // a snap has moved it, or another window has come forward) the next Win+Down must find the stand-in there too.
            else if (hold && (!winHeld || !Down(0x28))) HoldOver(GetForegroundWindow());
            if (!win && winHeld) letGo = Environment.TickCount + 150;
            if (win && !hold) o.Unhover();
            winHeld = win;
            if (letGo != 0 && !winHeld && !menuOpen && unchecked(Environment.TickCount - letGo) >= 0) { letGo = 0; o.Unhover(); }
            // A window closed under the stand-in shows Windows' grey placeholder for a frame, and news of the close comes too
            // late to prevent it. A close by keyboard (Ctrl+W, Alt+F4, Esc) begins with one of these keys: the stand-in goes
            // as soon as it is down, and comes back (if the window is still there) once the key has been let go for a moment.
            // Ctrl, Alt and Esc are only asked about while there is a stand-in to take away.
            if (o.Hovering && CloseKeys()) { o.Unhover(); backAt = Environment.TickCount + 600; }
            else if (backAt != 0 && unchecked(Environment.TickCount - backAt) >= 0) { backAt = 0; PointerMoved(); }
        }

        static int backAt;

        // Not while a window's system menu is open: Alt+Space, N minimizes.
        static bool CloseKeys() { return !menuOpen && (Down(0x11) || Down(0x12) || Down(0x1B)); }

        static void HoldOver(IntPtr hwnd)
        {
            var o = overlay;
            if (o == null || o.Busy || o.Drawing || CloseKeys() || !SetCfg.GetBool("genie", true) || Fullscreen.Active || !IsAnimatable(hwnd)) return;
            Note(hwnd);
            o.Hover(hwnd);
        }

        static void PointerMoved()
        {
            var o = overlay;
            if (o == null || o.Busy || o.Drawing || CloseKeys()) return;
            POINT p;
            if (!GetCursorPos(out p)) return;
            foreach (var seen in seenAt)
            {
                if (!OnMinimizeButton(seen.Key, seen.Value, p)) continue;
                if (GetAncestor(WindowFromPoint(p), 2) != seen.Key) continue; // another window covers it there
                if (SetCfg.GetBool("genie", true) && !Fullscreen.Active && IsAnimatable(seen.Key)) o.Hover(seen.Key);
                return;
            }
            if (!winHeld && !menuOpen && letGo == 0) o.Unhover();
        }

        // A window came to the front (or was moved): everything a minimize needs is set up before it happens.
        static void Ready(IntPtr hwnd)
        {
            var o = overlay;
            if (o == null) return;
            Calm(hwnd);
            if (!IsAnimatable(hwnd)) return;
            Note(hwnd);
            o.Arm(hwnd);
        }

        static void Calm(IntPtr hwnd)
        {
            try
            {
                if (IsSettings(hwnd)) return; // it keeps Windows' maximize animation (see AnimateMaximize)
                if (hwnd == IntPtr.Zero || calmed.Contains(hwnd) || !SetCfg.GetBool("genie", true) || !IsAnimatable(hwnd)) return;
                int on = 1;
                int hr = DwmSetWindowAttribute(hwnd, 3, ref on, 4); // DWMWA_TRANSITIONS_FORCEDISABLED
                if (hr != 0) Program.Log("GENIE calm refused 0x" + hr.ToString("X8"));
                calmed.Add(hwnd);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        delegate bool EnumProc(IntPtr hwnd, IntPtr param);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr param);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        static int swept = Environment.TickCount - 10000;

        // Windows minimized together (Win+D) are not each in front first, so every open app window is calmed now and then.
        static void CalmAll()
        {
            if (unchecked(Environment.TickCount - swept) < 3000) return;
            swept = Environment.TickCount;
            calmed.RemoveAll(w => !IsWindow(w));
            foreach (IntPtr w in new List<IntPtr>(seenAt.Keys)) if (!IsWindow(w)) seenAt.Remove(w);
            EnumWindows((w, p) => { Calm(w); if (calmed.Contains(w)) Note(w); return true; }, IntPtr.Zero);
        }

        static void Uncalm()
        {
            int off = 0;
            foreach (IntPtr w in calmed.ToArray()) { try { DwmSetWindowAttribute(w, 3, ref off, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
            calmed.Clear();
        }

        public static void Uninstall()
        {
            if (thread == null) return;
            Post(() =>
            {
                if (hook != IntPtr.Zero) { UnhookWinEvent(hook); hook = IntPtr.Zero; }
                if (fgHook != IntPtr.Zero) { UnhookWinEvent(fgHook); fgHook = IntPtr.Zero; }
                if (moveHook != IntPtr.Zero) { UnhookWinEvent(moveHook); moveHook = IntPtr.Zero; }
                if (goneHook != IntPtr.Zero) { UnhookWinEvent(goneHook); goneHook = IntPtr.Zero; }
                foreach (IntPtr own in ownHooks) if (own != IntPtr.Zero) UnhookWinEvent(own);
                ownHooks.Clear();
                if (menuHook != IntPtr.Zero) { UnhookWinEvent(menuHook); menuHook = IntPtr.Zero; }
                Uncalm();
                SyncSystemAnimation(false);
                GenieOverlay o = overlay;
                overlay = null;
                if (o != null) { try { o.Dispose(); } catch (Exception ex) { Program.Log(ex); } }
                Application.ExitThread();
            });
            thread.Join(3000);
            thread = null;
        }

        // Stops any animation in progress (display change). Safe from any thread.
        public static void Abort() { Post(AbortHere); }

        static void AbortHere()
        {
            try { var o = overlay; if (o != null) o.Cancel(); } catch (Exception ex) { Program.Log(ex); }
        }

        // Runs an action on the effect's thread.
        static bool Post(Action action)
        {
            var o = overlay;
            if (o == null || !o.IsHandleCreated) return false;
            try
            {
                o.BeginInvoke(new Action(() => { try { action(); } catch (Exception ex) { Program.Log(ex); AbortHere(); } }));
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }
        static bool IsSettings(IntPtr hwnd) { return hwnd != IntPtr.Zero && (hwnd == SettingsForm.Window || hwnd == TaskMgr.WindowHandle || MacWindow.IsOne(hwnd)); } // Settings, Activity Monitor and our small apps

        static void OnEvent(IntPtr h, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            try
            {
                if (ownHooks.Contains(h) && !IsSettings(hwnd)) return; // never the dock, the bar, the island or the effect itself
                if (ev == EVENT_OBJECT_LOCATIONCHANGE && idObject == -9) { PointerMoved(); return; } // OBJID_CURSOR: the pointer
                // Only the window's own system menu: an app's menus must never be covered.
                if (ev == EVENT_SYSTEM_MENUSTART) { if (idObject == -1) { menuOpen = true; HoldOver(hwnd); } return; } // OBJID_SYSMENU
                if (ev == EVENT_SYSTEM_MENUEND) { if (menuOpen) { menuOpen = false; letGo = Environment.TickCount + 150; } return; }
                if (idObject != 0 || hwnd == IntPtr.Zero) return;
                // A window closed (or hidden) under the stand-in: Windows would draw a grey placeholder with an icon in it.
                if (ev == EVENT_OBJECT_DESTROY || ev == EVENT_OBJECT_HIDE) { if (idChild == 0 && overlay != null) overlay.Gone(hwnd); return; }
                if (ev == EVENT_OBJECT_SHOW) return;
                if (ev == EVENT_OBJECT_LOCATIONCHANGE) { if (idChild == 0) Note(hwnd); return; }
                // Stage Manager's own minimizes and restores have their own animation.
                if ((ev == EVENT_SYSTEM_MINIMIZESTART || ev == EVENT_SYSTEM_MINIMIZEEND) && StageManager.Owns(hwnd)) { Rebuild(); return; }
                // Windows can deliver this while a frame is being drawn (the drawing waits for its threads): handle it after.
                if (overlay != null && overlay.Drawing) { overlay.BeginInvoke(new Action(() => OnEvent(h, ev, hwnd, idObject, idChild, thread, time))); return; }
                int heard = Environment.TickCount;
                bool on = SetCfg.GetBool("genie", true);
                if (ev == EVENT_SYSTEM_MINIMIZESTART && overlay != null)
                {
                    if (overlay.Flying(hwnd)) { if (MinimizedDock.On) MinimizedDock.Capture(hwnd); return; } // the dock started this one
                    // The effect runs only where the stand-in already lies over the window (pointer on the minimize button,
                    // Win or the system menu held; the dock's own minimizes above). Any other minimize comes without warning:
                    // Windows has hidden the window before telling anyone, and showing it again to animate it would blink.
                    Rectangle seen;
                    if (on && !Fullscreen.Active && overlay.Showing(hwnd) && overlay.Armed(hwnd, out seen))
                    {
                        overlay.Reveal();
                        if (Minimizing(hwnd, seen, unchecked(heard - (int)time))) return;
                    }
                    else if (on) Program.Log("GENIE no warning, minimized without the effect");
                }
                SyncSystemAnimation(on);
                if (ev == EVENT_SYSTEM_FOREGROUND) { if (on) { Ready(hwnd); CalmAll(); PointerMoved(); } else { if (calmed.Count > 0) Uncalm(); if (overlay != null) overlay.Disarm(); } return; }
                if (ev == EVENT_SYSTEM_MINIMIZEEND)
                {
                    if (overlay != null) overlay.Restored(hwnd); // restored while still flying into the dock: stop
                    Rebuild();
                    return;
                }
                if (on) Calm(hwnd);
                if (MinimizedDock.On) MinimizedDock.Capture(hwnd);
                Rebuild();
            }
            catch (Exception ex) { Program.Log(ex); AbortHere(); }
        }

        // Starts the minimize effect for a window that has just been minimized. The overlay rebuilds the dock when it ends.
        static bool Minimizing(IntPtr hwnd, Rectangle rect, int lag)
        {
            GenieOverlay o = overlay;
            if (o.Busy) o.Cancel();
            o.EventLag = lag;
            if (!o.Begin(hwnd, rect, Point.Empty)) { Program.Log("GENIE skipped: cannot show the window, " + rect); o.Cancel(); return false; }
            o.Aim(TileTarget(hwnd)); // looked up after the stand-in is on screen
            o.Go(); // with a ready copy the flight starts now, before anything else is done
            if (MinimizedDock.On) MinimizedDock.Capture(hwnd);
            return true;
        }

        // PointerMoved after Ready: a pointer already resting on this window's minimize button (the last click's place) sends
        // no move event, and the next click there would otherwise blank.
        internal static void ReadyFront() { if (SetCfg.GetBool("genie", true)) { Ready(GetForegroundWindow()); PointerMoved(); } }

        // Called (on the dock's thread) to minimize a window itself: the stand-in goes up first, so there is no blank at all.
        // True: the effect runs 'minimize'. False: the caller minimizes now.
        public static bool TryMinimize(IntPtr hwnd, Action minimize)
        {
            try
            {
                GenieOverlay o = overlay;
                DockForm dock = DockForm.Instance;
                if (o == null || dock == null || dock.InvokeRequired) return false;
                if (!SetCfg.GetBool("genie", true) || Fullscreen.Active || !IsAnimatable(hwnd)) return false;
                Rectangle rect;
                if (!VisibleRect(hwnd, out rect)) return false;
                Point icon = TileTarget(hwnd);
                return Post(() =>
                {
                    try
                    {
                        if (o.Busy) o.Cancel();
                        Calm(hwnd);
                        o.EventLag = 0;
                        if (!o.Begin(hwnd, rect, icon)) o.Cancel();
                        else DwmFlush(); // the stand-in is on screen: now the window may go
                    }
                    finally { minimize(); } // whatever goes wrong, it still minimizes
                });
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        [DllImport("user32.dll", EntryPoint = "ShowWindowAsync")] static extern bool ShowPreview(IntPtr hwnd, int show);
        static IntPtr preview;  // the sample window, the one window of the dock's own that the effect may fly
        static GeniePreview sample;

        // Called (on the dock's thread) by Settings: shows a sample window, minimizes it into the dock and brings it back
        // with the current effect and speed. False while the effect cannot run.
        public static bool Preview()
        {
            if (sample != null && !sample.IsDisposed) return true;
            if (overlay == null || !SetCfg.GetBool("genie", true) || Fullscreen.Active) return false;
            var w = sample = new GeniePreview();
            w.Show();
            preview = w.Handle;
            double minimize, restore;
            GenieOverlay.Durations(SetCfg.Get("genie-speed"), out minimize, out restore);
            int step = 0;
            var timer = new Timer { Interval = 400 }; // time to be painted before it flies
            timer.Tick += (s, e) =>
            {
                try
                {
                    IntPtr h = preview;
                    if (w.IsDisposed) step = 2;
                    if (step == 0)
                    {
                        Action go = () => ShowPreview(h, 7); // minimized, without taking the focus
                        if (!TryMinimize(h, go)) go();
                        timer.Interval = (int)minimize + 700;
                    }
                    else if (step == 1)
                    {
                        Action back = () => ShowPreview(h, 4); // shown again, without taking the focus
                        if (!TryRestore(h, back)) back();
                        timer.Interval = (int)restore + 900;
                    }
                    else { timer.Dispose(); w.Dispose(); preview = IntPtr.Zero; }
                    step++;
                }
                catch (Exception ex) { Program.Log(ex); timer.Dispose(); w.Dispose(); preview = IntPtr.Zero; }
            };
            timer.Start();
            return true;
        }

        internal static void Rebuild()
        {
            var d = DockForm.Instance;
            if (d != null && d.IsHandleCreated) d.BeginInvoke(new Action(d.RebuildSoon)); // the dock's own thread
        }

        // Called (on the dock's thread) before it restores a minimized window. True: the effect plays and runs 'restore'
        // itself when the window has reached full size (or as soon as it is cancelled). False: the caller restores now.
        public static bool TryRestore(IntPtr hwnd, Action restore)
        {
            try
            {
                GenieOverlay o = overlay;
                DockForm dock = DockForm.Instance;
                if (o == null || dock == null || dock.InvokeRequired) return false;
                if (!SetCfg.GetBool("genie", true) || Fullscreen.Active || StageManager.Owns(hwnd)) return false;
                if (o.Restoring(hwnd)) return true; // a second click while it flies out
                Rectangle rect;
                Point into, icon;
                if (!IsIconic(hwnd) || !GenieOverlay.CopyPlace(hwnd, out rect, out into)) return false; // it comes back where it was copied
                if (!FindIcon(hwnd, out icon)) icon = into; // out of its dock icon, else out of where it went in
                return Post(() =>
                {
                    bool flying = false;
                    try { o.Cancel(); flying = o.BeginRestore(hwnd, rect, icon, restore); if (!flying) o.Cancel(); }
                    finally { if (!flying) restore(); } // whatever goes wrong, the window comes back
                });
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }
        // An ordinary top-level app window: not ours, not a tool window, not the shell, not cloaked.
        internal static bool Animatable(IntPtr hwnd) { return IsAnimatable(hwnd); }

        static bool IsAnimatable(IntPtr hwnd)
        {
            if (!IsWindowVisible(hwnd) || GetAncestor(hwnd, 2) != hwnd) return false; // 2 = GA_ROOT
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE), style = GetWindowLong(hwnd, GWL_STYLE);
            if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return false;
            if ((style & WS_CAPTION) != WS_CAPTION && (ex & WS_EX_APPWINDOW) == 0) return false;
            if (GetWindow(hwnd, 4) != IntPtr.Zero && (ex & WS_EX_APPWINDOW) == 0) return false; // 4 = GW_OWNER: dialogs and the like

            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == self && hwnd != preview && !IsSettings(hwnd)) return false;

            int cloaked;
            if (DwmGetWindowAttribute(hwnd, 14, out cloaked, 4) == 0 && cloaked != 0) return false;

            var cls = new System.Text.StringBuilder(64);
            GetClassName(hwnd, cls, cls.Capacity);
            string c = cls.ToString();
            return c != "Progman" && c != "WorkerW" && c != "Shell_TrayWnd" && c != "Shell_SecondaryTrayWnd" && c != "XamlExplorerHostIslandWindow";
        }

        // Where a minimizing window flies to: the slot of its own tile, made now if the dock keeps minimized windows as
        // tiles, else its app's icon. From the effect's thread the dock is only waited for briefly.
        static Point TileTarget(IntPtr hwnd)
        {
            DockForm dock = DockForm.Instance;
            if (MinimizedDock.On && dock != null && dock.IsHandleCreated)
                try
                {
                    Point p = Point.Empty;
                    if (!dock.InvokeRequired) p = dock.ReserveTile(hwnd);
                    else
                    {
                        var asked = dock.BeginInvoke(new Func<Point>(() => dock.ReserveTile(hwnd)));
                        if (asked.AsyncWaitHandle.WaitOne(150)) p = (Point)dock.EndInvoke(asked);
                    }
                    if (!p.IsEmpty) return p;
                }
                catch (Exception ex) { Program.Log(ex); }
            return IconTarget(hwnd);
        }

        // The window's dock icon (its centre), or the middle of the dock's area when it has none.
        static Point IconTarget(IntPtr hwnd)
        {
            Point p;
            if (FindIcon(hwnd, out p)) return p;
            Rectangle s = Screen.PrimaryScreen.Bounds;
            return new Point(s.Left + s.Width / 2, s.Bottom - 44);
        }

        static bool FindIcon(IntPtr hwnd, out Point p)
        {
            p = Point.Empty;
            DockForm dock = DockForm.Instance;
            // Read from the effect's thread: should the dock be rebuilding its items just now, look once more.
            for (int attempt = 0; dock != null && attempt < 2; attempt++)
            {
                try { return dock.TryIconCenter(hwnd, out p); }
                catch (InvalidOperationException) { System.Threading.Thread.Sleep(2); }
            }
            return false;
        }
    }

    // The window Settings' Preview flies: plain shapes only (no text: fonts are slow to load on some PCs).
    sealed class GeniePreview : Form
    {
        public GeniePreview()
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = "Genie preview";
            ShowIcon = false; MaximizeBox = false; MinimizeBox = false; TopMost = true; DoubleBuffered = true;
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(area.Width * 2 / 5, area.Height * 2 / 5);
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 3);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle r = ClientRectangle;
            if (r.Width < 40 || r.Height < 40) return;
            using (var fill = new System.Drawing.Drawing2D.LinearGradientBrush(r, Color.FromArgb(10, 132, 255), Color.FromArgb(191, 90, 242), 35f))
                e.Graphics.FillRectangle(fill, r);
            using (var tile = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
                for (int i = 0; i < 6; i++)
                    e.Graphics.FillRectangle(tile, r.Width * (1 + (i % 3) * 8) / 25, r.Height * (2 + (i / 3) * 6) / 14, r.Width * 7 / 25, r.Height * 4 / 14);
        }
    }

    // One screen copy of the window (premultiplied BGRA, plus a few half-size copies so a heavily squeezed window is
    // averaged instead of aliased). The native memory belongs to the Snap and is freed with it.
    sealed unsafe class Snap : IDisposable
    {
        const int Levels = 5;
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BMIH bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

        [StructLayout(LayoutKind.Sequential)]
        struct BMIH { public int size, width, height; public short planes, bpp; public int compression, sizeImage, xppm, yppm, used, important; }

        public int W, H;                       // size of level 0
        public Rectangle At;                   // where on screen it was copied
        public Point Into;                     // the dock spot it went into
        public readonly IntPtr[] Bits = new IntPtr[Levels];
        public readonly int[] LW = new int[Levels], LH = new int[Levels];
        public int Count;
        readonly IntPtr[] bitmaps = new IntPtr[Levels];

        static bool Make(Snap s, int level, int w, int h)
        {
            var bi = new BMIH { size = Marshal.SizeOf(typeof(BMIH)), width = w, height = -h, planes = 1, bpp = 32 };
            IntPtr bits;
            IntPtr bmp = CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (bmp == IntPtr.Zero || bits == IntPtr.Zero) return false;
            s.bitmaps[level] = bmp; s.Bits[level] = bits; s.LW[level] = w; s.LH[level] = h;
            return true;
        }

        // Copies a screen rectangle (what DWM has composed there, which is why the stand-in thumbnail is on screen first).
        // Null when nothing usable came back.
        public static Snap Grab(Rectangle r, int radius, bool smaller)
        {
            Snap s = new Snap();
            try
            {
                if (r.Width < 8 || r.Height < 8 || !Make(s, 0, r.Width, r.Height)) { s.Dispose(); return null; }
                IntPtr mem = CreateCompatibleDC(IntPtr.Zero);
                IntPtr old = SelectObject(mem, s.bitmaps[0]);
                IntPtr scr = GetDC(IntPtr.Zero);
                bool ok = BitBlt(mem, 0, 0, r.Width, r.Height, scr, r.Left, r.Top, 0x00CC0020); // SRCCOPY
                ReleaseDC(IntPtr.Zero, scr);
                SelectObject(mem, old); DeleteDC(mem);
                if (!ok) { s.Dispose(); return null; }

                int w = r.Width, h = r.Height;
                uint* p = (uint*)s.Bits[0];
                uint seen = 0; // a window that came back all black (or empty) is useless
                for (int i = 0; i < 64; i++) seen |= p[(long)(h * (i % 8) / 8) * w + (long)(w * (i / 8) / 8)] & 0xFFFFFF;
                if (seen == 0) { s.Dispose(); return null; }
                IntPtr pixels = s.Bits[0];
                System.Threading.Tasks.Parallel.For(0, h, y => Opaque(pixels, w, y));
                if (radius > 0) Round(p, w, h, radius);
                s.W = w; s.H = h; s.At = r; s.Count = 1;
                for (int l = 1; smaller && l < Levels && (w >> l) >= 2 && (h >> l) >= 2; l++)
                {
                    int nw = w >> l, nh = h >> l;
                    if (!Make(s, l, nw, nh)) break;
                    IntPtr from = s.Bits[l - 1], to = s.Bits[l];
                    int fw = s.LW[l - 1], fh = s.LH[l - 1];
                    System.Threading.Tasks.Parallel.For(0, nh, y => HalfRow(from, fw, fh, to, nw, y));
                    s.Count = l + 1;
                }
                return s;
            }
            catch { s.Dispose(); return null; }
        }

        // Window corners are round: the screen copy has the desktop in them. Make them see-through (anti-aliased).
        static void Round(uint* p, int w, int h, int rad)
        {
            for (int cy = 0; cy < rad; cy++)
                for (int cx = 0; cx < rad; cx++)
                {
                    double dx = rad - (cx + 0.5), dy = rad - (cy + 0.5);
                    double cov = Math.Max(0, Math.Min(1, rad - Math.Sqrt(dx * dx + dy * dy) + 0.5));
                    if (cov >= 1) continue;
                    Scale(p, cy * w + cx, cov); Scale(p, cy * w + (w - 1 - cx), cov);
                    Scale(p, (h - 1 - cy) * w + cx, cov); Scale(p, (h - 1 - cy) * w + (w - 1 - cx), cov);
                }
        }

        static void Scale(uint* p, int i, double f)
        {
            uint v = p[i];
            uint a = (uint)(((v >> 24) & 255) * f), r = (uint)(((v >> 16) & 255) * f), g = (uint)(((v >> 8) & 255) * f), b = (uint)((v & 255) * f);
            p[i] = (a << 24) | (r << 16) | (g << 8) | b;
        }

        static void Opaque(IntPtr bits, int w, int y)
        {
            uint* p = (uint*)bits + (long)y * w;
            for (int x = 0; x < w; x++) p[x] |= 0xFF000000;
        }

        // One row of the half-size copy: each pixel the average of four.
        static void HalfRow(IntPtr from, int sw, int sh, IntPtr to, int dw, int y)
        {
            uint* src = (uint*)from, dst = (uint*)to + (long)y * dw;
            int sy = Math.Min(sh - 2, y * 2);
            for (int x = 0; x < dw; x++)
            {
                int sx = Math.Min(sw - 2, x * 2);
                uint a = src[sy * sw + sx], b = src[sy * sw + sx + 1], c = src[(sy + 1) * sw + sx], d = src[(sy + 1) * sw + sx + 1];
                uint rb = (a & 0x00FF00FF) + (b & 0x00FF00FF) + (c & 0x00FF00FF) + (d & 0x00FF00FF) + 0x00020002;
                uint ag = ((a >> 8) & 0x00FF00FF) + ((b >> 8) & 0x00FF00FF) + ((c >> 8) & 0x00FF00FF) + ((d >> 8) & 0x00FF00FF) + 0x00020002;
                dst[x] = ((rb >> 2) & 0x00FF00FF) | ((ag << 6) & 0xFF00FF00);
            }
        }

        public void Dispose()
        {
            for (int i = 0; i < Levels; i++)
                if (bitmaps[i] != IntPtr.Zero) { DeleteObject(bitmaps[i]); bitmaps[i] = IntPtr.Zero; Bits[i] = IntPtr.Zero; }
            Count = 0;
        }
    }

    // The layer the effect is drawn on: one per-pixel-alpha window, click-through, redrawn from the screen copy every frame.
    sealed class GenieLayer : Form
    {
        public GenieLayer()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(0, 0, 1, 1);
            CreateHandle();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x20 | 0x8; // layered, tool window, no-activate, click-through, topmost
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }
    }

    // Drives the effect. Why it looks the way it does (the old version drew the window as ~90 live DWM thumbnails, one per
    // slice, and showed ghost bands and double images):
    //  * DWM applies that many thumbnail updates one by one, so slices of one frame landed in different frames (tearing),
    //    and the 1 px overlap between slices doubled up as soon as they faded. Now there is ONE copy of the window, drawn as
    //    ONE bitmap per frame into ONE layered window: a frame can never be half old, half new.
    //  * The copy is taken from the screen while a single stand-in thumbnail shows the window there (a minimized window
    //    cannot be captured), as macOS does with its snapshot; the stand-in stays two frames under the first frame.
    //  * Windows' own minimize animation is switched off per window in advance (see Genie.Calm), not only globally.
    sealed unsafe class GenieOverlay : Form
    {
        double minimizeMs = 380, restoreMs = 330; // this flight's, from the Speed setting
        // How long the motion takes, restoring a little shorter than minimizing. "genie-speed" is read at every effect.
        internal static void Durations(string speed, out double minimize, out double restore)
        {
            switch (speed)
            {
                case "slow": minimize = 550; restore = 470; break;
                case "fast": minimize = 280; restore = 240; break;
                case "veryfast": minimize = 200; restore = 175; break;
                default: minimize = 380; restore = 330; break; // normal: about macOS's pace
            }
        }
        const double FadeFrom = 0.90;    // "scale" fades out over the last tenth of the way
        const double BendEnd = 0.5;      // the side edges have bent into the funnel at this point of the way
        const double SlideStart = 0.15;  // the picture starts sliding down into the icon here
        const double IconSize = 54;      // the width and height of the mouth the picture slides into
        const double MaxRamp = 6;        // widest soft edge, in pixels (where the funnel runs nearly flat)
        const int Compose = 2, HandoverFrames = 2, SettleFrames = 18, SettleMs = 220; // settle: time for the restored window to paint under the last picture
        int shownAt;

        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref ThumbProps props);
        [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr hwnd);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SZ size);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref PT pptDst, ref SZ size, IntPtr src, ref PT pptSrc, uint key, ref BLEND blend, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref DibHeader bi, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct SZ { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct Margins { public int L, R, T, B; }
        [StructLayout(LayoutKind.Sequential)] struct BLEND { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)] struct DibHeader { public int size, width, height; public short planes, bpp; public int compression, sizeImage, xppm, yppm, used, important; }

        [StructLayout(LayoutKind.Sequential)]
        struct ThumbProps
        {
            public uint flags;
            public RECT dest, source;
            public byte opacity;
            public int visible, clientAreaOnly;
        }

        const uint TNP_DEST = 0x1, TNP_OPACITY = 0x4, TNP_VISIBLE = 0x8;

        // Screen copies made when a window was minimized, so restoring it can start at once from the same picture.
        static readonly System.Collections.Generic.List<KeyValuePair<IntPtr, Snap>> cache = new System.Collections.Generic.List<KeyValuePair<IntPtr, Snap>>();

        readonly Stopwatch clock = new Stopwatch();
        readonly VsyncDriver vsync;
        readonly Timer watchdog = new Timer { Interval = 2000 }; // whatever happens, an effect does not outlive this
        GenieLayer layer;
        IntPtr stand;           // the stand-in thumbnail on this form (minimize only)
        Rectangle screen;
        Rectangle rest;         // the window's rectangle when it is open (screen coordinates)
        Point target;           // the dock icon's centre (screen coordinates)
        bool minimizing, running;
        IntPtr source;
        string fxStyle = "genie";

        // 0 idle, 2 copying the screen, 3 playing, 4 settling after a restore
        int phase, handover, settle;
        volatile Snap shot;     // set by the copy thread
        volatile bool shotFailed;
        Snap snap;              // the copy being played
        bool keepSnap;          // the copy belongs to the cache
        double frameT;
        Action pendingRestore;  // restores the real window; runs once, at full size or as soon as the effect is cancelled

        // The bitmap the layer is drawn from, as big as the area the effect can touch.
        Rectangle baseRect;
        // Three bitmaps in turn. Windows reads a handed-over bitmap a little later, so the one drawn into is never the one
        // shown last or the one before it (drawing into it tore the picture).
        const int Buffers = 3;
        readonly IntPtr[] dib = new IntPtr[Buffers], dibDc = new IntPtr[Buffers], dibOld = new IntPtr[Buffers], dibBits = new IntPtr[Buffers];
        struct Picture { public double T; public int Buffer, Left, Top, Width, Height, Alpha; }
        // The next frame is drawn on a thread of its own (the shared thread pool can keep a task waiting for seconds).
        readonly System.Threading.AutoResetEvent paintGo = new System.Threading.AutoResetEvent(false);
        readonly System.Threading.ManualResetEvent paintDone = new System.Threading.ManualResetEvent(true);
        bool ahead;             // a frame is being drawn, or is ready, ahead of time
        double paintT; int paintBuffer; Picture painted; Exception paintError;
        volatile bool closing;

        void Paint()
        {
            while (true)
            {
                paintGo.WaitOne();
                if (closing) return;
                try { painted = Render(paintT, paintBuffer); }
                catch (Exception ex) { paintError = ex; }
                paintDone.Set();
            }
        }

        // Waits for the frame drawn ahead.
        Picture Painted()
        {
            paintDone.WaitOne();
            ahead = false;
            Exception failed = paintError;
            paintError = null;
            if (failed != null) throw new InvalidOperationException("genie frame", failed);
            return painted;
        }
        int dibWide, dibHigh;
        double[] rowSrc = new double[0], rowL = new double[0], rowR = new double[0], rowWl = new double[0], rowWr = new double[0];

        public GenieOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.Black; // glass: black client area is see-through once the frame is extended
            screen = Screen.PrimaryScreen.Bounds;
            Bounds = screen;
            CreateHandle();
            var margins = new Margins { L = -1, R = -1, T = -1, B = -1 };
            DwmExtendFrameIntoClientArea(Handle, ref margins);
            layer = new GenieLayer();
            int yes = 1;
            DwmSetWindowAttribute(layer.Handle, 3, ref yes, 4); // no show / hide animation of our own windows
            DwmSetWindowAttribute(Handle, 3, ref yes, 4);
            Cloak(true);
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0010 | 0x0002 | 0x0001 | 0x0040);
            vsync = new VsyncDriver(this, Step);
            gpu = GenieGpu.Create(screen);
            new System.Threading.Thread(Paint) { IsBackground = true, Name = "genie-draw", Priority = System.Threading.ThreadPriority.AboveNormal }.Start();
            watchdog.Tick += (s, e) => Cancel();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x20 | 0x8; // layered, tool window, no-activate, click-through, topmost
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); SetLayeredWindowAttributes(Handle, 0, 255, 2); }

        protected override bool ShowWithoutActivation { get { return true; } }

        public int EventLag;    // ms between Windows raising the minimize event and us hearing it
        long standMs, copyMs;

        // The common start: screen size, timers, and the stand-in thumbnail, which also gives the visible frame's size
        // (known even while the window is minimized). The saved rectangle includes the invisible resize borders; the visible
        // frame is centred in it and flush with its top.
        IntPtr armed;           // the front window whose stand-in thumbnail is ready (cloaked) before it is minimized
        Rectangle armedRect;

        // Cloaked: on screen as far as Windows is concerned, but not drawn. Uncloaking shows it in the very next frame.
        void Cloak(bool on) { int v = on ? 1 : 0; DwmSetWindowAttribute(Handle, 13, ref v, 4); } // DWMWA_CLOAK

        public bool Busy { get { return running; } }

        public bool Flying(IntPtr hwnd) { return running && minimizing && source == hwnd; }

        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hwnd);
        bool hovering;          // the stand-in lies over the window whose minimize button is under the pointer
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

        public bool Showing(IntPtr hwnd) { return hovering && armed == hwnd; }
        public bool Hovering { get { return hovering; } }
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);

        public void Hover(IntPtr hwnd)
        {
            if (running || (hovering && armed == hwnd)) return;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return; // closed or gone: its thumbnail would be the placeholder
            Rectangle seen;
            if (armed != hwnd) Arm(hwnd);
            if (!Armed(hwnd, out seen)) return;
            Place(Rectangle.Intersect(seen, screen), hwnd, true);
            Cloak(false);
            hovering = true;
            Copy(hwnd, true); // a click on the button is likely next
        }

        public void Unhover()
        {
            if (!hovering || running || IsIconic(armed)) return; // gone minimized: the stand-in is what is seen now
            hovering = false;
            Cloak(true);
        }
        public void Arm(IntPtr hwnd)
        {
            if (running) return;
            if (hovering && armed == hwnd) return; // a click on a background window's button also brings it forward
            // The next window can come forward before we hear of the minimize: the stand-in on show must stay.
            if (hovering && IsIconic(armed)) return;
            Disarm();
            Rectangle seen;
            if (!Genie.VisibleRect(hwnd, out seen)) return;
            if (DwmRegisterThumbnail(Handle, hwnd, out stand) != 0 || stand == IntPtr.Zero) { stand = IntPtr.Zero; return; }
            armed = hwnd;
            armedRect = seen;
            Place(Rectangle.Intersect(seen, screen), hwnd, false);
        }

        // Puts the stand-in thumbnail where the window is, cuts the overlay to the window's shape and stacks it.
        // underDock: below the dock even where the window reaches under it (nothing on screen may change).
        void Place(Rectangle at, IntPtr hwnd, bool underDock)
        {
            var props = new ThumbProps
            {
                flags = TNP_DEST | TNP_VISIBLE | TNP_OPACITY,
                dest = new RECT { Left = at.Left - screen.Left, Top = at.Top - screen.Top, Right = at.Right - screen.Left, Bottom = at.Bottom - screen.Top },
                opacity = 255,
                visible = 1
            };
            DwmUpdateThumbnailProperties(stand, ref props);
            // Above the dock while copying when the window overlaps it, so the dock's icons do not end up in the copy.
            DockForm dock = DockForm.Instance;
            bool under = dock != null && dock.IsHandleCreated && (underDock || !dock.Bounds.IntersectsWith(at));
            // Only the window's own rounded rectangle belongs to the overlay (the rest of it would be black).
            int dpi = GetDpiForWindow(hwnd), round = IsZoomed(hwnd) || IsIconic(hwnd) && at == Screen.PrimaryScreen.WorkingArea ? 0 : 16 * (dpi > 0 ? dpi : 96) / 96;
            int edge = underDock ? 1 : 0; // while only hovering, the window's own one pixel outline stays in view
            SetWindowRgn(Handle, CreateRoundRectRgn(at.Left - screen.Left + edge, at.Top - screen.Top + edge, at.Right - screen.Left + 1 - edge, at.Bottom - screen.Top + 1 - edge, round, round), false);
            // One native call shows and stacks it: Form.Show() costs tens of milliseconds, with nothing on screen meanwhile.
            SetWindowPos(Handle, under ? dock.Handle : new IntPtr(-1), 0, 0, 0, 0, 0x0010 | 0x0002 | 0x0001 | 0x0040);
        }

        public void Reveal() { Cloak(false); }

        public void Moved(IntPtr hwnd, Rectangle seen)
        {
            if (running || armed != hwnd) return;
            Unhover();
            armedRect = seen;
            Place(Rectangle.Intersect(seen, screen), hwnd, false);
        }

        public void Disarm() { if (!running) DropStand(); }

        public void Gone(IntPtr hwnd) { if (!running && armed == hwnd) DropStand(); }

        // Ready for this window, and where it was seen, if its size still is what the thumbnail reports (not resized since).
        public bool Armed(IntPtr hwnd, out Rectangle seen)
        {
            seen = armedRect;
            SZ size;
            return !running && armed == hwnd && stand != IntPtr.Zero && DwmQueryThumbnailSourceSize(stand, out size) == 0
                && size.cx == seen.Width && size.cy == seen.Height;
        }

        public void Aim(Point icon) { target = icon; }
        public void Go() { if (phase == 2 && shot != null && copyMs == 0) Step(); }

        bool Setup(IntPtr src, Rectangle restRect, Point icon, bool minimizing, out int radius)
        {
            source = src;
            target = icon;
            this.minimizing = minimizing;
            radius = 0;
            fxStyle = SetCfg.Get("genie-style") ?? "genie"; // read once per effect, not per frame
            Durations(SetCfg.Get("genie-speed"), out minimizeMs, out restoreMs);

            Rectangle now = Screen.PrimaryScreen.Bounds;
            if (now != screen) { screen = now; Bounds = now; }
            since.Restart();
            frames = 0; sumMs = maxMs = gapMs = firstMs = presentMs = 0; standMs = copyMs = 0; readyAge = -1;

            if (armed != src || stand == IntPtr.Zero)
            {
                DropStand();
                if (DwmRegisterThumbnail(Handle, src, out stand) != 0 || stand == IntPtr.Zero) { stand = IntPtr.Zero; return false; }
            }
            armed = IntPtr.Zero;
            hovering = false;
            SZ ts;
            if (DwmQueryThumbnailSourceSize(stand, out ts) == 0)
            {
                Rectangle at;
                if (minimizing && Genie.LastSeen(src, out at) && at.Width == ts.cx && at.Height == ts.cy) restRect = at; // exactly where it was
                int dx = restRect.Width - ts.cx, dy = restRect.Height - ts.cy;
                if (ts.cx > 0 && ts.cy > 0 && dx >= 0 && dx <= 48 && dy >= 0 && dy <= 48)
                    restRect = new Rectangle(restRect.X + dx / 2, restRect.Y, ts.cx, ts.cy);
            }
            // Only what is on screen can be copied from it.
            rest = Rectangle.Intersect(restRect, screen);
            if (rest.Width < 40 || rest.Height < 40) return false;
            bool maximized = rest == Screen.PrimaryScreen.WorkingArea || rest == screen;
            int dpi = GetDpiForWindow(src);
            radius = maximized ? 0 : 8 * (dpi > 0 ? dpi : 96) / 96;
            shot = null; shotFailed = false; snap = null; keepSnap = false;
            frameT = 0; handover = 0; settle = 0;
            return true;
        }

        // The start of a minimize without a pause: when a minimize is likely (the pointer reaches the minimize button, a Win key is
        // held) the window is copied in memory (never written anywhere) on a low-priority thread. Nothing is copied at other times:
        // copies made when a window came to the front or on a timer were suspected of making the screen flicker.
        Snap ready;
        IntPtr readyWindow;
        int readyAt;
        int readyAge = -1;      // the age of the ready copy this flight used; -1: it made its own
        bool copying;
        const int ReadyFor = 2600; // an older copy is not used: the window may look different by now

        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);

        // The window's area as it is on screen, if no other window lies over any part of it.
        bool Uncovered(IntPtr hwnd, out Rectangle area)
        {
            Rectangle seen;
            area = Rectangle.Empty;
            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || !Genie.VisibleRect(hwnd, out seen)) return false;
            area = Rectangle.Intersect(seen, screen);
            if (area.Width < 40 || area.Height < 40) return false;
            for (int i = 0; i < 7; i++)
                for (int j = 0; j < 5; j++)
                    if (GetAncestor(WindowFromPoint(new Point(area.Left + 12 + (area.Width - 25) * i / 6, area.Top + 12 + (area.Height - 25) * j / 4)), 2) != hwnd) return false;
            return true;
        }

        int CornerRadius(IntPtr hwnd, Rectangle area)
        {
            if (area == Screen.PrimaryScreen.WorkingArea || area == screen) return 0; // maximized
            int dpi = GetDpiForWindow(hwnd);
            return 8 * (dpi > 0 ? dpi : 96) / 96;
        }

        // upload: also hand it to the graphics card now (a minimize is likely next).
        void Copy(IntPtr hwnd, bool upload)
        {
            Rectangle area;
            if (running || copying || !Genie.Animatable(hwnd) || !Uncovered(hwnd, out area)) return;
            int radius = CornerRadius(hwnd, area), gen = generation;
            bool smaller = !UseGpu;
            copying = true;
            var worker = new System.Threading.Thread(() =>
            {
                Snap s = null;
                try { s = Snap.Grab(area, radius, smaller); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        copying = false;
                        Rectangle now;
                        // Thrown away if anything happened meanwhile: an effect, a move, a minimize, a window over it.
                        if (s == null || running || gen != generation || !Uncovered(hwnd, out now) || now != area) { if (s != null) s.Dispose(); return; }
                        DropReady();
                        ready = s; readyWindow = hwnd; readyAt = Environment.TickCount;
                        if (upload && UseGpu) { try { gpu.Keep(s.Bits[0], s.W, s.H, s); } catch (Exception ex) { Program.Log(ex); } }
                    }));
                }
                catch { if (s != null) s.Dispose(); copying = false; } // the dock is closing
            });
            worker.IsBackground = true;
            worker.Priority = System.Threading.ThreadPriority.BelowNormal;
            worker.Start();
        }

        void DropReady()
        {
            if (ready != null) { ready.Dispose(); ready = null; }
            readyWindow = IntPtr.Zero;
        }

        // The ready copy, if it is of this window, where it is now, and recent; the caller owns it.
        Snap TakeReady(IntPtr hwnd, Rectangle area)
        {
            if (ready == null || readyWindow != hwnd || ready.At != area || unchecked(Environment.TickCount - readyAt) > ReadyFor) return null;
            Snap s = ready;
            readyAge = unchecked(Environment.TickCount - readyAt);
            ready = null; readyWindow = IntPtr.Zero;
            return s;
        }

        // ---- maximize / restore of the Settings window (see Genie.Zoom): phases 10 still picture shown, 11 window changing,
        // then removed in one step
        Action zoomChange;
        Rectangle zoomFrom, glideTo;
        long glideStart, fadeStart;
        volatile bool zoomChanged;

        public bool CanZoom { get { return !running && UseGpu; } }

        void SetShown(IntPtr hwnd, bool shown) { int v = shown ? 0 : 1; DwmSetWindowAttribute(hwnd, 13, ref v, 4); }

        Action popCovered;
        int popMs;
        float popSolid;
        bool popShrink;
        volatile bool popHidden;

        public bool Pop(Bitmap picture, Rectangle at, bool open, int ms, float solid, Action covered, Action done, Point from)
        {
            if (running || !UseGpu || !screen.Contains(at)) return false;
            DropStand();
            Cloak(true);
            DockForm dock = DockForm.Instance;
            try
            {
                var data = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try { gpu.Still(data.Scan0, picture, screen, at, dock != null && dock.IsHandleCreated ? dock.Handle : new IntPtr(-1)); gpu.From = from; if (open) gpu.Pop(true, ms, solid); else gpu.Hold(solid); }
                finally { picture.UnlockBits(data); }
            }
            catch (Exception ex) { Program.Log(ex); try { gpu.Hide(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } return false; }
            source = IntPtr.Zero; snap = null; keepSnap = false; minimizing = false; onGpu = false;
            running = true; phase = 20; popCovered = covered; popMs = ms; popSolid = solid; popShrink = !open; popHidden = covered == null; zoomChange = done; zoomChanged = false;
            clock.Restart();
            vsync.Wake();
            watchdog.Stop();
            watchdog.Start();
            return true;
        }

        void PopStep()
        {
            DockForm dock = DockForm.Instance;
            if (!gpu.Committed && clock.ElapsedMilliseconds < 120) return;
            if (popCovered != null) { Action c = popCovered; popCovered = null; DwmFlush(); dock.BeginInvoke(new Action(() => { try { c(); } finally { popHidden = true; } })); return; }
            // closing: the picture stays still until the real window is gone, else both show at once as a double image
            if (popShrink)
            {
                if (!popHidden) return;
                popShrink = false; DwmFlush(); gpu.Pop(false, popMs, popSolid); clock.Restart();
                return;
            }
            if (clock.ElapsedMilliseconds < popMs + 20) return;
            if (zoomChange != null)
            {
                Action done = zoomChange; zoomChange = null;
                dock.BeginInvoke(new Action(() => { try { done(); } catch (Exception ex) { Program.Log(ex); } finally { zoomChanged = true; } }));
                return;
            }
            if (!zoomChanged) return;
            DwmFlush(); // the real window is on screen under the picture
            Cancel();
        }

        public bool Zoom(IntPtr hwnd, Action change, Rectangle target)
        {
            Rectangle from;
            if (running || !UseGpu || !Genie.VisibleRect(hwnd, out from)) return false;
            DropStand();
            Cloak(true);
            from = Rectangle.Intersect(from, screen);
            if (from.Width < 40 || from.Height < 40) return false;
            Snap s = Snap.Grab(from, CornerRadius(hwnd, from), false);
            if (s == null) return false;
            DockForm dock = DockForm.Instance;
            try { gpu.Still(s.Bits[0], s, screen, from, dock != null && dock.IsHandleCreated ? dock.Handle : new IntPtr(-1)); }
            catch (Exception ex) { Program.Log(ex); s.Dispose(); return false; }
            source = hwnd; snap = s; keepSnap = false; minimizing = false; onGpu = false;
            running = true; phase = 10; zoomChange = change; zoomFrom = from; zoomChanged = false; glideTo = target;
            glideStart = -1; fadeStart = -1;
            clock.Restart();
            vsync.Wake();
            watchdog.Stop();
            watchdog.Start();
            return true;
        }

        void ZoomStep()
        {
            if (phase == 20) { PopStep(); return; }
            if (phase == 10)
            {
                if (!gpu.Committed && clock.ElapsedMilliseconds < 120) return;
                DwmFlush(); // the picture is on screen: the window under it may go
                SetShown(source, false);
                // The picture starts gliding at once, while the window changes underneath it.
                if (!glideTo.IsEmpty && Motion.Scale > 0) { glideStart = clock.ElapsedMilliseconds; gpu.Glide(zoomFrom, glideTo, (int)(280 * Motion.Scale)); }
                Action change = zoomChange; zoomChange = null;
                DockForm dock = DockForm.Instance;
                phase = 11;
                dock.BeginInvoke(new Action(() => { try { change(); } catch (Exception ex) { Program.Log(ex); } finally { zoomChanged = true; } }));
            }
            else if (phase == 11)
            {
                Rectangle to;
                if (fadeStart >= 0)
                {
                    if (clock.ElapsedMilliseconds - fadeStart >= (int)(160 * Motion.Scale)) Cancel();
                    return;
                }
                if (!zoomChanged) return;
                if (!Genie.VisibleRect(source, out to)) { Cancel(); return; }
                to = Rectangle.Intersect(to, screen);
                if (glideStart >= 0 && clock.ElapsedMilliseconds - glideStart < (int)(280 * Motion.Scale)) return; // let the glide finish
                // No animation of the picture: stretching it to the new shape distorts everything in it, and fading it
                // over the new layout shows two windows at once. It covers the change, then gives way in one step.
                SetShown(source, true);
                var form = Control.FromHandle(source) as SettingsForm;
                if (form != null) form.BeginInvoke(new Action(form.ZoomDone));
                var amon = Control.FromHandle(source) as TaskMgr;
                if (amon != null) amon.BeginInvoke(new Action(amon.ZoomDone));
                var own = Control.FromHandle(source) as MacWindow;
                if (own != null) own.BeginInvoke(new Action(own.ZoomDone));
                DwmFlush(); // the real window is on screen under the picture
                Program.Log(string.Format("GENIE zoom {0}x{1} to {2}x{3}, window ready after {4} ms", zoomFrom.Width, zoomFrom.Height, to.Width, to.Height, clock.ElapsedMilliseconds));
                // Activity Monitor: the glided picture is not the window's exact shape, so it dissolves into it, never blinks off.
                if (glideStart >= 0) { fadeStart = clock.ElapsedMilliseconds; gpu.FadeOut((int)(160 * Motion.Scale)); return; }
                Cancel();
            }
        }

        // Starts the minimize effect. False when it cannot be done (the window then just minimizes).
        public bool Begin(IntPtr src, Rectangle restRect, Point icon)
        {
            int radius;
            if (!Setup(src, restRect, icon, true, out radius)) return false;
            // Show the window as one stand-in thumbnail exactly where it was, wait for DWM to compose it, then copy the
            // screen on a worker thread so the copying never holds the frame loop.
            running = true;
            phase = 2;
            Place(rest, src, false);
            Cloak(false);
            standMs = since.ElapsedMilliseconds;
            Snap made = TakeReady(src, rest);
            if (made != null)
            {
                // Played from the ready copy as soon as the caller has said where to (the next message).
                lock (gate) shot = made;
                clock.Restart();
                vsync.Wake();
                watchdog.Stop();
                watchdog.Start();
                BeginInvoke(new Action(() => { if (phase == 2) Step(); }));
                return true;
            }
            Rectangle area = rest;
            int gen = generation;
            bool smaller = !UseGpu;
            var worker = new System.Threading.Thread(() =>
            {
                Snap s = null;
                var took = Stopwatch.StartNew();
                try { for (int i = 0; i < Compose; i++) DwmFlush(); s = Snap.Grab(area, radius, smaller); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // once the stand-in is on screen
                lock (gate)
                {
                    if (gen != generation) { if (s != null) s.Dispose(); } // cancelled meanwhile: not the next effect's picture
                    else if (s == null) shotFailed = true;
                    else { copyMs = took.ElapsedMilliseconds; shot = s; if (IsHandleCreated) BeginInvoke(new Action(() => { if (phase == 2) Step(); })); } // at once, not at the next tick
                }
            });
            worker.IsBackground = true;
            worker.Start();
            clock.Restart();
            vsync.Wake();
            watchdog.Stop();
            watchdog.Start();
            return true;
        }

        public static bool CopyPlace(IntPtr hwnd, out Rectangle at, out Point into)
        {
            lock (cache) { foreach (var kv in cache) if (kv.Key == hwnd) { at = kv.Value.At; into = kv.Value.Into; return true; } }
            at = Rectangle.Empty; into = Point.Empty;
            return false;
        }

        public bool Restoring(IntPtr hwnd) { return running && !minimizing && source == hwnd; }

        public void Restored(IntPtr hwnd) { if (running && minimizing && source == hwnd) Cancel(); }

        // Flies the copy made when the window was minimized out of the dock. The real window stays minimized until the copy
        // has reached full size, so there is never a second picture of it.
        public bool BeginRestore(IntPtr src, Rectangle restRect, Point icon, Action restore)
        {
            int radius;
            if (!Setup(src, restRect, icon, false, out radius)) return false;
            DropStand();
            Snap c = TakeCached(src, rest);
            if (c == null) return false;
            snap = c;
            DockForm dock = DockForm.Instance;
            if (dock != null && dock.IsHandleCreated) dock.BeginInvoke(new Action(() => dock.HideTile(src))); // it leaves its tile
            running = true;
            phase = 2;
            StartPlaying();
            if (phase != 3) return false;
            pendingRestore = restore;
            return true;
        }

        void RestoreReal()
        {
            Action r = pendingRestore;
            pendingRestore = null;
            if (r == null) return;
            try { r(); } catch (Exception ex) { Program.Log(ex); }
        }
        GenieGpu gpu;           // null when the graphics card cannot be used
        bool onGpu, flying;     // this flight is the card's; its animation is known to run
        double uploadMs;
        bool UseGpu { get { return gpu != null && SetCfg.GetBool("gpu-render", true); } }

        // Hands the whole flight to the compositor. False: draw it on the processor instead.
        bool StartGpu()
        {
            if (!UseGpu) return false;
            try
            {
                DockForm dock = DockForm.Instance;
                // Under the dock, so the window disappears into its icon.
                IntPtr under = dock != null && dock.IsHandleCreated ? dock.Handle : new IntPtr(-1);
                double a = since.Elapsed.TotalMilliseconds;
                gpu.Fly(snap.Bits[0], snap, screen, rest, target, IconSize, minimizing, fxStyle, minimizing ? minimizeMs : restoreMs, under);
                uploadMs = since.Elapsed.TotalMilliseconds - a;
            }
            catch (Exception ex)
            {
                Program.Log("GENIE on the graphics card failed, drawing on the processor from now on: " + ex);
                try { gpu.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                gpu = null;
                return false;
            }
            // The stand-in stays right under the strips until their first frame is certainly on screen.
            if (stand != IntPtr.Zero) SetWindowPos(Handle, gpu.Handle, 0, 0, 0, 0, 0x0010 | 0x0002 | 0x0001);
            onGpu = true; flying = false;
            handover = stand != IntPtr.Zero ? HandoverFrames : 0;
            phase = 3;
            clock.Restart();
            vsync.Wake();
            watchdog.Stop();
            watchdog.Start();
            return true;
        }

        // A tick of a flight the compositor is running: only the hand-over and the end are ours.
        void Watch()
        {
            double total = minimizing ? minimizeMs : restoreMs;
            if (!flying)
            {
                if (!gpu.Committed && clock.ElapsedMilliseconds < 250) return;
                flying = true;
                firstMs = since.Elapsed.TotalMilliseconds;
                clock.Restart();
                return;
            }
            if (handover > 0 && --handover == 0) { Cloak(true); DropStand(); }
            if (clock.Elapsed.TotalMilliseconds < GenieGpu.LeadMs + total + 20) return;
            if (minimizing) Cancel();
            else { phase = 4; settle = SettleFrames; RestoreReal(); } // the real window appears under the last picture, then it goes
        }

        readonly object gate = new object();
        int generation;         // bumped by Cancel, so a late screen copy is thrown away
        readonly Stopwatch since = new Stopwatch(); // from the event, for the log line
        int frames;
        double sumMs, maxMs, gapMs, firstMs, lastEnd;

        bool cancelAsked;       // Cancel arrived during a frame: freeing the bitmap then would crash the dock
        public bool Drawing { get; private set; }
        double presentMs;

        // Shows the frame for time t and starts drawing the one after it ('step' later) on other cores meanwhile.
        void Draw(double t, double step)
        {
            double a = since.Elapsed.TotalMilliseconds;
            Drawing = true;
            try
            {
                Picture now;
                if (ahead) { now = Painted(); if (t >= 1 && now.T < 1) now = Render(1, now.Buffer); } // the last frame is exact
                else now = Render(t, 0);
                if (t < 1)
                {
                    paintT = Math.Min(1, t + step);
                    paintBuffer = (now.Buffer + 1) % Buffers;
                    paintDone.Reset();
                    ahead = true;
                    paintGo.Set();
                }
                Present(now);
            }
            finally { Drawing = false; }
            double b = since.Elapsed.TotalMilliseconds;
            if (frames == 0) firstMs = b; else gapMs = Math.Max(gapMs, b - lastEnd);
            lastEnd = b; frames++; sumMs += b - a; maxMs = Math.Max(maxMs, b - a);
            if (cancelAsked) { cancelAsked = false; Cancel(); }
        }

        static Snap TakeCached(IntPtr hwnd, Rectangle r)
        {
            lock (cache)
            {
                for (int i = 0; i < cache.Count; i++)
                    if (cache[i].Key == hwnd)
                    {
                        Snap s = cache[i].Value;
                        cache.RemoveAt(i);
                        if (s.W == r.Width && s.H == r.Height) return s;
                        s.Dispose();
                        return null;
                    }
            }
            return null;
        }

        static void Remember(IntPtr hwnd, Snap s)
        {
            lock (cache)
            {
                for (int i = cache.Count - 1; i >= 0; i--)
                    if (cache[i].Key == hwnd) { cache[i].Value.Dispose(); cache.RemoveAt(i); }
                cache.Add(new KeyValuePair<IntPtr, Snap>(hwnd, s));
                while (cache.Count > 5) { cache[0].Value.Dispose(); cache.RemoveAt(0); }
            }
        }

        // Ends the animation (or does nothing if none is running): a pending restore done, layer and stand-in hidden, memory released.
        // Before the picture leaves the screen: the tile it went into (or came out of) is brought up to date.
        void Tile()
        {
            DockForm dock = DockForm.Instance;
            if (!running || source == IntPtr.Zero || dock == null || !dock.IsHandleCreated) return;
            IntPtr hwnd = source;
            try
            {
                if (minimizing && snap != null && MinimizedDock.On) MinimizedDock.Use(hwnd, snap.Bits[0], snap.W, snap.H);
                var done = dock.BeginInvoke(new Action(() => dock.SettleTile(hwnd)));
                if (done.AsyncWaitHandle.WaitOne(60)) DwmFlush(); // the tile is on screen before the effect goes
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public void Cancel()
        {
            if (Drawing) { cancelAsked = true; return; }
            if (phase >= 10)
            {
                // never leave the window hidden, whatever stopped this
                Action pending = zoomChange; zoomChange = null;
                DockForm d = DockForm.Instance;
                if (pending != null && d != null && d.IsHandleCreated) d.BeginInvoke(pending);
                SetShown(source, true);
                watchdog.Stop(); vsync.Sleep();
                try { gpu.Hide(); } catch (Exception ex) { Program.Log(ex); }
                running = false; phase = 0;
                Snap z = snap; snap = null; if (z != null) z.Dispose();
                return;
            }
            Tile();
            if (ahead)
            {
                Drawing = true; // events that arrive while we wait are handled afterwards
                try { Painted(); } catch (Exception ex) { Program.Log(ex); } finally { Drawing = false; cancelAsked = false; }
            }
            watchdog.Stop();
            vsync.Sleep();
            bool flew = running;
            if (onGpu)
            {
                Program.Log(string.Format("GENIE {0} {1} {2}x{3} on the graphics card: event lag {4} ms, stand-in {5} ms, copy {6} ms, upload {7:0} ms, moving from {8:0} ms, {9}, flight {10:0} ms, ready copy {11}",
                    minimizing ? "min" : "restore", fxStyle, rest.Width, rest.Height, minimizing ? EventLag : 0, standMs, copyMs, uploadMs, firstMs, flying ? "played" : "not confirmed", minimizing ? minimizeMs : restoreMs, !minimizing ? "-" : readyAge < 0 ? "no" : readyAge + " ms old"));
                onGpu = false;
                try { gpu.Hide(); } catch (Exception ex) { Program.Log(ex); }
            }
            else if (running && frames == 0) Program.Log("GENIE ended before the first frame, phase " + phase + ", after " + since.ElapsedMilliseconds + " ms");
            running = false;
            phase = 0;
            RestoreReal();
            if (frames > 0)
                Program.Log(string.Format("GENIE {0} {1} {2}x{3}: event lag {10} ms, stand-in {11} ms, copy {12} ms, first frame {4:0} ms, frames {5} in {6:0} ms, draw avg {7:0.0} max {8:0.0} ms (handing the bitmap to Windows {13:0.0}), gap max {9:0.0} ms",
                    minimizing ? "min" : "restore", fxStyle, rest.Width, rest.Height, firstMs, frames, lastEnd - firstMs, sumMs / frames, maxMs, gapMs, minimizing ? EventLag : 0, standMs, copyMs, presentMs / frames));
            frames = 0;
            lock (gate) { generation++; if (shot != null) { shot.Dispose(); shot = null; } shotFailed = false; }
            if (layer != null && !layer.IsDisposed) ShowWindow(layer.Handle, 0);
            DropStand();
            if (!IsDisposed) Cloak(true);
            Snap s = snap;
            snap = null;
            if (s != null && !keepSnap) { try { s.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
            if (flew)
            {
                Genie.Rebuild();
                if (!IsDisposed) BeginInvoke(new Action(() => { if (!running && armed == IntPtr.Zero) Genie.ReadyFront(); }));
            }
        }

        void DropStand()
        {
            armed = IntPtr.Zero;
            if (hovering) { hovering = false; if (!running) Cloak(true); }
            if (stand != IntPtr.Zero) { try { DwmUnregisterThumbnail(stand); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } stand = IntPtr.Zero; }
        }

        // The copy exists: build the layer's bitmap and draw the first frame (the window exactly where it was, or, restoring,
        // collapsed in the icon).
        void StartPlaying()
        {
            Rectangle iconBox = new Rectangle(target.X - 60, rest.Top - 8, 120, Math.Max(0, target.Y + 88 - rest.Top));
            baseRect = Rectangle.Intersect(screen, Rectangle.Union(Rectangle.Inflate(rest, 8, 0), iconBox));
            if (minimizing) snap.Into = target;
            if (StartGpu()) return;
            if (!MakeDib(baseRect.Width, baseRect.Height)) { Cancel(); return; }
            Draw(0, 1000.0 / 120 / (minimizing ? minimizeMs : restoreMs));
            if (!running) return;
            DockForm dock = DockForm.Instance;
            // Under the dock, so the window disappears into its icon.
            IntPtr after = dock != null && dock.IsHandleCreated ? dock.Handle : new IntPtr(-1);
            SetWindowPos(layer.Handle, after, 0, 0, 0, 0, 0x0010 | 0x0002 | 0x0001 | 0x0040);
            if (stand != IntPtr.Zero)
            {
                SetWindowPos(Handle, layer.Handle, 0, 0, 0, 0, 0x0010 | 0x0002 | 0x0001); // the stand-in stays right under the first frame
                handover = HandoverFrames;
            }
            clock.Restart();
            frameT = 0;
            phase = 3;
            vsync.Wake();
            watchdog.Stop();
            watchdog.Start();
        }

        // Made at start-up (on the UI thread) so the first effect has no hitch: the bitmap, its memory and the drawing code.
        public void Prepare()
        {
            if (!MakeDib(screen.Width, screen.Height)) return;
            for (int b = 0; b < Buffers; b++)
                for (long i = 0, n = (long)dibWide * dibHigh; i < n; i += 1024) ((uint*)dibBits[b])[i] = 0;
            foreach (string name in new[] { "Render", "Present", "DrawRow", "Mix", "Soften", "Sides" })
            {
                var m = typeof(GenieOverlay).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (m != null) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle);
            }
            System.Threading.Tasks.Parallel.For(0, 64, i => { });
        }

        bool MakeDib(int w, int h)
        {
            if (dib[Buffers - 1] != IntPtr.Zero && w <= dibWide && h <= dibHigh) return true;
            ReleaseDib();
            for (int b = 0; b < Buffers; b++)
            {
                var bi = new DibHeader { size = Marshal.SizeOf(typeof(DibHeader)), width = w, height = -h, planes = 1, bpp = 32 };
                dib[b] = CreateDIBSection(IntPtr.Zero, ref bi, 0, out dibBits[b], IntPtr.Zero, 0);
                if (dib[b] == IntPtr.Zero || dibBits[b] == IntPtr.Zero) { ReleaseDib(); return false; }
                dibDc[b] = CreateCompatibleDC(IntPtr.Zero);
                dibOld[b] = SelectObject(dibDc[b], dib[b]);
            }
            dibWide = w; dibHigh = h;
            return true;
        }

        void ReleaseDib()
        {
            for (int b = 0; b < Buffers; b++)
            {
                if (dibDc[b] != IntPtr.Zero) { SelectObject(dibDc[b], dibOld[b]); DeleteDC(dibDc[b]); dibDc[b] = IntPtr.Zero; }
                if (dib[b] != IntPtr.Zero) { DeleteObject(dib[b]); dib[b] = IntPtr.Zero; }
                dibBits[b] = IntPtr.Zero;
            }
        }
        void Step()
        {
            if (!running || IsDisposed) return;
            if (phase == 2)
            {
                Snap s = shot;
                if (s != null) { snap = s; shot = null; keepSnap = true; Remember(source, s); StartPlaying(); }
                else if (shotFailed || clock.ElapsedMilliseconds > 900) { Program.Log("GENIE skipped: screen copy " + (shotFailed ? "failed" : "timed out")); Cancel(); }
                return;
            }
            if (phase >= 10) { ZoomStep(); return; }
            if (phase == 4)
            {
                if (!IsIconic(source)) // else the watchdog ends it
                {
                    if (settle == SettleFrames) { settle = 0; shownAt = Environment.TickCount; }
                    else if (unchecked(Environment.TickCount - shownAt) >= SettleMs) { DwmFlush(); Cancel(); }
                }
                return;
            }
            if (phase != 3) return;
            if (onGpu) { Watch(); return; }

            double total = minimizing ? minimizeMs : restoreMs;
            // Even pacing: each frame advances by about one refresh interval. A tick the message loop delivered late (or early)
            // would otherwise jump the animation by that error, which reads as stutter. Within 0.75..1.35 refreshes of the
            // real elapsed gap it is smoothed; beyond that the clock wins (a real stall must not slow the whole effect).
            double now = clock.Elapsed.TotalMilliseconds;
            double dtMs = Math.Max(4, Math.Min(34, vsync.Dt * 1000));
            double adv = now - frameT;
            if (adv > dtMs * 2.5) frameT = now;
            else frameT += Math.Max(dtMs * 0.75, Math.Min(dtMs * 1.35, adv));
            frameT = Math.Min(frameT, now + dtMs);
            double t = Math.Min(1.0, frameT / total);
            Draw(t, dtMs / total);
            if (!running) return;
            if (handover > 0 && --handover == 0) { Cloak(true); DropStand(); }
            if (frameT >= total)
            {
                if (minimizing) Cancel();
                else { phase = 4; settle = SettleFrames; RestoreReal(); } // the real window appears under the last frame, then it goes
            }
        }

        static double Ease(double x)
        {
            x = Math.Max(0, Math.Min(1, x));
            return x * x * (3 - 2 * x); // smoothstep
        }

        // Time curve of the whole effect. macOS sucks the window in with an accelerating pull: a gentle start, fast into the
        // icon. A symmetric smoothstep would crawl at the end, so blend it with an ease-in; f(0) = 0, f(1) = 1, f'(1) > 0.
        static double Pull(double x)
        {
            x = Math.Max(0, Math.Min(1, x));
            return 0.35 * x * x * (3 - 2 * x) + 0.65 * Math.Pow(x, 2.2);
        }

        // The funnel's two sides at screen height y: S-curves from the window's top corners to the icon, bent by 'bend'.
        void Sides(double y, double bend, out double l, out double r)
        {
            double iconTop = target.Y - IconSize / 2;
            double along = Math.Max(0, Math.Min(1, (y - rest.Top) / Math.Max(40, iconTop - rest.Top)));
            double curve = (1 - Math.Cos(Math.PI * along)) / 2 * bend;
            l = rest.Left + (target.X - IconSize / 2 - rest.Left) * curve;
            r = rest.Right + (target.X + IconSize / 2 - rest.Right) * curve;
        }

        // t runs 0 -> 1 in time. Minimizing: the window goes from its place into the icon. Restoring: the reverse.
        // Draws the whole frame into one of the bitmaps (on any thread; one frame at a time).
        // macOS's genie is two overlapping motions (curves after Muelle, github.com/crafter-station/Muelle, MIT): the side
        // edges bend into a funnel, and the picture slides down between them into the icon. A row's width depends only on
        // where it is on screen, so the picture narrows as it travels.
        Picture Render(double t, int buffer)
        {
            Snap s = snap;
            if (s == null || dibBits[buffer] == IntPtr.Zero) return new Picture { T = t, Buffer = buffer };
            double p = minimizing ? t : 1 - t; // 0 = window in place, 1 = inside the icon
            bool genie = fxStyle != "scale" && fxStyle != "fade";
            double imgTop, imgBottom, end, bend = 0, flatL = 0, flatR = 0;
            int alpha = 255;
            if (genie)
            {
                bend = Ease(p / BendEnd);
                double slide = Math.Max(0, Math.Min(1, (p - SlideStart) / (1 - SlideStart)));
                slide *= slide; // accelerating, like something being pulled in
                double mouth = target.Y + IconSize / 2;
                double shift = slide * Math.Max(0, mouth - rest.Top);
                imgTop = rest.Top + shift;
                imgBottom = rest.Bottom + shift;
                // What has passed the icon is gone; a window that reaches below it is shown whole at first.
                end = Math.Min(imgBottom, mouth + Math.Max(0, rest.Bottom - mouth) * (1 - slide));
            }
            else
            {
                double u = Ease(Pull(p));
                double cx = rest.Left + rest.Width / 2.0, midY = rest.Top + rest.Height / 2.0;
                if (fxStyle == "scale")
                {
                    double centre = cx + (target.X - cx) * u, half = rest.Width / 2.0 * (1 - 0.92 * u);
                    flatL = centre - half; flatR = centre + half;
                    imgTop = rest.Top + (target.Y - rest.Top) * u;
                    imgBottom = rest.Bottom + (target.Y - rest.Bottom) * u;
                    if (u > FadeFrom) alpha = (int)Math.Round(255 * (1 - u) / (1 - FadeFrom));
                }
                else
                {
                    double sc = 1 - 0.06 * u;
                    flatL = cx - rest.Width / 2.0 * sc; flatR = cx + rest.Width / 2.0 * sc;
                    imgTop = midY - rest.Height / 2.0 * sc; imgBottom = midY + rest.Height / 2.0 * sc;
                    alpha = (int)Math.Round(255 * (1 - u));
                }
                end = imgBottom;
            }

            double minX = flatL, maxX = flatR;
            if (genie)
            {
                double l1, r1, l2, r2;
                Sides(imgTop, bend, out l1, out r1);
                Sides(end, bend, out l2, out r2);
                minX = Math.Min(l1, l2); maxX = Math.Max(r1, r2);
            }
            int top = Math.Max(baseRect.Top, (int)Math.Floor(imgTop));
            int bottom = Math.Min(baseRect.Bottom, (int)Math.Ceiling(end));
            int left = Math.Max(baseRect.Left, (int)Math.Floor(minX - MaxRamp));
            int right = Math.Min(baseRect.Right, (int)Math.Ceiling(maxX + MaxRamp));
            if (bottom - top < 1 || right <= left || alpha <= 0 || imgBottom - imgTop < 0.5)
            {
                // Nothing to see: one clear pixel, so the window never shows the previous effect's picture.
                top = baseRect.Top; bottom = top + 1; left = baseRect.Left; right = left + 1; alpha = 0; imgTop = imgBottom = end = top - 1;
            }
            int rows = bottom - top;
            if (rowSrc.Length < rows) { rowSrc = new double[rows + 64]; rowL = new double[rows + 64]; rowR = new double[rows + 64]; rowWl = new double[rows + 64]; rowWr = new double[rows + 64]; }

            // For every screen row: which source row is there, where its ends are and how soft they are.
            for (int i = 0; i < rows; i++)
            {
                double yc = top + i + 0.5;
                if (yc < imgTop || yc >= end) { rowSrc[i] = -1; continue; }
                rowSrc[i] = (yc - imgTop) / (imgBottom - imgTop) * s.H;
                double l = flatL, r = flatR, wl = 1, wr = 1;
                if (genie)
                {
                    double la, ra, lb, rb;
                    Sides(yc, bend, out l, out r);
                    Sides(yc - 0.5, bend, out la, out ra);
                    Sides(yc + 0.5, bend, out lb, out rb);
                    // Where an edge runs nearly flat it moves several pixels per row: soften over that distance (no stair steps).
                    wl = Math.Max(1, Math.Min(MaxRamp, Math.Abs(lb - la)));
                    wr = Math.Max(1, Math.Min(MaxRamp, Math.Abs(rb - ra)));
                }
                rowL[i] = l; rowR[i] = r; rowWl[i] = wl; rowWr[i] = wr;
            }

            double squeeze = s.H / Math.Max(0.5, imgBottom - imgTop); // source rows per screen row
            int dibW = dibWide, baseL = baseRect.Left, baseT = baseRect.Top;
            IntPtr bitsPtr = dibBits[buffer];
            double[] rs = rowSrc, rl = rowL, rr = rowR, ql = rowWl, qr = rowWr;
            var sn = s;
            System.Threading.Tasks.Parallel.For(0, rows, i => DrawRow(sn, bitsPtr, dibW, baseL, baseT, left, right, top + i, rs[i], rl[i], rr[i], ql[i], qr[i], squeeze));

            return new Picture { T = t, Buffer = buffer, Left = left, Top = top, Width = right - left, Height = bottom - top, Alpha = Math.Max(0, Math.Min(255, alpha)) };
        }

        // Hands a drawn frame to the layered window, in one call.
        void Present(Picture f)
        {
            if (f.Width < 1) return;
            var origin = new PT { X = f.Left, Y = f.Top };
            var size = new SZ { cx = f.Width, cy = f.Height };
            var srcPt = new PT { X = f.Left - baseRect.Left, Y = f.Top - baseRect.Top };
            var blend = new BLEND { Op = 0, Flags = 0, Alpha = (byte)f.Alpha, Format = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA
            double before = since.Elapsed.TotalMilliseconds;
            UpdateLayeredWindow(layer.Handle, IntPtr.Zero, ref origin, ref size, dibDc[f.Buffer], ref srcPt, 0, ref blend, 2);
            presentMs += since.Elapsed.TotalMilliseconds - before;
            if ((GetWindowLong(layer.Handle, -16) & 0x10000000) == 0) ShowWindow(layer.Handle, 4); // SW_SHOWNOACTIVATE
        }
        // One screen row: clears the area around the window, then samples the copy (bilinear, from the half-size copy that
        // matches the squeeze) across the row's width, with a soft one pixel edge.
        static void DrawRow(Snap s, IntPtr bits, int dibW, int baseL, int baseT, int left, int right, int y, double srcRow, double L, double R, double wl, double wr, double ySqueeze)
        {
            uint* dst = (uint*)bits + (long)(y - baseT) * dibW + (left - baseL);
            int width = right - left;
            if (srcRow < 0 || R - L < 0.5) { for (int x = 0; x < width; x++) dst[x] = 0; return; }
            int iL = Math.Max(left, (int)Math.Floor(L - (wl - 1) / 2)), iR = Math.Min(right, (int)Math.Ceiling(R + (wr - 1) / 2));
            for (int x = 0; x < iL - left; x++) dst[x] = 0;
            for (int x = iR - left; x < width; x++) dst[x] = 0;

            double xStep = s.W / (R - L);
            int lv = 0;
            double sq = Math.Max(Math.Max(xStep, ySqueeze), 1.0);
            while (lv + 1 < s.Count && sq >= 1.6) { sq /= 2; lv++; }
            uint* src = (uint*)s.Bits[lv];
            int lw = s.LW[lv], lh = s.LH[lv];
            double inv = 1.0 / (1 << lv);
            double fy = srcRow * inv - 0.5;
            int y0 = (int)Math.Floor(fy);
            uint wy = (uint)((fy - y0) * 256);
            int y1 = Math.Min(lh - 1, Math.Max(0, y0 + 1));
            y0 = Math.Min(lh - 1, Math.Max(0, y0));
            uint* r0 = src + (long)y0 * lw, r1 = src + (long)y1 * lw;
            // The source column of each pixel in 16.16 fixed point: no floating point or calls inside the loop.
            long step = (long)(xStep * inv * 65536);
            long fx = (long)((((iL + 0.5 - L) * xStep) * inv - 0.5) * 65536);
            int last = lw - 1;
            uint* o = dst + (iL - left);
            for (int x = iL; x < iR; x++, fx += step)
            {
                int x0 = (int)(fx >> 16), x1 = x0 + 1;
                uint wx = (uint)(fx >> 8) & 255;
                if (x0 < 0) { x0 = 0; x1 = 0; } else if (x1 > last) { x0 = last; x1 = last; }
                *o++ = Mix(Mix(r0[x0], r0[x1], wx), Mix(r1[x0], r1[x1], wx), wy);
            }
            // Soft left and right edges: each pixel by how much of it lies inside the span (over wl / wr pixels).
            for (int x = iL; x < iR; x++)
            {
                double cover = (x + 0.5 - L) / wl + 0.5;
                if (cover >= 1) break;
                Soften(dst + (x - left), cover);
            }
            for (int x = iR - 1; x >= iL; x--)
            {
                double cover = (R - x - 0.5) / wr + 0.5;
                if (cover >= 1) break;
                Soften(dst + (x - left), cover);
            }
        }
        // Blends two premultiplied pixels, two channels per multiplication; w = 0..255 is the share of b in 256ths.
        static uint Mix(uint a, uint b, uint w)
        {
            uint v = 256 - w;
            return ((((a & 0x00FF00FF) * v + (b & 0x00FF00FF) * w) >> 8) & 0x00FF00FF)
                 | ((((a >> 8) & 0x00FF00FF) * v + ((b >> 8) & 0x00FF00FF) * w) & 0xFF00FF00);
        }

        static void Soften(uint* p, double coverage)
        {
            if (coverage >= 1) return;
            uint c = coverage <= 0 ? 0 : (uint)(coverage * 256), v = *p;
            *p = ((((v & 0x00FF00FF) * c) >> 8) & 0x00FF00FF) | ((((v >> 8) & 0x00FF00FF) * c) & 0xFF00FF00);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { Cancel(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                closing = true; paintGo.Set();
                try { if (gpu != null) { gpu.Dispose(); gpu = null; } } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { ReleaseDib(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { vsync.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { watchdog.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { if (layer != null) layer.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                lock (cache) { foreach (var kv in cache) { try { kv.Value.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } } cache.Clear(); }
            }
            base.Dispose(disposing);
        }
    }
}
