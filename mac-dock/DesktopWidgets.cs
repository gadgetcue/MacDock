// macOS-style desktop widgets: glass tiles on the wallpaper, below every app window. Right-click a widget (or
// "Edit Widgets..." in the menu bar logo menu and the dock menu) opens the gallery (DesktopWidgetsGallery.cs);
// drag to move (snaps to a grid). Drawing is in DesktopWidgetsDraw.cs. Saved in desktop-widgets.json.
// Test hook: lines in scratch\widgets.trigger next to the exe (gallery, close, add <type> <0-2>, remove <id>, expand <id>,
// collapse, shot, sheet).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    public sealed class DeskItem
    {
        public string Id, Type, Screen;
        public string Monitor;  // the monitor's own identity (DeskMonitors.cs)
        public int Size;        // 0 small, 1 medium, 2 large
        public int X, Y;        // 96-dpi units from the work area's top-left corner
        public string Data;     // the widget's own settings or text
        public List<DeskItem> Cards;  // a stack (Type "stack"): its widgets, and the one in front
        public int Front;
        public bool Smart;     // Smart Rotate: moves on by itself through the day
        public bool Suggest;   // Widget Suggestions: shows what you usually open at this time of day
        // What is on show: the widget itself, or the stack's front card.
        public DeskItem Face()
        {
            if (Cards == null || Cards.Count == 0) return this;
            Front = Math.Max(0, Math.Min(Cards.Count - 1, Front));
            DeskItem c = Cards[Front]; c.Size = Size; c.Screen = Screen; c.Monitor = Monitor;
            return c;
        }
    }

    public sealed class DeskFile
    {
        public Dictionary<string, int> Uses; // "time of day|widget" -> times opened, kept on this PC
        public bool ShowOnDesktop = true;
        public List<DeskItem> Widgets = new List<DeskItem>();
    }

    static partial class DeskWidgets
    {
        public const int Small = 164, Wide = 344, Gap = 16, Step = (Small + Gap) / 2;

        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] static extern IntPtr GetTopWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Win32.RECT r);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

        static DeskFile file;
        static readonly List<DeskWindow> windows = new List<DeskWindow>();
        static System.Windows.Forms.Timer tick;
        static WinEventProc foreground; // kept alive for the hook
        static IntPtr desk;
        static string screens;
        static int ticks;
        static readonly uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        static string FilePath { get { return Path.Combine(AppPaths.DataDir, "desktop-widgets.json"); } }
        static string Scratch { get { return Path.Combine(AppPaths.TestProfile ?? AppDomain.CurrentDomain.BaseDirectory, "scratch"); } }
        public static bool ShowOnDesktop { get { return file != null && file.ShowOnDesktop; } }

        // After the dock is up; a failure here never reaches the dock.
        public static void Start()
        {
            var wait = new System.Windows.Forms.Timer { Interval = 2500 };
            wait.Tick += (s, e) =>
            {
                wait.Dispose();
                try { Begin(); } catch (Exception ex) { Program.Log("Desktop widgets: " + ex); }
            };
            wait.Start();
        }

        static void Begin()
        {
            if (file != null) return;
            bool first = !File.Exists(FilePath);
            Load();
            if (first) Seed();
            screens = ScreenKey();
            Arrange();
            foreach (DeskItem i in file.Widgets) Open(i, false);
            tick = new System.Windows.Forms.Timer { Interval = 250 };
            tick.Tick += (s, e) => { if (PcGame.Quiet) return; try { Tick(); } catch (Exception ex) { Program.Log("Desktop widgets: " + ex); } };
            tick.Start();
            foreground = (h, ev, w, o, c, t, ms) => { try { SettleAll(); } catch (Exception ex) { Program.Log(ex); } };
            SetWinEventHook(3, 3, IntPtr.Zero, foreground, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND, out of context
            Program.Log("Desktop widgets: " + file.Widgets.Count + " shown");
            var warm = new System.Windows.Forms.Timer { Interval = 4000 };
            warm.Tick += (s, e) =>
            {
                if (PopAnim.Busy) return; // not under a running animation: next time round
                warm.Dispose();
                try
                {
                    var cost = System.Diagnostics.Stopwatch.StartNew();
                    FanGpu.Warm(3);
                    DeskGallery.Warm();
                    DeskDim.Warm();
                    Program.Log("Desktop widgets: gallery and stack editor warmed in " + cost.ElapsedMilliseconds + " ms");
                }
                catch (Exception ex) { Program.Log("Desktop widgets warm-up: " + ex.Message); }
            };
            warm.Start();
        }

        static void Load()
        {
            file = new DeskFile();
            try
            {
                if (!File.Exists(FilePath)) return;
                DeskFile f = new JavaScriptSerializer().Deserialize<DeskFile>(File.ReadAllText(FilePath, Encoding.UTF8));
                if (f != null && f.Widgets != null) file = f;
                foreach (DeskItem i in file.Widgets) if (i != null && i.Cards != null) i.Cards.RemoveAll(c => c == null || !DeskArt.Known(c.Type));
                file.Widgets.RemoveAll(i => i == null || (i.Cards == null ? !DeskArt.Known(i.Type) : i.Cards.Count == 0));
                foreach (DeskItem i in file.Widgets) i.Size = Math.Max(0, Math.Min(2, i.Size));
            }
            catch (Exception e)
            {
                Program.Log("Desktop widgets file: " + e.Message);
                try { File.Copy(FilePath, FilePath + ".damaged", true); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        public static List<DeskWindow> Windows { get { return windows; } }

        static int Band { get { int h = DateTime.Now.Hour; return h >= 5 && h < 11 ? 0 : h >= 11 && h < 17 ? 1 : h >= 17 && h < 22 ? 2 : 3; } }
        public static void Used(string type)
        {
            if (file == null) return;
            if (file.Uses == null) file.Uses = new Dictionary<string, int>();
            int n; file.Uses.TryGetValue(Band + "|" + type, out n); file.Uses[Band + "|" + type] = n + 1;
            Save();
        }
        public static int Uses(string type) { int n = 0; if (file != null && file.Uses != null) file.Uses.TryGetValue(Band + "|" + type, out n); return n; }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(FilePath + ".tmp", new JavaScriptSerializer().Serialize(file), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Replace(FilePath + ".tmp", FilePath, null);
                else File.Move(FilePath + ".tmp", FilePath);
            }
            catch (Exception e) { Program.Log("Desktop widgets save: " + e.Message); }
        }

        // The first run: a clock, a calendar and the weather in the top right corner.
        static void Seed()
        {
            Screen s = Screen.PrimaryScreen;
            int right = (int)(s.WorkingArea.Width / Dpi.Of(s)) - Gap;
            Put("clock", 0, s, right - Wide, Gap);
            Put("calendar", 0, s, right - Small, Gap);
            Put("weather", 1, s, right - Wide, Gap + Small + Gap);
            Save();
        }

        static DeskItem Put(string type, int size, Screen s, int x, int y)
        {
            var i = new DeskItem { Id = Guid.NewGuid().ToString("N").Substring(0, 8), Type = type, Size = size, X = x, Y = y };
            Belong(i, s);
            file.Widgets.Add(i);
            return i;
        }

        static DeskWindow OpenHeld(DeskItem i)
        {
            var w = new DeskWindow(i);
            windows.Add(w);
            w.Place();
            IntPtr made = w.Handle;
            DeskGlide.Hold(w, true);
            w.Appear(false);
            Settle(w.Handle);
            return w;
        }

        static void Open(DeskItem i, bool animate)
        {
            var w = new DeskWindow(i);
            windows.Add(w);
            w.Place();
            w.Appear(animate);
            Settle(w.Handle);
        }

        public static void Add(string type, int size)
        {
            if (file == null || !DeskArt.Known(type)) return;
            SetHidden(false); // adding a widget shows them all again
            Screen s = Screen.FromPoint(Cursor.Position);
            if (type == "islandcard") size = Math.Max(1, size); // a card is wide
            var i = Put(type, Math.Max(0, Math.Min(2, size)), s, 0, Gap);
            FirstFree(i, s);
            Save();
            Open(i, true);
        }

        // The first free slot, scanning columns from the right edge.
        static void FirstFree(DeskItem i, Screen s)
        {
            Size logical = Logical(i.Size);
            float k = Dpi.Of(s);
            int aw = (int)(s.WorkingArea.Width / k), ah = (int)(s.WorkingArea.Height / k);
            bool found = false;
            for (int x = aw - Gap - logical.Width; x >= Gap && !found; x -= Step)
                for (int y = Gap; y + logical.Height <= ah - Gap && !found; y += Step)
                    if (Free(i, x, y)) { i.X = x; i.Y = y; found = true; }
            if (!found) i.X = Math.Max(Gap, aw - Gap - logical.Width);
        }

        public static void Remove(DeskWindow w)
        {
            file.Widgets.Remove(w.Item);
            windows.Remove(w);
            Save();
            w.Vanish();
        }

        public static void Resize(DeskWindow w, int size)
        {
            if (w.Item.Size == size) return;
            w.Item.Size = size;
            Point p = Snap(w.Item, w.Item.X, w.Item.Y);
            w.Item.X = p.X; w.Item.Y = p.Y;
            Save();
            w.Place();
            w.Appear(true);
        }

        public static void ToggleShowOnDesktop() { file.ShowOnDesktop = !file.ShowOnDesktop; Save(); SettleAll(); }

        public static void OpenGallery()
        {
            try
            {
                if (file == null) Begin();
                DeskGallery.Toggle();
            }
            catch (Exception ex) { Program.Log("Widget gallery: " + ex); }
        }

        public static Size Logical(int size) { return new Size(size == 0 ? Small : Wide, size == 2 ? Wide : Small); }

        public static Screen ScreenOf(DeskItem i)
        {
            return away.ContainsKey(i) ? Screen.PrimaryScreen : Home(i) ?? Screen.PrimaryScreen;
        }

        static bool Free(DeskItem me, int x, int y)
        {
            var r = new Rectangle(new Point(x, y), Logical(me.Size));
            Screen s = ScreenOf(me);
            foreach (DeskItem o in file.Widgets)
            {
                if (o == me || ScreenOf(o).DeviceName != s.DeviceName || (away.ContainsKey(o) && !away.ContainsKey(me))) continue;
                var b = new Rectangle(Spot(o), Logical(o.Size));
                b.Inflate(Gap / 2, Gap / 2);
                if (b.IntersectsWith(Rectangle.Inflate(r, Gap / 2 - 1, Gap / 2 - 1))) return false;
            }
            return true;
        }

        // The nearest free grid slot inside the work area. The grid starts at the nearer side edge.
        public static Point Snap(DeskItem me, int x, int y)
        {
            Screen s = ScreenOf(me);
            float k = Dpi.Of(s);
            Size z = Logical(me.Size);
            int maxX = Math.Max(Gap, (int)(s.WorkingArea.Width / k) - Gap - z.Width), maxY = Math.Max(Gap, (int)(s.WorkingArea.Height / k) - Gap - z.Height);
            bool fromRight = x + z.Width / 2 > (maxX + z.Width + Gap) / 2;
            int gx = fromRight ? maxX - (int)Math.Round((maxX - x) / (double)Step) * Step : Gap + (int)Math.Round((x - Gap) / (double)Step) * Step;
            int gy = Gap + (int)Math.Round((y - Gap) / (double)Step) * Step;
            gx = Math.Max(Gap, Math.Min(maxX, gx)); gy = Math.Max(Gap, Math.Min(maxY, gy));
            for (int ring = 0; ring < 14; ring++)
            {
                Point best = Point.Empty; double near = double.MaxValue;
                for (int dx = -ring; dx <= ring; dx++)
                    for (int dy = -ring; dy <= ring; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != ring) continue;
                        int cx = gx + dx * Step, cy = gy + dy * Step;
                        if (cx < Gap || cy < Gap || cx > maxX || cy > maxY || !Free(me, cx, cy)) continue;
                        double d = (double)(cx - x) * (cx - x) + (double)(cy - y) * (cy - y);
                        if (d < near) { near = d; best = new Point(cx, cy); }
                    }
                if (near < double.MaxValue) return best;
            }
            return new Point(gx, gy);
        }

        static string ScreenKey()
        {
            var b = new StringBuilder();
            foreach (Screen s in Screen.AllScreens) b.Append(s.DeviceName).Append(s.WorkingArea).Append(Dpi.Of(s));
            return b.ToString();
        }

        static void Tick()
        {
            ticks++;
            if (ticks % 4 == 0)
            {
                string now = ScreenKey();
                if (now != screens) { screens = now; DeskExpand.Shut(); Arrange(); foreach (DeskWindow w in windows) w.Place(); }
            }
            if (Hidden) { Trigger(); return; }
            SettleAll();
            if (ticks % 2 == 0)
            {
                if (ticks % 4 == 0) DeskArt.Feed(windows, ticks / 4);
                foreach (DeskWindow w in windows) { if (ticks % 40 == 0) w.SmartTurn(); w.Refresh(false); }
            }
            Trigger();
        }

        public static void Restyle() { foreach (DeskWindow w in windows.ToArray()) w.Refresh(false); }

        // ---------- z-order: above the wallpaper and icons, below every app window ----------

        static string ClassOf(IntPtr h)
        {
            var b = new StringBuilder(64);
            NativeMethods.GetClassName(h, b, b.Capacity);
            return b.ToString();
        }

        static IntPtr DesktopHost()
        {
            if (desk != IntPtr.Zero && IsWindowVisible(desk) && FindWindowEx(desk, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return desk;
            desk = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return true;
                desk = h; return false;
            }, IntPtr.Zero);
            return desk;
        }

        static bool AppWindow(IntPtr h)
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return false;
            uint pid; GetWindowThreadProcessId(h, out pid);
            int cloaked; Win32.RECT r;
            if (pid == self)
            {
                // MacDock's own ordinary windows (Settings, panels) count too; its topmost ones are above anyway.
                var own = Control.FromHandle(h) as Form;
                if (own == null || own is DeskWindow || (GetWindowLong(h, -20) & 0x8) != 0) return false;
                return GetWindowRect(h, out r) && r.Right - r.Left >= 80 && r.Bottom - r.Top >= 60;
            }
            if ((DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0)) return false;
            if ((GetWindowLong(h, -20) & 0x80) != 0) return false; // other apps' tool windows
            if (!GetWindowRect(h, out r) || r.Right - r.Left < 80 || r.Bottom - r.Top < 60) return false;
            string c = ClassOf(h);
            return c != "Progman" && c != "WorkerW" && c != "Shell_TrayWnd" && c != "Shell_SecondaryTrayWnd";
        }

        static void SettleAll() { if (Hidden) return; foreach (DeskWindow w in windows) Settle(w.Handle); }
        public static void SettleOne(IntPtr h) { Settle(h); }

        static void Settle(IntPtr me)
        {
            if (AppPaths.TestProfile != null) { if ((GetWindowLong(me, -20) & 0x8) == 0) DeskWindow.Order(me, new IntPtr(-1)); return; } // above the test backdrop
            IntPtr host = DesktopHost();
            if (host == IntPtr.Zero) return;
            bool seen = false, covering = false;
            for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2))
            {
                if (h == me) { seen = true; continue; }
                if (h == host)
                {
                    if (!seen)
                    {
                        // The desktop is above the widget (Show Desktop raised it, or the widget sank under it).
                        if (!ShowOnDesktop && AnyAppBelow(host)) return;
                        IntPtr prev = GetWindow(host, 3);
                        bool top = prev == IntPtr.Zero || (GetWindowLong(prev, -20) & 0x8) != 0;
                        DeskWindow.Order(me, top ? IntPtr.Zero : prev);
                    }
                    else if (covering) DeskWindow.Order(me, new IntPtr(1)); // HWND_BOTTOM
                    return;
                }
                if (seen && !covering && AppWindow(h)) covering = true;
            }
        }

        static bool AnyAppBelow(IntPtr host)
        {
            for (IntPtr h = GetWindow(host, 2); h != IntPtr.Zero; h = GetWindow(h, 2)) if (AppWindow(h)) return true;
            return false;
        }

        // ---------- test hook ----------

        // Every widget in every size, drawn off screen into one picture.
        static void Sheet()
        {
            using (var b = new Bitmap(900, DeskArt.Types.Length * 360))
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.FromArgb(70, 90, 110));
                for (int t = 0; t < DeskArt.Types.Length; t++)
                    for (int z = 0, x = 8; z < 3; x += Logical(z).Width + 8, z++)
                    {
                        var state = g.Save();
                        g.TranslateTransform(x, t * 360 + 8);
                        DeskArt.Draw(g, new DeskItem { Type = DeskArt.Types[t][0], Size = z }, new RectangleF(PointF.Empty, Logical(z)), new List<KeyValuePair<RectangleF, Action>>());
                        g.Restore(state);
                    }
                Directory.CreateDirectory(Path.Combine(Scratch, "widgets"));
                b.Save(Path.Combine(Scratch, "widgets", "sheet.png"));
            }
            using (var b = new Bitmap(528 * 7, 568 * ((DeskArt.Types.Length + 6) / 7)))
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.FromArgb(70, 90, 110));
                for (int t = 0; t < DeskArt.Types.Length; t++)
                {
                    var state = g.Save();
                    g.TranslateTransform(t % 7 * 528 + 4, t / 7 * 568 + 4);
                    DeskArt.Detail(g, new DeskItem { Type = DeskArt.Types[t][0], Size = 2 }, new RectangleF(0, 0, 520, 560), new List<KeyValuePair<RectangleF, Action>>());
                    g.Restore(state);
                }
                b.Save(Path.Combine(Scratch, "widgets", "sheet-large.png"));
            }
        }

        static void Trigger()
        {
#if !SELFTEST
            return; // test hook: only in -SelfTest builds
#else
            string f = Path.Combine(Scratch, "widgets.trigger");
            if (!File.Exists(f)) return;
            string[] lines;
            try { lines = File.ReadAllLines(f); File.Delete(f); }
            catch (IOException) { return; } // still being written: next tick
            foreach (string line in lines)
            {
                string[] p = line.Trim().Split(' ');
                Program.Log("TRIGGER widgets " + line);
                if (p[0] == "gallery") DeskGallery.Toggle();
                else if (p[0] == "close") DeskGallery.Shut();
                else if (p[0] == "hideall" || p[0] == "showall") SetHidden(p[0] == "hideall");
                else if (p[0] == "pick" && p.Length > 1) DeskGallery.Pick(p[1]);
                else if (p[0] == "add" && p.Length > 2) { int z; int.TryParse(p[2], out z); Add(p[1], z); }
                else if (p[0] == "remove" && p.Length > 1) { DeskWindow w = windows.Find(x => x.Item.Id == p[1]); if (w != null) Remove(w); }
                else if (p[0] == "quit" && AppPaths.TestProfile != null) Application.Exit();
                else if (p[0] == "sheet") Sheet();
                else if (p[0] == "expand" && p.Length > 1) { DeskWindow w = windows.Find(x => x.Item.Id == p[1]); if (w != null) DeskExpand.Open(w); }
                else if (p[0] == "collapse") DeskExpand.Shut();
                else if (p[0] == "refresh" && p.Length > 1) { NetFeed feed = DeskNet.Of(p[1]); if (feed != null) feed.Want(true); } // the Refresh button
                else if (p[0] == "stack" && p.Length > 2) { DeskWindow a = windows.Find(x => x.Item.Id == p[1]), c = windows.Find(x => x.Item.Id == p[2]); if (a != null && c != null && a != c) Stack(a, c); }
                else if (p[0] == "page" && p.Length > 2) { DeskWindow w = windows.Find(x => x.Item.Id == p[1]); int d; if (w != null && int.TryParse(p[2], out d)) w.Turn(w.Item.Front + d, d); }
                else if (p[0] == "editmode") { if (DeskEditMode.On) DeskEditMode.Leave(); else DeskEditMode.Enter(); }
                else if (p[0] == "editstack" && p.Length > 1) { DeskStackEdit.Open(windows.Find(x => x.Item.Id == p[1])); }
                else if (p[0] == "unstack" && p.Length > 1) { DeskWindow w = windows.Find(x => x.Item.Id == p[1]); if (w != null) Unstack(w, true); }
                else if (p[0] == "shot")
                {
                    string dir = Path.Combine(Scratch, "widgets");
                    Directory.CreateDirectory(dir);
                    foreach (DeskWindow w in windows) { w.Refresh(true); w.SavePicture(Path.Combine(dir, w.Item.Type + "-" + w.Item.Size + "-" + w.Item.Id + ".png")); }
                    DeskGallery.SavePicture(Path.Combine(dir, "gallery.png"));
                    DeskExpand.SavePicture(Path.Combine(dir, "expanded.png"));
                    foreach (DeskWindow w in windows) Program.Log("Widget " + w.Item.Id + " " + w.Item.Type + " " + w.Item.Size + " at " + w.Bounds);
                }
            }
#endif
        }
    }

    sealed partial class DeskWindow : Form
    {
        public float CornerRadius { get { return DeskArt.Radius * scale; } } // for the screenshot picker
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
        [StructLayout(LayoutKind.Sequential)] struct WINDOWPOS { public IntPtr Hwnd, After; public int X, Y, Cx, Cy; public uint Flags; }

        static bool ordering;
        public static void Order(IntPtr h, IntPtr after)
        {
            ordering = true;
            try { SetWindowPos(h, after, 0, 0, 0, 0, 0x1 | 0x2 | 0x10); } // keep size, position and activation
            finally { ordering = false; }
        }

        public readonly DeskItem Item;
        readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
        readonly FrameTimer frames;
        readonly FrameClock clock = new FrameClock();
        Surface surface, moving;
        string drawn;
        float scale = 1;
        // appear / vanish: 0..1
        double shown = 1; bool vanishing;
        // dragging and settling into the grid
        Point grabbed, start; bool pressed, dragged, settling;
        Spring sx, sy; Point target;

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000; return cp; } // layered, tool window, never activated
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public DeskWindow(DeskItem item)
        {
            Item = item;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Text = "";
            frames = new FrameTimer(this);
            frames.Tick += (s, e) => { try { Frame(); } catch (Exception ex) { frames.Stop(); Program.Log("Widget motion: " + ex); } };
        }

        public void Place()
        {
            Screen s = DeskWidgets.ScreenOf(Item);
            scale = Dpi.Of(s);
            Size z = DeskWidgets.Logical(Item.Size);
            int w = (int)Math.Round(z.Width * scale), h = (int)Math.Round(z.Height * scale);
            Rectangle a = s.WorkingArea;
            Point spot = DeskWidgets.Spot(Item);
            int x = Math.Max(a.Left, Math.Min(a.Right - w, a.Left + (int)Math.Round(spot.X * scale)));
            int y = Math.Max(a.Top, Math.Min(a.Bottom - h, a.Top + (int)Math.Round(spot.Y * scale)));
            Bounds = new Rectangle(x, y, w, h);
            if (surface == null || surface.Width != w || surface.Height != h)
            {
                if (surface != null) surface.Dispose();
                if (moving != null) { moving.Dispose(); moving = null; }
                surface = new Surface(w, h);
                drawn = null;
            }
            if (Visible) Refresh(true);
        }

        public void Appear(bool animate)
        {
            if (DeskWidgets.Hidden) { away = true; shown = 0; IntPtr made = Handle; Render(); return; }
            if (!Visible) Show();
            NetFeed feed = DeskNet.Of(Item.Face().Type);
            if (feed != null) feed.Want(false, true);
            Render();
            LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, Width, Height), DeskArt.Radius * scale));
            if (animate && !Motion.Reduced) { shown = 0; clock.Reset(); Frame(); frames.Start(); }
            else { shown = 1; Push(); }
        }

        public void Vanish()
        {
            if (Motion.Reduced || away) { Close(); return; }
            fading = false; vanishing = true; clock.Reset(); frames.Start();
        }

        // Redraws when what it shows has changed and some of it can be seen.
        public void Refresh(bool force)
        {
            if (surface == null || vanishing || IsDisposed || paging || under != null || away || fading) return;
            string now = Stamp();
            if (!force && (now == drawn || Covered())) return;
            Render();
            if (shown >= 1) Push();
        }

        bool Covered()
        {
            Rectangle b = Bounds;
            foreach (Point p in new[] { new Point(b.Width / 2, b.Height / 2), new Point(12, 12), new Point(b.Width - 12, 12), new Point(12, b.Height - 12), new Point(b.Width - 12, b.Height - 12) })
                if (WindowFromPoint(new Point(b.Left + p.X, b.Top + p.Y)) == Handle) return false;
            return true;
        }

        string Stamp() { return DeskArt.Signature(Item.Face()) + Item.Front + (Item.Cards == null ? 0 : Item.Cards.Count) + Theme.Light + LiveBlur.On + Styles.ClearWidgets + DeskExpand.Enabled; }

        void Render()
        {
            drawn = Stamp();
            hits.Clear();
            using (Graphics g = surface.Begin())
            {
                g.ScaleTransform(scale, scale);
                try { DeskArt.Draw(g, Item.Face(), new RectangleF(PointF.Empty, DeskWidgets.Logical(Item.Size)), hits); }
                catch (Exception e) { Program.Log("Widget " + Item.Face().Type + ": " + e.Message); }
            }
            Decorate();
        }

        public Bitmap Picture { get { return surface.Bitmap; } }
        public float Zoom { get { return scale; } }

        bool veiled; // hidden while its large view is up
        public void Veil(bool on)
        {
            if (veiled == on || IsDisposed || surface == null) return;
            veiled = on;
            if (on && fx != null) fx.Reset();
            if (on) { surface.Present(Handle, Left, Top, 1); return; } // alpha 0 would also stop mouse hits: the rest of a swipe must still reach the tile
            LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, Width, Height), DeskArt.Radius * scale));
            Render(); Push();
        }

        public void SavePicture(string path) { if (surface != null) surface.Bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png); }

        void Push()
        {
            if (veiled || away || fading) return;
            Surface s = fx == null ? surface : fx.Compose(surface, scale);
            LiveBlur.Transform(this, fx == null ? 1 : fx.WholeScale(Whole, scale), Width / 2f, Height / 2f, 0); // a pressed tile takes its blur with it
            s.Present(Handle, Left, Top);
        }

        void Frame()
        {
            double dt = clock.Next();
            PopAnim.Touch();
            if (fading) { FadeFrame(dt); return; }
            if (PageFrame(dt)) return;
            if (settling)
            {
                sx.Step(target.X, 26, 0.82, dt); sy.Step(target.Y, 26, 0.82, dt);
                bool done = Math.Abs(sx.Value - target.X) < 0.5 && Math.Abs(sy.Value - target.Y) < 0.5 && Math.Abs(sx.Velocity) < 20 && Math.Abs(sy.Velocity) < 20;
                Location = done ? target : new Point((int)Math.Round(sx.Value), (int)Math.Round(sy.Value));
                if (done) { settling = false; frames.Stop(); }
                return;
            }
            shown = vanishing ? shown - dt / 0.16 : shown + dt / 0.26;
            if (vanishing && shown <= 0) { frames.Stop(); Close(); return; }
            if (!vanishing && shown >= 1) { shown = 1; frames.Stop(); Push(); return; }
            float t = (float)Tokens.EaseOut(shown), k = 0.86f + 0.14f * t;
            if (moving == null) moving = new Surface(surface.Width, surface.Height);
            using (Graphics g = moving.Begin())
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(surface.Bitmap, new RectangleF(Width * (1 - k) / 2, Height * (1 - k) / 2, Width * k, Height * k));
            }
            LiveBlur.Transform(this, k, Width / 2f, Height / 2f, 0);
            moving.Present(Handle, Left, Top, (byte)Math.Max(1, (int)(255 * t)));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            EndPaging();
            if (e.Button != MouseButtons.Left || vanishing) return;
            if (settling) { settling = false; frames.Stop(); }
            pressed = true; dragged = false; grabbed = Cursor.Position; start = Location;
            Capture = true;
            Fx.Down(new PointF(e.X / scale, e.Y / scale));
            HoldStart();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressed) { if (!vanishing && !settling) Fx.Move(new PointF(e.X / scale, e.Y / scale)); return; }
            Point c = Cursor.Position;
            int dx = c.X - grabbed.X, dy = c.Y - grabbed.Y;
            if (!dragged && Math.Abs(dx) + Math.Abs(dy) < 6 * scale) return;
            if (!dragged) { DeskExpand.Shut(); DeskStackEdit.Shut(); HoldEnd(); dragged = true; Fx.Reset(); Lift(); }
            Location = new Point(start.X + dx, start.Y + dy);
            Hover();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Menu(PointToScreen(e.Location)); return; }
            HoldEnd();
            if (!pressed) return;
            pressed = false; Capture = false;
            Fx.Up();
            if (!dragged)
            {
                var at = new PointF(e.X / scale, e.Y / scale);
                if (DeskEditMode.On) { EditTap(at); return; }
                for (int i = hits.Count - 1; i >= 0; i--)
                    if (hits[i].Key.Contains(at))
                    {
                        Fx.Fade(surface);
                        try { hits[i].Value(); } catch (Exception ex) { Program.Log(ex); }
                        Refresh(true);
                        return;
                    }
                if (DeskExpand.Enabled) { Fx.Reset(); DeskExpand.Open(this); }
                return;
            }
            Land();
            Screen s = Screen.FromPoint(new Point(Left + Width / 2, Top + Height / 2));
            Point from = Location;
            DeskWidgets.Belong(Item, s);
            float k = Dpi.Of(s);
            Point p = DeskWidgets.Snap(Item, (int)Math.Round((from.X - s.WorkingArea.Left) / k), (int)Math.Round((from.Y - s.WorkingArea.Top) / k));
            if (DeskWidgets.TryStack(this)) return;
            Item.X = p.X; Item.Y = p.Y;
            DeskWidgets.Save();
            if (k != scale) { Place(); LiveBlur.Set(this, new GlassShape(new RectangleF(0, 0, Width, Height), DeskArt.Radius * scale)); Push(); return; }
            target = new Point(s.WorkingArea.Left + (int)Math.Round(p.X * k), s.WorkingArea.Top + (int)Math.Round(p.Y * k));
            if (Motion.Reduced) { Location = target; return; }
            sx = new Spring(from.X); sy = new Spring(from.Y);
            settling = true; clock.Reset(); frames.Start();
        }

        void Menu(Point at)
        {
            var list = new List<MenuEntry>();
            string[] names = { "Small", "Medium", "Large" };
            for (int i = 0; i < 3; i++)
            {
                int size = i;
                MenuEntry m = MenuEntry.Item(names[i], null, () => DeskWidgets.Resize(this, size));
                m.Checked = Item.Size == i;
                list.Add(m);
            }
            list.Add(MenuEntry.Sep());
            list.Add(MenuEntry.Item("Edit Widgets...", null, () => DeskWidgets.OpenGallery()));
            list.Add(DeskWidgets.HideEntry());
            MenuEntry show = MenuEntry.Item("Show on Show Desktop", null, () => DeskWidgets.ToggleShowOnDesktop());
            show.Checked = DeskWidgets.ShowOnDesktop;
            list.Add(show);
            list.Add(MenuEntry.Sep());
            StackMenu(list);
            list.Add(MenuEntry.Item(Item.Cards == null ? "Remove Widget" : "Remove Stack", null, () => DeskWidgets.Remove(this)));
            var menu = new MenuPopup(list, at, 0, () => { });
            menu.launchpadGlass = true;
            menu.Show();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; } // WM_MOUSEACTIVATE: MA_NOACTIVATE
            if (m.Msg == 0x46 && !ordering) // WM_WINDOWPOSCHANGING: only the manager changes the z-order
            {
                var p = (WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(WINDOWPOS));
                p.Flags |= 0x4; // SWP_NOZORDER
                Marshal.StructureToPtr(p, m.LParam, false);
            }
            // wheel and two-finger scrolling stop here: nothing is passed on to the desktop or another window
            if (m.Msg == 0x20A) { Scroll(-(short)((long)m.WParam >> 16)); m.Result = IntPtr.Zero; return; }
            if (m.Msg == 0x20E) { Scroll((short)((long)m.WParam >> 16)); m.Result = (IntPtr)1; return; }
            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                frames.Dispose();
                if (fx != null) fx.Dispose();
                if (surface != null) { surface.Dispose(); surface = null; }
                if (moving != null) { moving.Dispose(); moving = null; }
            }
            base.Dispose(disposing);
        }
    }
}
