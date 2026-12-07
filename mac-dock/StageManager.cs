// Stage Manager: the front app's windows sit centred on the desktop; other recent apps collect as tilted snapshot cards
// on the left. A staged-out window is only minimized (never moved off screen), so it is always reachable from the dock or
// taskbar. Original placements are saved to stage.restore and put back when Stage Manager is turned off or the dock exits
// (or, after a kill, at the next start). Elevated, fullscreen, topmost and owned windows are never touched. No hooks.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class Surface
    {
        // Only the top-left w x h of the surface becomes the window (one buffer for every size of a flight).
        public void PresentPart(IntPtr hwnd, int x, int y, int w, int h)
        {
            var size = new NativeMethods.SIZE { cx = Math.Max(1, Math.Min(w, Width)), cy = Math.Max(1, Math.Min(h, Height)) };
            var src = new NativeMethods.POINT();
            var dst = new NativeMethods.POINT { X = x, Y = y };
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            NativeMethods.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        }
    }

    static class StageManager
    {
        [StructLayout(LayoutKind.Sequential)]
        struct PLACEMENT { public int length, flags, showCmd; public Point min, max; public Win32.RECT normal; }
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Win32.RECT r);
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref PLACEMENT p);
        [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr h, ref PLACEMENT p);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] static extern int GetDpiForSystem();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Win32.RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int size, out int needed);

        internal sealed class Group
        {
            public string Key;
            public readonly List<IntPtr> Windows = new List<IntPtr>(); // front first
            public Bitmap Card; // rendered side card, rebuilt after a new snapshot
            public Bitmap Icon;
            public int HiddenUntil; // its card fades in once the flying picture has arrived
            public string Name;
        }

        sealed class Saved { public uint Pid; public PLACEMENT Place; }

        const int MaxCards = 5;
        static readonly List<Group> groups = new List<Group>(); // most recent first; groups[0] is on stage when current != null
        static Group current;
        static readonly Dictionary<IntPtr, Saved> saved = new Dictionary<IntPtr, Saved>();
        static readonly Dictionary<IntPtr, int> owned = new Dictionary<IntPtr, int>(); // minimized by us: tick of the request
        internal static readonly Dictionary<IntPtr, Bitmap> Shots = new Dictionary<IntPtr, Bitmap>();
        static readonly Dictionary<IntPtr, Rectangle> lastAt = new Dictionary<IntPtr, Rectangle>(); // visible frame when staged out
        static readonly uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        static System.Windows.Forms.Timer timer;
        static StageStrip strip;
        static IntPtr seenFg; static int seenTicks, quietUntil, shotDue;
        static readonly Dictionary<IntPtr, int> shotAt = new Dictionary<IntPtr, int>(); // when each snapshot was taken
        static readonly Dictionary<IntPtr, Rectangle> lastOuter = new Dictionary<IntPtr, Rectangle>();
        static bool shooting;
        static bool running, iconsHidden;

        public static bool On { get { return SetCfg.GetBool("stage-manager", false); } }
        public static bool ShowRecents { get { return SetCfg.GetBool("stage-recents", true); } }
        public static bool DesktopItems { get { return SetCfg.GetBool("stage-desktop-items", true); } }
        public static bool OneAtATime { get { return SetCfg.Get("stage-windows") == "one"; } }

        // True while this window is minimized by Stage Manager: the genie effect and the dock's minimized tiles leave it alone.
        public static bool Owns(IntPtr h) { lock (owned) return owned.ContainsKey(h); }

        static string StatePath { get { return Path.Combine(Path.GetDirectoryName(AppPaths.Config), "stage.restore"); } }

        // UI thread, once the dock is up: first undo whatever a killed instance left behind.
        public static void Start()
        {
            AddTileOnce();
            var t = new System.Windows.Forms.Timer { Interval = 3000 };
            // Never switched back on by itself: after a restart or crash it stays off until the user turns it on.
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); try { Recover(); if (On && !running) SetCfg.SetBool("stage-manager", false); } catch (Exception ex) { Program.Log(ex); } };
            t.Start();
        }

        // Puts the Stage Manager tile into an existing Control Center layout one time; removing it afterwards sticks.
        static void AddTileOnce()
        {
            try
            {
                if (SetCfg.GetBool("cc-stagemanager-added", false)) return;
                List<CcItem> layout = CcLayout.Load();
                if (!layout.Any(i => i.Id == "stagemanager"))
                {
                    int at = layout.FindIndex(i => i.Id == "display");
                    layout.Insert(at < 0 ? layout.Count : at, new CcItem("stagemanager", 2, 1));
                    CcLayout.Save(layout);
                }
                SetCfg.SetBool("cc-stagemanager-added", true);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void Set(bool on)
        {
            SetCfg.SetBool("stage-manager", on);
            try { if (on) Run(); else Stop(); } catch (Exception ex) { Program.Log(ex); }
        }

        // Settings changed while on: start over with the new options.
        public static void Reapply()
        {
            if (!running) return;
            try
            {
                HideIcons(!DesktopItems);
                IntPtr front = current == null ? IntPtr.Zero : current.Windows.FirstOrDefault();
                var all = groups.SelectMany(g => g.Windows).ToList();
                foreach (Group g in groups) if (g.Card != null) g.Card.Dispose();
                groups.Clear(); current = null;
                foreach (IntPtr h in all)
                {
                    Group g = GroupFor(h);
                    if (g == null) groups.Add(g = NewGroup(h));
                    g.Windows.Add(h);
                    if (h == front) current = g;
                }
                if (current == null) return;
                foreach (IntPtr h in all)
                    if (!current.Windows.Contains(h)) StageOut(h, false);
                    else if (IsIconic(h) && Owns(h)) ShowWindowAsync(h, 9);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void Run()
        {
            if (running) return;
            running = true; current = null; seenFg = IntPtr.Zero;
            if (!DesktopItems) HideIcons(true);
            strip = new StageStrip(); // before the groups: their icons are posted to it
            strip.Picked += Pick;
            var open = new List<IntPtr>();
            EnumWindows((h, l) => { if (Eligible(h) && !IsIconic(h)) open.Add(h); return true; }, IntPtr.Zero); // z-order: front first
            foreach (IntPtr h in open)
            {
                Group g = GroupFor(h);
                if (g == null) groups.Add(g = NewGroup(h));
                g.Windows.Add(h);
            }
            if (groups.Count > 0)
            {
                current = groups[0];
                foreach (Group g in groups.Skip(1)) foreach (IntPtr h in g.Windows) StageOut(h, false);
                Centre(current);
            }
            timer = new System.Windows.Forms.Timer { Interval = 100 };
            timer.Tick += (s, e) => { try { Tick(); } catch (Exception ex) { Program.Log(ex); } };
            timer.Start();
            Program.Log("STAGE on, " + groups.Count + " apps, " + open.Count + " windows");
        }

        // Turned off, or the dock is exiting: every window goes back where it was.
        public static void Stop()
        {
            if (!running) return;
            running = false;
            if (timer != null) { timer.Dispose(); timer = null; }
            if (strip != null) { strip.Dispose(); strip = null; }
            Restore(saved);
            lock (owned) owned.Clear();
            saved.Clear(); lastAt.Clear(); lastOuter.Clear(); shotAt.Clear();
            lock (Shots) { foreach (Bitmap b in Shots.Values) b.Dispose(); Shots.Clear(); }
            foreach (Group g in groups) if (g.Card != null) g.Card.Dispose();
            groups.Clear(); current = null;
            if (iconsHidden) HideIcons(false);
            try { File.Delete(StatePath); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            Program.Log("STAGE off");
        }

        // Safe from any thread and without the UI (process exit): only moves windows back.
        public static void RestoreOnExit()
        {
            if (!running) return;
            try { Recover(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        static void Restore(Dictionary<IntPtr, Saved> all)
        {
            foreach (var kv in all.ToList())
            {
                uint pid; GetWindowThreadProcessId(kv.Key, out pid);
                if (!IsWindow(kv.Key) || pid != kv.Value.Pid) continue;
                // A window the user minimized themselves stays minimized.
                if (IsIconic(kv.Key) && !Owns(kv.Key)) continue;
                PLACEMENT p = kv.Value.Place;
                p.flags |= 4; // WPF_ASYNCWINDOWPLACEMENT: a hung app can't stall the dock
                p.showCmd = p.showCmd == 3 ? 3 : 4; // maximized, else shown without taking focus
                SetWindowPlacement(kv.Key, ref p);
                if (p.showCmd == 3) continue;
                // A minimized window comes back where it was minimized from, whatever the placement says: move it as well.
                Rectangle r = Rectangle.FromLTRB(p.normal.Left, p.normal.Top, p.normal.Right, p.normal.Bottom);
                r.Offset(WorkOffset(r));
                SetWindowPos(kv.Key, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, 0x0004 | 0x0010 | 0x4000); // no z-order change, no activate, async
            }
        }

        // Window placements are in work-area coordinates (the menu bar shifts them), window positions in screen ones.
        static Point WorkOffset(Rectangle r)
        {
            Screen s = Screen.FromRectangle(r);
            return new Point(s.WorkingArea.X - s.Bounds.X, s.WorkingArea.Y - s.Bounds.Y);
        }

        static void Recover()
        {
            string path = StatePath;
            if (!File.Exists(path)) return;
            var all = new Dictionary<IntPtr, Saved>();
            foreach (string line in File.ReadAllLines(path))
            {
                if (line == "icons") { HideIcons(false); continue; }
                long[] v = line.Split(' ').Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                if (v.Length != 8) continue;
                var p = new PLACEMENT { length = Marshal.SizeOf(typeof(PLACEMENT)), showCmd = (int)v[2], min = new Point(-1, -1), max = new Point(-1, -1), normal = new Win32.RECT { Left = (int)v[3], Top = (int)v[4], Right = (int)v[5], Bottom = (int)v[6] } };
                var h = new IntPtr(v[0]);
                all[h] = new Saved { Pid = (uint)v[1], Place = p };
                if (v[7] == 1) lock (owned) owned[h] = Environment.TickCount;
            }
            Restore(all);
            lock (owned) owned.Clear();
            File.Delete(path);
            Program.Log("STAGE restored " + all.Count + " windows");
        }

        static void Persist()
        {
            try
            {
                var lines = new List<string>();
                if (iconsHidden) lines.Add("icons");
                foreach (var kv in saved)
                {
                    Win32.RECT r = kv.Value.Place.normal;
                    lines.Add(string.Join(" ", new long[] { kv.Key.ToInt64(), kv.Value.Pid, kv.Value.Place.showCmd, r.Left, r.Top, r.Right, r.Bottom, Owns(kv.Key) ? 1 : 0 }.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()));
                }
                File.WriteAllLines(StatePath, lines.ToArray());
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void Remember(IntPtr h)
        {
            if (saved.ContainsKey(h)) return;
            var p = new PLACEMENT { length = Marshal.SizeOf(typeof(PLACEMENT)) };
            if (!GetWindowPlacement(h, ref p)) return;
            Win32.RECT now;
            if (!IsIconic(h) && !IsZoomed(h) && GetWindowRect(h, out now)) // where it really is (snapped windows too)
            {
                Rectangle r = Rectangle.FromLTRB(now.Left, now.Top, now.Right, now.Bottom);
                Point o = WorkOffset(r);
                p.normal = new Win32.RECT { Left = r.Left - o.X, Top = r.Top - o.Y, Right = r.Right - o.X, Bottom = r.Bottom - o.Y };
            }
            uint pid; GetWindowThreadProcessId(h, out pid);
            saved[h] = new Saved { Pid = pid, Place = p };
            Persist();
        }

        static void HideIcons(bool hide)
        {
            IntPtr view = IntPtr.Zero;
            EnumWindows((h, l) => { IntPtr v = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null); if (v != IntPtr.Zero) view = v; return v == IntPtr.Zero; }, IntPtr.Zero);
            if (view == IntPtr.Zero) return;
            IntPtr list = FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
            if (list == IntPtr.Zero) return;
            if (hide && !IsWindowVisible(list)) return; // the user already hides them
            ShowWindowAsync(list, hide ? 0 : 5);
            iconsHidden = hide;
            if (hide) Persist();
        }

        static bool Elevated(uint pid)
        {
            IntPtr p = OpenProcess(0x1000, false, pid), token = IntPtr.Zero; // QUERY_LIMITED_INFORMATION
            if (p == IntPtr.Zero) return true;
            try
            {
                int v, n;
                return !OpenProcessToken(p, 0x8, out token) || !GetTokenInformation(token, 20, out v, 4, out n) || v != 0; // TokenElevation
            }
            finally { if (token != IntPtr.Zero) CloseHandle(token); CloseHandle(p); }
        }

        // An ordinary app window on the primary display that Stage Manager may minimize and move.
        static bool Eligible(IntPtr h)
        {
            if (h == IntPtr.Zero || !IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return false; // owned
            int ex = GetWindowLong(h, -20), st = GetWindowLong(h, -16);
            if ((ex & (0x80 | 0x08000000 | 0x8)) != 0) return false; // tool, no-activate, topmost
            if ((st & 0x00020000) == 0 || (st & 0x00C00000) != 0x00C00000) return false; // needs a minimize box and a caption
            int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
            if (WinUtil.TitleOf(h).Length == 0) return false;
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == self || Elevated(pid)) return false;
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            string c = sb.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return false;
            if (IsIconic(h)) return true;
            Rectangle r = Frame(h);
            Screen scr = Screen.FromHandle(h);
            if (!scr.Primary) return false;
            return IsZoomed(h) || !(r.Left <= scr.Bounds.Left && r.Top <= scr.Bounds.Top && r.Right >= scr.Bounds.Right && r.Bottom >= scr.Bounds.Bottom);
        }

        static Rectangle Frame(IntPtr h)
        {
            Win32.RECT r;
            if (DwmGetWindowAttribute(h, 9, out r, 16) != 0) GetWindowRect(h, out r);
            return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }

        static string KeyOf(IntPtr h)
        {
            uint pid; GetWindowThreadProcessId(h, out pid);
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            // Store apps all live in one frame host process: each of their windows is its own app.
            return OneAtATime || sb.ToString() == "ApplicationFrameWindow" ? "w" + h.ToInt64() : "p" + pid;
        }

        static Group GroupFor(IntPtr h) { string k = KeyOf(h); return groups.FirstOrDefault(g => g.Key == k); }

        static Group NewGroup(IntPtr h)
        {
            var g = new Group { Key = KeyOf(h), Name = WinUtil.TitleOf(h) };
            uint pid; GetWindowThreadProcessId(h, out pid);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string name = null;
                    try { using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) name = p.MainModule.FileVersionInfo.FileDescription; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    Bitmap icon = Pwa.WindowIcon(h);
                    if (icon == null) try { using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) using (Icon i = Icon.ExtractAssociatedIcon(p.MainModule.FileName)) icon = i.ToBitmap(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    Ui(() => { if (!string.IsNullOrWhiteSpace(name) && name != "Application Frame Host") g.Name = name; g.Icon = icon; Dirty(g); });
                }
                catch (Exception ex) { Program.Log(ex); }
            });
            return g;
        }

        static void Ui(Action a)
        {
            var s = strip;
            if (s == null || s.IsDisposed || !s.IsHandleCreated) return;
            try { s.BeginInvoke((Action)(() => { if (running) a(); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        static void Dirty(Group g) { if (g.Card != null) { g.Card.Dispose(); g.Card = null; } if (strip != null) strip.Invalid(); }

        // Snapshot on a worker (a hung app can't stall the dock), then minimize if the window is still off stage.
        static void StageOut(IntPtr h, bool fly)
        {
            if (!IsWindow(h) || IsIconic(h) || IsHungAppWindow(h)) return;
            Remember(h);
            lastAt[h] = Frame(h);
            Win32.RECT wr; if (GetWindowRect(h, out wr)) lastOuter[h] = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
            int taken; bool fresh = shotAt.TryGetValue(h, out taken) && unchecked(Environment.TickCount - taken) < 4000;
            Action<Bitmap> leave = shot =>
            {
                    Group g = groups.FirstOrDefault(x => x.Windows.Contains(h));
                    if (shot != null) Keep(h, shot);
                    if (g == null) return;
                    if (g != current && IsWindow(h) && !IsIconic(h) && (fly || Win32.GetForegroundWindow() != h)) // fly: it was in front until this switch
                    {
                        lock (owned) owned[h] = Environment.TickCount;
                        Persist();
                        Rectangle from; Bitmap picture; bool flew = false;
                        lock (Shots) Shots.TryGetValue(h, out picture);
                        if (fly && picture != null && strip != null && strip.CanFly && lastAt.TryGetValue(h, out from))
                        {
                            g.HiddenUntil = Environment.TickCount + StageStrip.FlightMs - 60;
                            strip.FlyOut(picture, from, Math.Min(MaxCards, groups.Count - 1));
                            flew = true;
                        }
                        // SW_SHOWMINNOACTIVE. Under a flying picture only once that is on screen, or there is a blank frame.
                        if (!flew) ShowWindowAsync(h, 7);
                        else After(50, () => { if (running && g != current && Owns(h) && IsWindow(h)) ShowWindowAsync(h, 7); });
                    }
                    Dirty(g);
            };
            // A recent picture: it leaves at once. Otherwise one is taken first, off the UI thread.
            if (fresh) { leave(null); return; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap shot = null;
                try { shot = Snapshot(h); } catch (Exception ex) { Program.Log(ex); }
                Ui(() => leave(shot));
            });
        }

        static void Keep(IntPtr h, Bitmap shot)
        {
            lock (Shots) { Bitmap old; if (Shots.TryGetValue(h, out old)) old.Dispose(); Shots[h] = shot; }
            shotAt[h] = Environment.TickCount;
        }

        // The front window on stage is photographed every few seconds, so it can fly away the moment another one is picked.
        static void Photograph()
        {
            if (shooting || current == null || unchecked(Environment.TickCount - shotDue) < 0) return;
            shotDue = Environment.TickCount + 3000;
            IntPtr h = current.Windows.FirstOrDefault();
            if (h == IntPtr.Zero || !IsWindow(h) || IsIconic(h) || IsHungAppWindow(h) || Win32.GetForegroundWindow() != h) return;
            shooting = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap shot = null;
                try { shot = Snapshot(h); } catch (Exception ex) { Program.Log(ex); }
                shooting = false;
                Ui(() => { if (shot == null) return; if (current != null && current.Windows.Contains(h) && !IsIconic(h)) Keep(h, shot); else shot.Dispose(); });
            });
        }

        static Bitmap Snapshot(IntPtr h)
        {
            Win32.RECT r; if (!GetWindowRect(h, out r)) return null;
            Rectangle outer = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), seen = Frame(h);
            if (outer.Width < 60 || outer.Height < 60 || outer.Width > 10000 || outer.Height > 10000) return null;
            using (var full = new Bitmap(outer.Width, outer.Height, PixelFormat.Format32bppArgb))
            {
                bool ok;
                using (Graphics g = Graphics.FromImage(full)) { IntPtr dc = g.GetHdc(); try { ok = PrintWindow(h, dc, 2); } finally { g.ReleaseHdc(dc); } }
                if (!ok) return null;
                Rectangle part = Rectangle.Intersect(new Rectangle(seen.X - outer.X, seen.Y - outer.Y, seen.Width, seen.Height), new Rectangle(0, 0, outer.Width, outer.Height));
                if (part.Width < 40 || part.Height < 40) return null;
                // An app that isn't DPI aware draws itself at its own, smaller size into the top left of the picture.
                int dpi = GetDpiForWindow(h), system = GetDpiForSystem();
                if (dpi > 0 && dpi < system)
                {
                    float k = dpi / (float)system;
                    part = new Rectangle((int)(part.X * k), (int)(part.Y * k), (int)(part.Width * k), (int)(part.Height * k));
                }
                float s = Math.Min(1f, 1200f / part.Width);
                var small = new Bitmap(Math.Max(1, (int)(part.Width * s)), Math.Max(1, (int)(part.Height * s)), PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(full, new Rectangle(0, 0, small.Width, small.Height), part, GraphicsUnit.Pixel); }
                return small;
            }
        }

        // The stage: the work area without the card strip.
        static Rectangle StageArea()
        {
            Rectangle w = Screen.PrimaryScreen.WorkingArea;
            int left = ShowRecents ? StageStrip.WidthFor() : 0;
            return new Rectangle(w.X + left, w.Y, w.Width - left, w.Height);
        }

        // A single window is centred; several keep their arrangement and only move clear of the cards. Maximized ones stay.
        static void Centre(Group g)
        {
            Rectangle area = StageArea();
            foreach (IntPtr h in g.Windows)
            {
                if (!IsWindow(h) || IsZoomed(h) || IsIconic(h) || IsHungAppWindow(h)) continue;
                Remember(h);
                Win32.RECT wr; GetWindowRect(h, out wr);
                Rectangle outer = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom), v = Frame(h);
                int width = Math.Min(v.Width, area.Width - 16), height = Math.Min(v.Height, area.Height - 8);
                int x, y;
                if (g.Windows.Count == 1) { x = area.X + (area.Width - width) / 2; y = area.Y + (area.Height - height) / 2; }
                else { x = Math.Max(area.X + 8, Math.Min(v.X, area.Right - width)); y = Math.Max(area.Y, Math.Min(v.Y, area.Bottom - height)); }
                if (x == v.X && y == v.Y && width == v.Width && height == v.Height) continue;
                bool size = width != v.Width || height != v.Height;
                SetWindowPos(h, IntPtr.Zero, x - (v.X - outer.X), y - (v.Y - outer.Y), width + outer.Width - v.Width, height + outer.Height - v.Height, (uint)(0x0004 | 0x0010 | 0x4000 | (size ? 0 : 1)));
            }
        }

        static void Tick()
        {
            if (!On) { Stop(); return; }
            Prune();
            int now = Environment.TickCount;
            lock (owned) foreach (IntPtr h in owned.Keys.ToList()) if (!IsIconic(h) && unchecked(now - owned[h]) > 700) owned.Remove(h);
            if (strip == null) return;
            Photograph();
            strip.Update(groups.Where(g => g != current).Take(MaxCards).ToList(), current == null ? new List<Rectangle>() : current.Windows.Where(h => IsWindow(h) && !IsIconic(h)).Select(Frame).ToList());
            if (Fullscreen.Active || unchecked(now - quietUntil) < 0 || (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0) return;
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg != seenFg) { seenFg = fg; seenTicks = 0; return; } // only a foreground that holds for two ticks
            if (++seenTicks < 1 || !Eligible(fg) || IsIconic(fg)) return;
            Group g2 = GroupFor(fg);
            if (g2 != null && g2 == current)
            {
                if (!g2.Windows.Contains(fg)) { g2.Windows.Insert(0, fg); Centre(g2); }
                else if (g2.Windows[0] != fg) { g2.Windows.Remove(fg); g2.Windows.Insert(0, fg); }
                return;
            }
            if (g2 == null) { g2 = NewGroup(fg); groups.Add(g2); }
            if (!g2.Windows.Contains(fg)) g2.Windows.Insert(0, fg);
            Switch(g2, fg, true, 0);
        }

        static void Prune()
        {
            bool changed = false;
            foreach (Group g in groups.ToList())
            {
                foreach (IntPtr h in g.Windows.ToList())
                {
                    if (IsWindow(h) && IsWindowVisible(h)) continue;
                    g.Windows.Remove(h); changed = true;
                    saved.Remove(h); lastAt.Remove(h); lock (owned) owned.Remove(h);
                    lock (Shots) { Bitmap b; if (Shots.TryGetValue(h, out b)) { b.Dispose(); Shots.Remove(h); } }
                    Dirty(g);
                }
                if (g.Windows.Count > 0) continue;
                groups.Remove(g); if (g.Card != null) g.Card.Dispose();
                if (current == g) current = null;
            }
            if (changed) Persist();
        }

        // Brings a group to the stage and sends the one there to the cards. restoreMs: how long a flying picture needs
        // before the real window should appear under it.
        static void Switch(Group g, IntPtr front, bool alreadyShown, int restoreMs)
        {
            Group old = current;
            current = g;
            Program.Log("STAGE switch to " + g.Key + (alreadyShown ? " (activated)" : " (card)"));
            groups.Remove(g); groups.Insert(0, g);
            quietUntil = Environment.TickCount + restoreMs + 600;
            shotDue = Environment.TickCount + restoreMs + 900;
            if (old != null && old != g)
            {
                IntPtr top = old.Windows.FirstOrDefault(h => IsWindow(h) && !IsIconic(h));
                foreach (IntPtr h in old.Windows.ToList()) StageOut(h, h == top);
                Dirty(old);
            }
            Action show = () =>
            {
                if (!running || current != g) return;
                foreach (IntPtr h in g.Windows)
                    if (h != front && IsIconic(h) && Owns(h)) ShowWindowAsync(h, 9);
                if (!alreadyShown && IsWindow(front))
                {
                    if (IsIconic(front)) ShowWindowAsync(front, 9);
                    WinUtil.FocusUnder(front);
                    seenFg = front;
                }
                After(alreadyShown ? 60 : 90, () => { if (running && current == g) Centre(g); });
            };
            if (restoreMs > 0) After(restoreMs, show); else show();
            Dirty(g);
        }

        static void After(int ms, Action a)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); try { a(); } catch (Exception ex) { Program.Log(ex); } };
            t.Start();
        }

        // A card was clicked: it flies to the stage while the window there flies to the cards; the real window takes over.
        static void Pick(Group g, Rectangle card)
        {
            IntPtr front = g.Windows.FirstOrDefault(IsWindow);
            if (front == IntPtr.Zero) return;
            Bitmap shot = null; lock (Shots) { Bitmap b; if (Shots.TryGetValue(front, out b)) shot = b; }
            Rectangle to;
            if (shot == null || strip == null || !strip.CanFly || !lastAt.TryGetValue(front, out to)) { Switch(g, front, false, 0); return; }
            Rectangle area = StageArea();
            PLACEMENT p = new PLACEMENT { length = Marshal.SizeOf(typeof(PLACEMENT)) };
            bool maximized = !GetWindowPlacement(front, ref p) || p.showCmd == 3 || (p.flags & 2) != 0;
            Rectangle outer;
            if (g.Windows.Count == 1 && !maximized && IsIconic(front) && Owns(front) && lastOuter.TryGetValue(front, out outer))
            {
                // It comes back already centred, so nothing jumps after the picture has landed.
                var at = new Point(area.X + Math.Max(0, (area.Width - to.Width) / 2), area.Y + Math.Max(0, (area.Height - to.Height) / 2));
                outer.Offset(at.X - to.X, at.Y - to.Y); to.Location = at;
                Point o = WorkOffset(outer);
                p.normal = new Win32.RECT { Left = outer.Left - o.X, Top = outer.Top - o.Y, Right = outer.Right - o.X, Bottom = outer.Bottom - o.Y };
                p.showCmd = 7; p.flags |= 4; // stays minimized, asynchronously
                SetWindowPlacement(front, ref p);
            }
            strip.FlyIn(shot, card, to);
            Switch(g, front, false, StageStrip.FlightMs * 85 / 100); // it paints as the picture lands
        }
    }
}
