// What each touchpad gesture does. Events come from the touchpad thread and run on the UI thread here.
// Settings (dock.txt): mac-gestures (off by default), gesture-up/-down/-apps/-sides/-pinch/-spread/-edge, gesture-natural,
// gesture-apps-natural, gesture-apps-wrap, gesture-apps-fingers (three/four/both),
// gesture-sensitivity (low/medium/high), gesture-edge-opens (notifications/control),
// gesture-zoom/-edge-left/-five-pinch/-five-spread/-five-up/-rotate/-lookup (all on by default).

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // A window that answers smart zoom (two-finger double-tap) and two-finger rotate.
    interface ITouchGestures { void SmartZoom(); void Spin(double degrees); void SpinEnd(); }

    static class GestureActions
    {
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
        enum Mode { None, Overview, CloseOverview, Launchpad, CloseLaunchpad, Apps, OnLift }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

        static Control ui;
        static Action notifications, control;
        static Mode mode;
        static Action onLift;
        static bool desktopShown, testing;
        static double latest, angle;
        static int anglePosted;
        static ITouchGestures turned;
        static int posted;

        public static bool Enabled { get { return SetCfg.GetBool("mac-gestures", false); } }

        static double sensitivity = 1;
        static int sensitivityAt;

        static bool dragOn;
        static double dragSpeed = 1, dragHold, dragSlack = 0.02;

        // Called with every touchpad frame (on its thread), so the settings are read at most once a second.
        static void Configure(GestureRecognizer r, ThreeFingerDrag drag)
        {
            if (sensitivityAt == 0 || Environment.TickCount - sensitivityAt > 1000)
            {
                sensitivityAt = Environment.TickCount;
                string s = SetCfg.Get("gesture-sensitivity");
                sensitivity = s == "low" ? 0.75 : s == "high" ? 1.4 : 1;
                dragOn = Enabled && SetCfg.GetBool("gesture-drag", false);
                string v = SetCfg.Get("gesture-drag-speed");
                dragSpeed = v == "slow" ? 0.6 : v == "fast" ? 1.5 : v == "faster" ? 2.2 : 1;
                v = SetCfg.Get("gesture-drag-hold");
                dragHold = v == "off" ? 0 : v == "medium" ? 0.6 : v == "long" ? 1 : 0.3;
                v = SetCfg.Get("gesture-drag-start");
                dragSlack = v == "short" ? 0.008 : v == "long" ? 0.05 : 0.02;
            }
            r.Sensitivity = sensitivity;
            drag.Speed = dragSpeed; drag.Hold = dragHold; drag.Slack = dragSlack;
            r.SwipeFingers = dragOn ? 4 : 3;
            if (drag.Enabled && !dragOn) drag.Release();
            drag.Enabled = dragOn;
        }

        // An absolute move, so Windows' own pointer acceleration is not applied on top of the drag's.
        static void MovePointer(int dx, int dy)
        {
            Rectangle all = SystemInformation.VirtualScreen;
            Point p = Cursor.Position;
            int x = Math.Max(all.Left, Math.Min(all.Right - 1, p.X + dx)), y = Math.Max(all.Top, Math.Min(all.Bottom - 1, p.Y + dy));
            mouse_event(0x0001 | 0x4000 | 0x8000, (int)Math.Ceiling((x - all.Left) * 65536.0 / all.Width), (int)Math.Ceiling((y - all.Top) * 65536.0 / all.Height), 0, UIntPtr.Zero);
        }

        static void Button(bool press)
        {
            // The primary button, whichever side the user has made it.
            uint flag = SystemInformation.MouseButtonsSwapped ? (press ? 0x0008u : 0x0010u) : (press ? 0x0002u : 0x0004u);
            mouse_event(flag, 0, 0, 0, UIntPtr.Zero);
            ThreadPool.QueueUserWorkItem(_ => Program.Log(press ? "GESTURE three-finger drag" : "GESTURE drag released")); // never wait for the disk mid-drag
        }

        public static void Start(Control uiThread, Action toggleNotifications, Action toggleControlCenter)
        {
            ui = uiThread; notifications = toggleNotifications; control = toggleControlCenter;
            var r = new GestureRecognizer();
            r.Began += (kind, fingers) => Post(() => Begin(kind, fingers));
            // Only the newest position matters: at most one update waits for the UI thread.
            r.Changed += p =>
            {
                Interlocked.Exchange(ref latest, p);
                if (Interlocked.Exchange(ref posted, 1) == 0) Post(() => { Interlocked.Exchange(ref posted, 0); Change(Interlocked.CompareExchange(ref latest, 0, 0)); });
            };
            r.Ended += (commit, p) => Post(() => End(commit, p));
            r.Missed += (fingers, travel) => ThreadPool.QueueUserWorkItem(_ => { if (Enabled) Program.Log("GESTURE missed: " + fingers + " fingers moved " + travel.ToString("0.00") + " but matched nothing"); });
            r.Tapped += fingers => Post(() => Tap(fingers));
            // Only the newest angle matters: at most one update waits for the UI thread.
            r.Turned += degrees =>
            {
                Interlocked.Exchange(ref angle, degrees);
                if (Interlocked.Exchange(ref anglePosted, 1) == 0) Post(() => { Interlocked.Exchange(ref anglePosted, 0); Turn(Interlocked.CompareExchange(ref angle, 0, 0)); });
            };
            r.TurnEnded += () => Post(TurnEnd);
            var glide = new PointerGlide(MovePointer);
            var drag = new ThreeFingerDrag(press =>
            {
                if (press) glide.Clear(); else glide.Flush();
                Button(press);
            }, glide.Add);
            AppDomain.CurrentDomain.ProcessExit += (s, e) => drag.Release();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => drag.Release();
            TouchpadReader.Start(r, drag, () => Configure(r, drag));
            // The slide's wallpaper is read ahead, so even the first swipe shows it sharp.
            var warm = new System.Windows.Forms.Timer { Interval = 8000 };
            warm.Tick += (s, e) => { warm.Stop(); warm.Dispose(); if (Enabled && On("apps")) AppSlide.PrepareWallpaper(DockForm.DockScreen.Bounds.Size); };
            warm.Start();
        }

        static void Post(Action a)
        {
            try { if (ui.IsHandleCreated && !ui.IsDisposed) ui.BeginInvoke((Action)(() => { try { a(); } catch (Exception ex) { Program.Log(ex); } })); }
            catch (Exception ex) { Program.Log(ex); }
        }

        static bool On(string key) { return SetCfg.GetBool("gesture-" + key, true); }

        // gesture-apps-fingers: four (default; five count too), three, or both. Desktop switching gets the other count.
        static bool AppFingers(int fingers)
        {
            string s = SetCfg.Get("gesture-apps-fingers");
            return s == "both" || (s == "three" ? fingers == 3 : fingers >= 4);
        }

        // Test hook ("@gesture:SwipeUp" in click.trigger): plays one gesture as if four fingers made it, without a touchpad.
        public static void Trigger(string name)
        {
            GestureKind kind;
            // "SmartZoom", "LookUp", "RotateRight", "RotateLeft" act on what is under the pointer; "Five:<kind>" plays it with five fingers.
            testing = true;
            try
            {
                if (name == "SmartZoom") { Tap(2); return; }
                if (name == "LookUp") { Tap(3); return; }
                if (name == "RotateRight" || name == "RotateLeft") { Turn(name == "RotateRight" ? 60 : -60); TurnEnd(); return; }
            }
            finally { testing = false; }
            int count = 4;
            if (name.StartsWith("Five:")) { count = 5; name = name.Substring(5); }
            if (!Enum.TryParse(name, true, out kind)) { Program.Log("Unknown gesture " + name); return; }
            testing = true;
            try { Begin(kind, count); } finally { testing = false; }
            int step = 0;
            var t = new System.Windows.Forms.Timer { Interval = 15 };
            t.Tick += (s, e) =>
            {
                if (++step <= 40) { Change(step / 40.0); return; }
                t.Stop(); t.Dispose(); End(true, 1);
            };
            t.Start();
        }

        static ITouchGestures Under()
        {
            Control c = Control.FromChildHandle(WindowFromPoint(Cursor.Position));
            return c == null ? null : c.FindForm() as ITouchGestures;
        }

        static void Turn(double degrees)
        {
            if (!(Enabled || testing) || !On("rotate")) return;
            if (turned == null)
            {
                turned = Under();
                if (turned == null) return;
                Program.Log("GESTURE rotate");
            }
            turned.Spin(degrees);
        }

        static void TurnEnd()
        {
            ITouchGestures w = turned;
            turned = null;
            if (w != null) w.SpinEnd();
        }

        static void Tap(int fingers)
        {
            if (!(Enabled || testing)) return;
            if (fingers == 2)
            {
                ITouchGestures w = On("zoom") ? Under() : null;
                if (w != null) { Program.Log("GESTURE smart zoom"); w.SmartZoom(); }
            }
            else if (On("lookup") && !Fullscreen.Active && !ScreenCapture.Selecting) LookUp(Cursor.Position);
        }

        // The word under the pointer, read through UI Automation (the clipboard is not used), then searched in Spotlight.
        static void LookUp(Point at)
        {
            Program.Log("GESTURE look up");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string word = WordAt(at);
                Post(() => MissionControl.Search(word));
            });
        }

        static string WordAt(Point at)
        {
            try
            {
                var p = new System.Windows.Point(at.X, at.Y);
                var e = System.Windows.Automation.AutomationElement.FromPoint(p);
                for (int up = 0; e != null && up < 4; up++, e = System.Windows.Automation.TreeWalker.ControlViewWalker.GetParent(e))
                {
                    object pattern;
                    if (!e.TryGetCurrentPattern(System.Windows.Automation.TextPattern.Pattern, out pattern)) continue;
                    var range = ((System.Windows.Automation.TextPattern)pattern).RangeFromPoint(p);
                    range.ExpandToEnclosingUnit(System.Windows.Automation.Text.TextUnit.Word);
                    return range.GetText(80).Trim(' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '[', ']', '{', '}');
                }
            }
            catch (Exception ex) { Program.Log(ex.Message); }
            return "";
        }

        static void Begin(GestureKind kind, int fingers)
        {
            mode = Mode.None; onLift = null;
            if (!Enabled && !testing)
            {
                // The older behaviour stays: a four-finger swipe down closes Launchpad ("@gestures off" turns it off).
                if (kind == GestureKind.SwipeDown && fingers >= 4 && SetCfg.GetBool("gestures", true) && MissionControl.IsOpen) { mode = Mode.OnLift; onLift = MissionControl.Dismiss; }
                return;
            }
            Program.Log("GESTURE " + kind + ", " + fingers + " fingers");
            bool free = !Fullscreen.Active && !ScreenCapture.Selecting;
            // Five fingers have their own switches.
            if (fingers >= 5)
            {
                if (kind == GestureKind.SwipeUp && On("five-up")) { if (free) { mode = Mode.OnLift; onLift = () => { GestureOverview.Dismiss(); MissionControl.Dismiss(); StageManager.Set(!StageManager.On); }; } return; }
                if (kind == GestureKind.Pinch && !On("five-pinch") || kind == GestureKind.Spread && !On("five-spread")) return;
            }
            bool five = fingers >= 5;
            switch (kind)
            {
                case GestureKind.SwipeUp:
                    if (!On("up")) return;
                    if (GestureOverview.IsOpen) { if (GestureOverview.ShowingOneApp) mode = Mode.CloseOverview; }
                    else if (free && !MissionControl.IsOpen && GestureOverview.Begin(IntPtr.Zero)) mode = Mode.Overview;
                    break;
                case GestureKind.SwipeDown:
                    if (!On("down")) return;
                    if (GestureOverview.IsOpen) mode = Mode.CloseOverview;
                    else if (MissionControl.IsOpen) { MissionControl.GestureBegin(false); mode = Mode.CloseLaunchpad; }
                    else if (free)
                    {
                        IntPtr front = Win32.GetForegroundWindow();
                        if (front != IntPtr.Zero && GestureOverview.Begin(front)) mode = Mode.Overview;
                    }
                    break;
                case GestureKind.SwipeLeft:
                case GestureKind.SwipeRight:
                    if (On("apps") && AppFingers(fingers))
                    {
                        if (ScreenCapture.Selecting) return;
                        // Over Mission Control or Launchpad the swipe closes it, so the next one moves between apps.
                        if (GestureOverview.IsOpen || MissionControl.IsOpen) { mode = Mode.OnLift; onLift = () => { GestureOverview.Dismiss(); MissionControl.Dismiss(); }; return; }
                        // Natural: the apps follow the fingers, so swiping left brings in the one on the right.
                        int side = (kind == GestureKind.SwipeLeft) == SetCfg.GetBool("gesture-apps-natural", true) ? 1 : -1;
                        if (AppSlide.Begin(side)) mode = Mode.Apps;
                        else Program.Log("GESTURE no app to swipe to on this screen");
                        return;
                    }
                    if (!On("sides")) return;
                    // Natural: the desktops follow the fingers, so swiping left brings in the one on the right.
                    bool toRight = (kind == GestureKind.SwipeLeft) == SetCfg.GetBool("gesture-natural", true);
                    mode = Mode.OnLift;
                    onLift = () => { GestureOverview.Dismiss(); MissionControl.Dismiss(); Desktop(toRight); };
                    break;
                case GestureKind.Pinch:
                    if (!five && !On("pinch")) return;
                    if (desktopShown && DesktopInFront()) { mode = Mode.OnLift; onLift = ToggleDesktop; }
                    else if (free && !GestureOverview.IsOpen && !MissionControl.IsOpen) { MissionControl.GestureBegin(true); mode = Mode.Launchpad; }
                    break;
                case GestureKind.Spread:
                    if (MissionControl.IsOpen) { if (five || On("pinch")) { MissionControl.GestureBegin(false); mode = Mode.CloseLaunchpad; } }
                    else if ((five || On("spread")) && free && !GestureOverview.IsOpen && !DesktopInFront()) { mode = Mode.OnLift; onLift = ToggleDesktop; }
                    break;
                case GestureKind.EdgeFromLeft:
                    if (!On("edge-left") || !free) return;
                    mode = Mode.OnLift;
                    onLift = DeskWidgets.OpenGallery;
                    break;
                case GestureKind.EdgeLeft:
                    if (!On("edge") || !free) return;
                    mode = Mode.OnLift;
                    onLift = SetCfg.Get("gesture-edge-opens") == "control" ? control : notifications;
                    break;
            }
        }

        static void Change(double p)
        {
            switch (mode)
            {
                case Mode.Overview: GestureOverview.Drive(p); break;
                case Mode.CloseOverview: GestureOverview.Drive(1 - Math.Max(0, p)); break;
                case Mode.Launchpad: MissionControl.GestureDrive(p); break;
                case Mode.CloseLaunchpad: MissionControl.GestureDrive(1 - Math.Max(0, p)); break;
                case Mode.Apps: AppSlide.Drive(p); break;
            }
        }

        static void End(bool commit, double p)
        {
            Mode m = mode; mode = Mode.None;
            switch (m)
            {
                case Mode.Overview: GestureOverview.Settle(commit); break;
                case Mode.CloseOverview: GestureOverview.Settle(!commit); break;
                case Mode.Launchpad: MissionControl.GestureEnd(commit); break;
                case Mode.CloseLaunchpad: MissionControl.GestureEnd(!commit); break;
                case Mode.Apps: AppSlide.Settle(commit); break;
                case Mode.OnLift: if (commit && onLift != null) onLift(); break;
            }
            onLift = null;
        }

        static bool DesktopInFront()
        {
            IntPtr h = Win32.GetForegroundWindow();
            if (h == IntPtr.Zero) return true;
            var name = new System.Text.StringBuilder(64);
            GetClassName(h, name, name.Capacity);
            string c = name.ToString();
            uint pid; Native.GetWindowThreadProcessId(h, out pid);
            return c == "Progman" || c == "WorkerW" || pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        }

        static void ToggleDesktop()
        {
            desktopShown = !(desktopShown && DesktopInFront());
            WinUtil.Combo(WinUtil.VK_LWIN, (byte)'D');
        }

        // Windows' own shortcut (Win+Ctrl+arrow) switches the virtual desktop and plays its slide.
        static void Desktop(bool right)
        {
            byte arrow = (byte)(right ? Keys.Right : Keys.Left);
            keybd_event(WinUtil.VK_LWIN, 0, 0, UIntPtr.Zero);
            keybd_event(WinUtil.VK_CONTROL, 0, 0, UIntPtr.Zero);
            keybd_event(arrow, 0, 1, UIntPtr.Zero);   // extended key
            keybd_event(arrow, 0, 3, UIntPtr.Zero);
            keybd_event(WinUtil.VK_CONTROL, 0, 2, UIntPtr.Zero);
            keybd_event(WinUtil.VK_LWIN, 0, 2, UIntPtr.Zero);
        }
    }
}
