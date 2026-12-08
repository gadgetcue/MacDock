// Island extras: Pomodoro, water and stand-up reminders, volume HUD, Caps/Num Lock toast, and the Focus tab.
// Settings keys (dock.txt): island-pomo-focus, island-pomo-break, island-water, island-water-goal, island-water-every,
// island-stand, island-stand-every, island-locks, island-volume. Water count: island-water-count "yyyyMMdd:n".

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows.Forms;

namespace MacDock
{
    static partial class IslandCfg
    {
        public static int Int(string key, int def, int min, int max)
        {
            int n;
            if (!int.TryParse(SetCfg.Get(key), out n)) n = def;
            return Math.Max(min, Math.Min(max, n));
        }
        // User size of the whole island (Settings > Dynamic Island). Everything is laid out unscaled and drawn through this factor.
        public const int MinSize = 80, MaxSize = 150;
        static int size;
        public static int Size
        {
            get { if (size == 0) size = Int("island-size", 100, MinSize, MaxSize); return size; }
            set { size = Math.Max(MinSize, Math.Min(MaxSize, value)); SetCfg.Set("island-size", size.ToString(), false); IslandForm.RefreshSize(); }
        }
        public const int CardHeight = 96;        // every stack card, design units (times the DPI factor)
        public static int FocusMin { get { return Int("island-pomo-focus", 25, 1, 180); } }
        public static int BreakMin { get { return Int("island-pomo-break", 5, 1, 60); } }
        public static int WaterGoal { get { return Int("island-water-goal", 8, 1, 30); } }
        public static int WaterEvery { get { return Int("island-water-every", 60, 5, 240); } }
        public static int StandEvery { get { return Int("island-stand-every", 45, 5, 240); } }
        public static bool WaterOn { get { return SetCfg.GetBool("island-water", true); } }
        public static bool StandOn { get { return SetCfg.GetBool("island-stand", true); } }
        public static bool LocksOn { get { return SetCfg.GetBool("island-locks", true); } }
        public static bool PrivacyOn { get { return SetCfg.GetBool("island-privacy", true); } }
        public static bool BrightOn { get { return SetCfg.GetBool("island-brightness", true); } }
        public static bool VolumeOn { get { return SetCfg.GetBool("island-volume", true); } }
        public static bool DndPopOn { get { return SetCfg.GetBool("island-dndpop", true); } }
        public static bool PowerPopOn { get { return SetCfg.GetBool("island-power", true); } }
        public static bool LowBatteryOn { get { return SetCfg.GetBool("island-lowbattery", true); } }
        public static bool CopyPopOn { get { return SetCfg.GetBool("island-copypop", true); } }
        public static bool CopyProgressOn { get { return SetCfg.GetBool("island-copyprogress", true); } }
        public static bool TimerOn { get { return SetCfg.GetBool("island-timer", true); } }
        public static bool PomodoroOn { get { return SetCfg.GetBool("island-pomodoro", true); } }

        public static int WaterCount()
        {
            string v = SetCfg.Get("island-water-count");
            string today = DateTime.Now.ToString("yyyyMMdd");
            if (v == null) return 0;
            string[] p = v.Split(':');
            int n;
            return p.Length == 2 && p[0] == today && int.TryParse(p[1], out n) ? n : 0;
        }
        public static void SetWaterCount(int n)
        {
            SetCfg.Set("island-water-count", DateTime.Now.ToString("yyyyMMdd") + ":" + Math.Max(0, n), false);
        }
    }

    // Default output device's master volume and mute (what the volume keys change).
    static class MasterVol
    {

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnum { [PreserveSig] int EnumAudioEndpoints(int f, int m, out IntPtr d); [PreserveSig] int GetDefaultAudioEndpoint(int f, int r, out IDev d); }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDev { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEndpointVol
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
            [PreserveSig] int GetChannelCount(out uint n);
            [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float db);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        static IEndpointVol ep;
        static DateTime fetched = DateTime.MinValue;

        public static bool Read(out float level, out bool muted)
        {
            level = 0; muted = false;
            try
            {
                if (ep == null || (DateTime.Now - fetched).TotalSeconds > 10)
                {
                    ep = null;
                    var en = (IEnum)CoreAudio.NewEnumerator();
                    IDev dev;
                    if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev == null) return false;
                    Guid iid = typeof(IEndpointVol).GUID;
                    object o;
                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return false;
                    ep = (IEndpointVol)o;
                    fetched = DateTime.Now;
                }
                if (ep.GetMasterVolumeLevelScalar(out level) != 0) { ep = null; return false; }
                ep.GetMute(out muted);
                return true;
            }
            catch { ep = null; return false; }
        }
    }

    sealed partial class IslandForm
    {
        [DllImport("user32.dll")] static extern short GetKeyState(int vk);

        // ---------- background poller: mic/camera use and Do Not Disturb (registry) ----------
        volatile bool micOn, camOn;
        volatile int dnd = -1;      // Do Not Disturb: -1 unknown, 0 off, 1 on
        int lastDnd = -1;
        bool pollStarted;

        static bool CapInUse(string cap)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + cap))
                {
                    if (k == null) return false;
                    foreach (string n in k.GetSubKeyNames())
                        using (RegistryKey s = k.OpenSubKey(n))
                        {
                            if (s == null) continue;
                            if (KeyBusy(s)) return true;
                            if (n == "NonPackaged")
                                foreach (string m in s.GetSubKeyNames())
                                    using (RegistryKey t = s.OpenSubKey(m))
                                        if (t != null && KeyBusy(t)) return true;
                        }
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return false;
        }

        static bool KeyBusy(RegistryKey k)
        {
            object a = k.GetValue("LastUsedTimeStart"), b = k.GetValue("LastUsedTimeStop");
            return a is long && b is long && (long)a > 0 && (long)b == 0;
        }

        void StartPoller()
        {
            pollStarted = true;
            var t = new System.Threading.Thread(delegate ()
            {
                int tick = 0;
                while (!closing)
                {
                    try
                    {
                        if (tick % 4 == 0 && !moving)
                        {
                            if (IslandCfg.PrivacyOn) { micOn = CapInUse("microphone"); camOn = CapInUse("webcam"); }
                            else { micOn = false; camOn = false; }
                        }
                    }
                    catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    dnd = DoNotDisturb.IsOn() ? 1 : 0; // one registry read, never throws
                    tick++;
                    System.Threading.Thread.Sleep(400);
                }
            });
            t.IsBackground = true;
            t.Priority = System.Threading.ThreadPriority.BelowNormal;
            t.Start();
        }

        bool PrivacyActive { get { return micOn || camOn; } }

        // ---------- generic toast ----------
        string toastText, toastSub, toastGlyph;
        Color toastColor = Color.White;
        int toastKind;          // 0 none, 1 volume, 2 key, 3 water, 4 stand, 5 timer, 6 brightness, 7 focus / do not disturb
        double toastBar = -1;   // 0..1, or -1 for no bar
        Action toastClick;

        void ShowToast(string text, string sub, Color color, int kind, double bar, double seconds, string glyph, Action click)
        {
            if (!Enabled || mode == Mode.Panel || mode == Mode.Notif) return;
            if (!IslandRules.Allows(kind >= 3 && kind <= 5 ? "reminder" : kind == 8 ? "activity" : kind <= 7 || kind == ToastDisplays ? "system" : "device")) return;
            StartToastAnim(text, kind, bar, glyph);
            toastText = text; toastSub = sub; toastColor = color; toastKind = kind; toastBar = bar; toastGlyph = glyph; toastClick = click;
            mode = Mode.Toast;
            until = DateTime.Now.AddSeconds(seconds);
            Wake();
            Redraw(); // show the new value now, not at the next slow repaint
        }

        // ---------- icon animation (runs on the island's vsync frames, only while a pop-up is up and moving) ----------
        Spring aPop = new Spring(1), aLevel = new Spring(0), aIcon = new Spring(0);
        double aIconTo;         // speaker wave count, mute slash or caps/num fill
        double toastAge;        // seconds since this pop-up's icon started moving
        bool toastMoving;
        const double ReminderAnim = 2.4;

        void StartToastAnim(string text, int kind, double bar, string glyph)
        {
            bool key = kind == 2, on = key && glyph.EndsWith(".fill");
            bool muted = kind == 1 && text == "Muted";
            bool fresh = kind == 7 || mode != Mode.Toast || toastKind != kind || (key && toastGlyph.Split('.')[0] != glyph.Split('.')[0])
                || (kind == 1 && muted != (toastText == "Muted"));
            double level = Math.Max(0, bar);
            aIconTo = key ? (on ? 1 : 0) : muted || kind == 7 ? 1 : kind == 1 ? (level <= 0.001 ? 0 : level < 1 / 3.0 ? 1 : level < 2 / 3.0 ? 2 : 3) : 0;
            if (fresh)
            {
                aPop.Snap(0.55);
                aIcon.Snap(key ? 1 - aIconTo : 0);
                aLevel.Snap(kind == 1 ? level * 0.7 : kind == 6 ? level * 0.4 : 0);
                toastAge = 0;
            }
            else if (key) { aPop.Snap(0.7); toastAge = 0; }
            else if (kind >= 3 && kind <= 5) toastAge = 0;
            toastMoving = true;
        }

        // True while the icon is still moving (and for the one frame that draws its resting state).
        bool StepToast(double dt)
        {
            if (mode != Mode.Toast || !toastMoving) return false;
            toastAge += dt;
            double level = Math.Max(0, toastBar);
            aPop.Step(1, 24, 0.5, dt);
            aLevel.Step(level, 22, 1.0, dt);
            aIcon.Step(aIconTo, 18, 0.9, dt);
            bool barsDone = toastKind != ToastDisplays || StepDisplayBars(dt);
            bool looping = toastKind >= 3 && toastKind <= 5 && toastAge < ReminderAnim;
            if (!looping && barsDone && aPop.IsSettled(1, 0.004) && aLevel.IsSettled(level, 0.003) && aIcon.IsSettled(aIconTo, 0.01))
            {
                aPop.Snap(1); aLevel.Snap(level); aIcon.Snap(aIconTo);
                toastMoving = false;
            }
            return true;
        }

        void DrawToastIcon(Graphics g, float cx, float cy, Color c)
        {
            float scale = 0.95f * (float)Math.Max(0.1, aPop.Value);
            double t = Math.Min(toastAge, ReminderAnim), fade = 1 - t / ReminderAnim; // 1 -> 0, so reminders come to rest
            switch (toastKind)
            {
                case 1:
                    IslandSharp.CcAnimated(g, toastText == "Muted" ? "mute" : "speaker", cx, cy, scale, c, aIcon.Value);
                    break;
                case 2:
                    IslandSharp.CcAnimated(g, toastGlyph.Split('.')[0], cx, cy, scale, c, aIcon.Value);
                    break;
                case 3: // drop: bounces
                case 4: // figure: bounces
                    float hop = (float)(6 * fade * Math.Abs(Math.Sin(t * Math.PI * 2)));
                    IslandSharp.CcAnimated(g, toastKind == 3 ? "drop" : "stand", cx, cy + 2 * (float)fade - hop, scale, c, 0);
                    break;
                case ToastLenovo:
                    LenovoGlyph(g, toastGlyph, cx, cy, scale, c);
                    break;
                case ToastAction: // drop action result
                    IslandSharp.Cc(g, toastGlyph, cx, cy, scale, c);
                    break;
                case ToastRing: DrawBatteryRing(g, cx - 16, cy - 16, 32, ringPct, false, false, toastGlyph, c.A); break;
                case 7: // moon swings into place
                    IslandSharp.CcAnimated(g, "moon", cx, cy, scale, c, aIcon.Value);
                    break;
                case 6:
                    IslandSharp.CcAnimated(g, "sun", cx, cy, scale, c, aLevel.Value);
                    break;
                default: // timer: hand turns once, with a soft pulse
                    double turn = Math.Min(1, t / 1.2);
                    turn = 1 - Math.Pow(1 - turn, 3);
                    IslandSharp.CcAnimated(g, "timer", cx, cy, scale * (float)(1 + 0.12 * fade * Math.Sin(t * Math.PI * 2.5)), c, turn);
                    break;
            }
        }

        // ---------- Pomodoro ----------
        internal enum PomoState { Off, Focus, Break }

        // The one focus session, shared with the dock's Focus widget.
        internal static class FocusClock
        {
            public static PomoState State;
            public static bool Paused;
            public static DateTime End;
            public static double Held, Total; // Held: seconds left while paused
            public static PomoState Ended;    // the phase that ran out and the Island has not announced yet
            public static double Remain { get { return Paused ? Held : Math.Max(0, (End - DateTime.Now).TotalSeconds); } }
            public static void Begin(PomoState st)
            {
                State = st; Paused = false;
                Total = (st == PomoState.Focus ? IslandCfg.FocusMin : IslandCfg.BreakMin) * 60.0;
                End = DateTime.Now.AddSeconds(Total);
            }
            public static void TogglePause()
            {
                if (State == PomoState.Off) return;
                if (Paused) { End = DateTime.Now.AddSeconds(Held); Paused = false; }
                else { Held = Remain; Paused = true; }
            }
            public static void Stop() { State = PomoState.Off; Paused = false; }
            // A focus session runs into its break; rings once, whoever notices first.
            public static void Check()
            {
                if (State == PomoState.Off || Paused || DateTime.Now < End) return;
                AlertSounds.Timer();
                Ended = State;
                if (State == PomoState.Focus) Begin(PomoState.Break); else Stop();
            }
        }

        static PomoState pomo { get { return FocusClock.State; } }
        static bool pomoPaused { get { return FocusClock.Paused; } }
        static double pomoTotal { get { return FocusClock.Total; } }

        bool PomoActive { get { return IslandCfg.PomodoroOn && pomo != PomoState.Off; } }
        double PomoRemain { get { return FocusClock.Remain; } }
        static string Clock(double secs) { int s = (int)Math.Ceiling(secs); return (s / 60) + ":" + (s % 60).ToString("00"); }

        void PomoBegin(PomoState st)
        {
            if (!IslandCfg.PomodoroOn) return;
            FocusClock.Begin(st);
            if (st == PomoState.Focus) nextStand = FocusClock.End; // stand-up waits for the break
        }

        void PomoStart()
        {
            if (!IslandCfg.PomodoroOn) return;
            PomoBegin(PomoState.Focus);
            ShowToast("Focus", IslandCfg.FocusMin + " min", Color.FromArgb(125, 122, 255), 7, -1, 2.5, null, null);
        }

        void PomoTogglePause() { if (PomoActive) FocusClock.TogglePause(); }

        void PomoSkip()
        {
            if (pomo == PomoState.Focus) { PomoBegin(PomoState.Break); ShowToast("Break", IslandCfg.BreakMin + " min", Color.FromArgb(48, 209, 88), 5, -1, 2.5, null, null); }
            else FocusClock.Stop();
        }

        void PomoStop() { FocusClock.Stop(); }

        // ---------- reminders + system watchers ----------
        DateTime nextWater = DateTime.MinValue, nextStand = DateTime.MinValue, lastExtras = DateTime.MinValue, lastVolPoll = DateTime.MinValue;
        bool capsInit, lastCaps, lastNum, volInit, lastMuted;
        float lastVol;

        void CheckExtras()
        {
            DateTime now = DateTime.Now;
            if (!pollStarted) StartPoller();
            CheckHub();
            CheckBrightness();

            int d = dnd;
            if (d >= 0 && d != lastDnd)
            {
                if (lastDnd >= 0 && IslandCfg.DndPopOn) ShowToast("Do Not Disturb", d == 1 ? "On" : "Off", d == 1 ? Color.FromArgb(125, 122, 255) : Color.White, 7, -1, 1.8, null, null);
                lastDnd = d;
            }

            // Volume HUD (polled ~7x/s) and lock keys.
            if ((now - lastVolPoll).TotalMilliseconds >= 50 && !(mode == Mode.Panel && wasBusy))
            {
                lastVolPoll = now;
                bool caps = (GetKeyState(0x14) & 1) != 0, num = (GetKeyState(0x90) & 1) != 0;
                if (!capsInit) { capsInit = true; lastCaps = caps; lastNum = num; }
                else if (IslandCfg.LocksOn)
                {
                    if (caps != lastCaps) ShowToast("Caps Lock", caps ? "On" : "Off", caps ? Color.FromArgb(255, 214, 10) : Color.White, 2, -1, 1.8, caps ? "capslock.fill" : "capslock", null);
                    else if (num != lastNum) ShowToast("Num Lock", num ? "On" : "Off", num ? Color.FromArgb(255, 214, 10) : Color.White, 2, -1, 1.8, num ? "number.fill" : "number", null);
                }
                lastCaps = caps; lastNum = num;

                float vol; bool muted;
                if (MasterVol.Read(out vol, out muted))
                {
                    if (!volInit) { volInit = true; lastVol = vol; lastMuted = muted; }
                    else if (Math.Abs(vol - lastVol) > 0.004f || muted != lastMuted)
                    {
                        lastVol = vol; lastMuted = muted;
                        if (IslandCfg.VolumeOn)
                            ShowToast(muted ? "Muted" : "Volume", muted ? "" : Math.Round(vol * 100) + "%", Color.White, 1, muted ? 0 : vol, 1.6, null, null);
                    }
                }
            }

            // Pomodoro, water and stand-up are time based: checked once a second.
            if ((now - lastExtras).TotalMilliseconds < 1000) return;
            lastExtras = now;

            FocusClock.Check();
            PomoState ended = FocusClock.Ended;
            FocusClock.Ended = PomoState.Off;
            if (IslandCfg.PomodoroOn && ended == PomoState.Focus) ShowToast("Focus done", "Break " + IslandCfg.BreakMin + " min", Color.FromArgb(48, 209, 88), 5, -1, 4, null, null);
            else if (IslandCfg.PomodoroOn && ended == PomoState.Break) ShowToast("Break over", "Ready to focus?", Color.FromArgb(255, 69, 58), 5, -1, 4, null, PomoStart);

            if (nextWater == DateTime.MinValue) nextWater = now.AddMinutes(IslandCfg.WaterEvery);
            if (nextStand == DateTime.MinValue) nextStand = now.AddMinutes(IslandCfg.StandEvery);

            if (IslandCfg.WaterOn && now >= nextWater)
            {
                nextWater = now.AddMinutes(IslandCfg.WaterEvery);
                int n = IslandCfg.WaterCount(), goal = IslandCfg.WaterGoal;
                if (n < goal && mode != Mode.Panel) ShowToast("Time for water", n + " / " + goal, Color.FromArgb(10, 132, 255), 3, -1, 6, null, AddGlass);
            }
            if (IslandCfg.StandOn && now >= nextStand && !(pomo == PomoState.Focus))
            {
                nextStand = now.AddMinutes(IslandCfg.StandEvery);
                ShowToast("Stand up", "Stretch for a minute", Color.FromArgb(255, 159, 10), 4, -1, 6, null, null);
            }
        }

        void AddGlass()
        {
            int n = IslandCfg.WaterCount() + 1, goal = IslandCfg.WaterGoal;
            IslandCfg.SetWaterCount(n);
            nextWater = DateTime.Now.AddMinutes(IslandCfg.WaterEvery);
            ShowToast(n >= goal ? "Goal reached" : "Glass logged", n + " / " + goal, Color.FromArgb(10, 132, 255), 3, Math.Min(1.0, n / (double)goal), 2.2, null, null);
        }

        // ---------- drawing ----------

        void DrawPrivacy(Graphics g, RectangleF pill)
        {
            if (micOn || camOn) loopDrawn = true;
            float pulse = 0.65f + 0.35f * (float)Math.Sin(IslandTime.Now / 0.25);
            float cx = pill.Left + pill.Width / 2f, cy = pill.Top + pill.Height / 2f, r = 3.2f;
            bool both = micOn && camOn;
            if (micOn)
                using (var br = new SolidBrush(Color.FromArgb((int)(255 * pulse), 255, 159, 10)))
                    g.FillEllipse(br, cx - r - (both ? 4.5f : 0), cy - r, r * 2, r * 2);
            if (camOn)
                using (var br = new SolidBrush(Color.FromArgb((int)(255 * pulse), 52, 199, 89)))
                    g.FillEllipse(br, cx - r + (both ? 4.5f : 0), cy - r, r * 2, r * 2);
        }

        void DrawPomoRing(Graphics g, RectangleF pill)
        {
            double frac = pomoTotal <= 0 ? 0 : Math.Max(0, Math.Min(1, PomoRemain / pomoTotal));
            Color c = pomo == PomoState.Focus ? Color.FromArgb(255, 69, 58) : Color.FromArgb(48, 209, 88);
            var r = new RectangleF(pill.Left + 3, pill.Top + 3, pill.Width - 6, pill.Height - 6);
            using (var track = new Pen(Color.FromArgb(50, 255, 255, 255), 2f))
            using (var pen = new Pen(pomoPaused ? Color.FromArgb(150, 255, 255, 255) : c, 2f))
            {
                g.DrawEllipse(track, r);
                if (frac > 0.002) g.DrawArc(pen, r, -90, (float)(360 * frac));
            }
        }

        // ---------- Focus tab ----------
        int FocusRowH { get { return (int)(40 * Ds); } }

        void DrawBtn(Graphics g, RectangleF pill, float right, float cy, float w, string text, int alpha, Action click)
        {
            float h = 24 * Ds;
            var r = new Rectangle((int)(right - w), (int)(cy - h / 2), (int)w, (int)h);
            hits.Add(new Hit { Rect = r, Click = click });
            bool hot = !PressFx.On && r.Contains(PointToClient(Cursor.Position));
            using (var path = Layered.RoundedRect(r, (int)(h / 2)))
            using (var fb = new SolidBrush(A(ButtonFill(text, hot), alpha)))
                g.FillPath(fb, path);
            using (var wb = new SolidBrush(A(ButtonInk(text), alpha)))
                ButtonLabel(g, text, nameFont, wb, r);
        }

        // iOS tinted buttons: green to start, red to stop, neutral otherwise.
        static Color ButtonInk(string text)
        {
            return text == "Start" || text == "Resume" ? Color.FromArgb(48, 209, 88) : text == "Stop" ? Color.FromArgb(255, 69, 58) : Color.White;
        }

        static Color ButtonFill(string text, bool hot)
        {
            return Color.FromArgb(hot ? 90 : 52, ButtonInk(text));
        }

        void DrawFocus(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            int rh = FocusRowH;
            float rt = FocusRight(pill);
            float bw = 54 * Ds, gap = 6;

            // Pomodoro
            float top = pill.Top + y - (IslandCfg.PomodoroOn ? 0 : rh), cy = top + rh / 2f; // row hidden: water moves up
            if (IslandCfg.PomodoroOn)
            {
            string t1 = !PomoActive ? "Pomodoro" : (pomo == PomoState.Focus ? "Focus  " : "Break  ") + Clock(PomoRemain);
            string t2 = !PomoActive ? IslandCfg.FocusMin + " min focus, " + IslandCfg.BreakMin + " min break" : (pomoPaused ? "Paused" : "Running");
            FocusRowText(g, pill, top, "target", Color.FromArgb(255, 55, 95), t1, t2, !PomoActive ? rt - bw : rt - 3 * bw - 2 * gap, white, gray, alpha);
            if (!PomoActive) DrawBtn(g, pill, rt, cy, bw, "Start", alpha, PomoStart);
            else
            {
                DrawBtn(g, pill, rt, cy, bw, "Stop", alpha, PomoStop);
                DrawBtn(g, pill, rt - bw - gap, cy, bw, "Skip", alpha, PomoSkip);
                DrawBtn(g, pill, rt - 2 * (bw + gap), cy, bw, pomoPaused ? "Resume" : "Pause", alpha, PomoTogglePause);
            }
            }

            // Water
            top += rh; cy = top + rh / 2f;
            int n = IslandCfg.WaterCount(), goal = IslandCfg.WaterGoal;
            FocusRowText(g, pill, top, "drop", Color.FromArgb(10, 132, 255), "Water  " + n + " / " + goal, IslandCfg.WaterOn ? "Reminds every " + IslandCfg.WaterEvery + " min" : "Reminders off", rt - bw - gap - 30 * Ds, white, gray, alpha);
            DrawBtn(g, pill, rt, cy, bw, "+ Glass", alpha, delegate { IslandCfg.SetWaterCount(IslandCfg.WaterCount() + 1); nextWater = DateTime.Now.AddMinutes(IslandCfg.WaterEvery); });
            DrawBtn(g, pill, rt - bw - gap, cy, 30 * Ds, "-", alpha, delegate { IslandCfg.SetWaterCount(IslandCfg.WaterCount() - 1); });

            // Stand-up
            top += rh; cy = top + rh / 2f;
            double mins = Math.Max(0, (nextStand - DateTime.Now).TotalMinutes);
            string s2 = !IslandCfg.StandOn ? "Reminders off" : (pomo == PomoState.Focus ? "After this focus session" : "Next in " + (int)Math.Ceiling(mins) + " min");
            FocusRowText(g, pill, top, "stand", Color.FromArgb(255, 159, 10), "Stand up", s2, rt - bw, white, gray, alpha);
            DrawBtn(g, pill, rt, cy, bw, "Done", alpha, delegate { nextStand = DateTime.Now.AddMinutes(IslandCfg.StandEvery); });
            DrawDndRow(g, pill, top + rh, white, gray, alpha);
        }
    }
}
