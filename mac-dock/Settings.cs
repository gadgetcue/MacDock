// MacDock settings window: a dark, macOS "System Settings"-style page (sidebar + grouped rows).
//
// Launcher options are stored as "@key value" lines in dock.txt (the same file the dock reads), so changes made here
// are picked up by the running dock (the taskbar option applies at once) and by the next start (the rest).
// The last sidebar section holds Windows-level settings: links into the Settings app and a few registry toggles.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // ---------- dock.txt directives ----------

    static class SetCfg
    {
        static readonly object gate = new object();

        static bool IsKey(string line, string key)
        {
            string t = line.Trim();
            if (!t.StartsWith("@")) return false;
            t = t.Substring(1);
            if (!t.StartsWith(key, StringComparison.OrdinalIgnoreCase)) return false;
            if (t.Length == key.Length) return true;
            char c = t[key.Length];
            return c == ' ' || c == '=' || c == '\t';
        }

        // The bar, dock and panels ask for settings many times a second. Answers are remembered until dock.txt's
        // timestamp or size changes (one cheap stat per call instead of reading and parsing the file).
        static readonly object memoGate = new object();
        static readonly Dictionary<string, string> memo = new Dictionary<string, string>();
        static long memoTicks = -1, memoLen = -1; static int memoAt;
        public static volatile int Version; // bumped by every save made here
        static void ForgetMemo() { lock (memoGate) { memo.Clear(); memoTicks = -1; memoLen = -1; Version++; } }

        // The last value read for each key: a save replaces dock.txt, and a read in that moment must not look like "not set"
        // (the weather widget would fall back to another city and show "Loading").
        static readonly Dictionary<string, string> last = new Dictionary<string, string>();
        static string Last(string key) { lock (memoGate) { string v; return last.TryGetValue(key, out v) ? v : null; } }

        public static string Get(string key)
        {
            try
            {
                int now = Environment.TickCount;
                long ticks, len;
                lock (memoGate)
                {
                    string hit;
                    if (memoTicks >= 0 && unchecked(now - memoAt) < 100 && memo.TryGetValue(key, out hit)) return hit; // stat at most ~10x a second
                }
                var fi = new FileInfo(AppPaths.Config);
                if (!fi.Exists) return Last(key);
                ticks = fi.LastWriteTimeUtc.Ticks; len = fi.Length;
                lock (memoGate)
                {
                    if (ticks != memoTicks || len != memoLen) { memo.Clear(); memoTicks = ticks; memoLen = len; }
                    memoAt = now;
                    string hit;
                    if (memo.TryGetValue(key, out hit)) return hit;
                }
                string found = null;
                foreach (string raw in File.ReadAllLines(AppPaths.Config))
                {
                    if (!IsKey(raw, key)) continue;
                    string t = raw.Trim().Substring(1 + key.Length);
                    int eq = t.IndexOf('=');
                    found = (eq >= 0 ? t.Substring(eq + 1) : t).Trim();
                }
                lock (memoGate) { if (ticks == memoTicks && len == memoLen) memo[key] = found; last[key] = found; }
                return found;
            }
            catch { return Last(key); }
        }

        public static bool GetBool(string key, bool def)
        {
            string v = Get(key);
            if (v == null) return def;
            v = v.ToLowerInvariant();
            return !(v == "off" || v == "false" || v == "no" || v == "0");
        }

        public static event Action<string> Saved;
        public static void SetBool(string key, bool on) { Set(key, on ? "on" : "off", false); var saved = Saved; if (saved != null) saved(key); }

        // value == null removes the line. useEquals writes "@key = value", otherwise "@key value".
        public static void Set(string key, string value, bool useEquals)
        {
            lock (gate)
            {
                // Readers (this dock's other threads, scanners) can hold dock.txt for a moment: try again before telling the user.
                for (int attempt = 1; ; attempt++)
                try
                {
                    lock (SettingsStore.Gate) // read and write as one step, so no other save lands in between
                    {
                    string[] have = SettingsStore.ReadSettled(AppPaths.Config);
                    if (have == null && File.Exists(AppPaths.Config)) { Program.Log("dock.txt is blank: not saving " + key + " over it"); return; }
                    List<string> lines = have == null ? new List<string>() : have.ToList();
                    string newLine = value == null ? null : (useEquals ? "@" + key + " = " + value : "@" + key + " " + value);

                    int first = -1;
                    for (int i = lines.Count - 1; i >= 0; i--)
                    {
                        if (!IsKey(lines[i], key)) continue;
                        lines.RemoveAt(i);
                        first = i;
                    }
                    if (newLine != null)
                    {
                        if (first < 0)
                        {
                            // Before the first pin, after the leading comments and options.
                            first = lines.Count;
                            for (int i = 0; i < lines.Count; i++)
                            {
                                string t = lines[i].Trim();
                                if (t.Length == 0 || t.StartsWith("#") || t.StartsWith("@")) continue;
                                first = i;
                                break;
                            }
                        }
                        lines.Insert(first, newLine);
                    }
                    SettingsStore.WriteLines(AppPaths.Config, lines, new UTF8Encoding(true));
                    ForgetMemo();
                    return;
                    }
                }
                catch (Exception ex)
                {
                    if (ex is IOException && attempt < 40) { System.Threading.Thread.Sleep(50); continue; }
                    MacBox.Show("Could not save settings:\n" + ex.Message, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
        }
    }

    // ---------- colours and small helpers ----------

    // Label that paints its own text with ClearTypeGridFit on an opaque fill (sharp, hinted Inter).
    class CrispLabel : Label
    {
        public CrispLabel() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, ClientRectangle);
            SetText.DrawText(g, Text, Font, ClientRectangle, ForeColor, BackColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | ((Tag as string) == "note" ? TextFormatFlags.EndEllipsis : TextFormatFlags.WordBreak));
        }
    }

    static class SetUi
    {
        static string iconFontName; static bool iconFontKnown;
        public static string IconFont
        {
            get
            {
                if (!iconFontKnown) { iconFontKnown = true; iconFontName = HasFont("Segoe Fluent Icons") ? "Segoe Fluent Icons" : (HasFont("Segoe MDL2 Assets") ? "Segoe MDL2 Assets" : null); }
                return iconFontName;
            }
        }

        // Dark theme: pure black is the acrylic window's see-through colour, so anything painted black shows the blurred
        // backdrop. Light theme paints opaque light surfaces instead. Apply() swaps the whole palette.
        public static Color Side, Content, Card, CardLine, Text, Dim;
        public static Color Track, Chevron, RowLine, SepLine, SearchFill, SearchLine, PillFill, PillLine, NavDim, HoverFill, EdgeLine;
        public static readonly Color Accent = Color.FromArgb(10, 132, 255);
        public static bool Dark = true;

        static SetUi() { Apply(true); }

        public static void Apply(bool dark)
        {
            Dark = dark;
            if (dark)
            {
                Side = Color.FromArgb(37, 37, 39); Content = Color.FromArgb(37, 37, 39);
                Card = Color.FromArgb(46, 46, 49); CardLine = Color.FromArgb(52, 52, 56);
                Text = Color.FromArgb(236, 236, 240); Dim = Color.FromArgb(150, 150, 160);
                Track = Color.FromArgb(92, 92, 98); Chevron = Color.FromArgb(125, 125, 135); RowLine = Color.FromArgb(62, 62, 66);
                SepLine = Color.FromArgb(60, 255, 255, 255);
                SearchFill = Color.FromArgb(70, 70, 73); SearchLine = Color.FromArgb(78, 78, 82);
                PillFill = Color.FromArgb(48, 48, 51); PillLine = Color.FromArgb(78, 78, 82);
                NavDim = Color.FromArgb(100, 100, 108); HoverFill = Color.FromArgb(22, 255, 255, 255); EdgeLine = Color.FromArgb(24, 255, 255, 255);
            }
            else
            {
                Side = Color.FromArgb(246, 246, 249); Content = Color.FromArgb(246, 246, 249);
                Card = Color.FromArgb(255, 255, 255); CardLine = Color.FromArgb(218, 218, 224);
                Text = Color.FromArgb(28, 28, 32); Dim = Color.FromArgb(112, 112, 122);
                Track = Color.FromArgb(200, 200, 206); Chevron = Color.FromArgb(160, 160, 170); RowLine = Color.FromArgb(228, 228, 233);
                SepLine = Color.FromArgb(40, 0, 0, 0);
                SearchFill = Color.FromArgb(247, 247, 250); SearchLine = Color.FromArgb(204, 204, 212);
                PillFill = Color.FromArgb(255, 255, 255); PillLine = Color.FromArgb(214, 214, 220);
                NavDim = Color.FromArgb(180, 180, 188); HoverFill = Color.FromArgb(18, 0, 0, 0); EdgeLine = Color.FromArgb(28, 0, 0, 0);
            }
        }

        // "dark", "light" or "system" (follow the Windows app theme), from "@theme" in dock.txt.
        public static string ThemeSetting()
        {
            string v = (SetCfg.Get("theme") ?? "dark").Trim().ToLowerInvariant();
            return v == "light" || v == "system" ? v : "dark";
        }

        public static bool WantDark()
        {
            string t = ThemeSetting();
            return t == "system" ? RegInt(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) == 0 : t == "dark";
        }

        // Light-theme variant of a sidebar icon tile: dull greys become a clearer mid grey so white glyphs stay readable.
        public static Color Tile(Color c)
        {
            if (Dark) return c;
            int hi = Math.Max(c.R, Math.Max(c.G, c.B)), lo = Math.Min(c.R, Math.Min(c.G, c.B));
            return hi - lo < 24 ? Color.FromArgb(132, 132, 142) : c;
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }


        public static bool HasFont(string name)
        {
            return Typography.Installed(name); // fast GDI check: enumerating every installed font took seconds on this machine
        }

        public static void OpenTarget(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception ex) { MacBox.Show("Could not open " + target + "\n" + ex.Message, "MacDock"); }
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ChoiceKey = @"Software\MacDock";
        // Autostart is opt-in: AutostartChoice is 1 only after the person chose it (installer or the Settings toggle).
        public static bool GetAutostart() { return RegInt(ChoiceKey, "AutostartChoice", -1) == 1; }
        public static void SetAutostart(bool on)
        {
            RegSet(ChoiceKey, "AutostartChoice", on ? 1 : 0);
            System.Threading.ThreadPool.QueueUserWorkItem(_ => ApplyAutostart());
        }

        static string AutoExe()
        {
            try
            {
                string i = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDock", "bin", "MacDock.exe");
                return Path.GetFullPath(File.Exists(i) ? i : Application.ExecutablePath);
            }
            catch (Exception ex) { Program.Log(ex); return Application.ExecutablePath; }
        }

        // Every launch (and after the Settings toggle): make Windows match the person's choice.
        public static void EnsureAutostart()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ => ApplyAutostart());
        }

        static readonly object autoLock = new object();

        // The per-user Run value (listed in Task Manager > Startup apps) plus a logon-only task (MacDockLogon) that starts the
        // dock first, because Windows runs Run entries one after another. On: set both. Off: remove both. The later start just exits.
        // Never chosen: nothing is created. Crash restarts are the dock's own job (Program.Relaunch, RegisterApplicationRestart).
        static void ApplyAutostart()
        {
            lock (autoLock)
            {
                try
                {
                    int choice = RegInt(ChoiceKey, "AutostartChoice", -1);
                    if (choice == -1) return;
                    using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    {
                        if (choice == 1) k.SetValue("MacDock", "\"" + AutoExe() + "\"");
                        else k.DeleteValue("MacDock", false);
                    }
                    LogonTask(choice == 1 && !StartupDisabled());
                }
                catch (Exception ex) { Program.Log(ex); }
            }
        }

        // Switched off in Task Manager > Startup apps (odd first byte): the task must not start the dock either.
        static bool StartupDisabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"))
            {
                var v = k == null ? null : k.GetValue("MacDock") as byte[];
                return v != null && v.Length > 0 && (v[0] & 1) == 1;
            }
        }

        // One logon trigger, no repeat, no restart. Priority 2 = above normal from the first instruction (the default, 7, is below normal).
        static void LogonTask(bool on)
        {
            const string name = "MacDockLogon";
            const System.Reflection.BindingFlags call = System.Reflection.BindingFlags.InvokeMethod;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service"); object svc = Activator.CreateInstance(t);
                t.InvokeMember("Connect", call, null, svc, null);
                object root = t.InvokeMember("GetFolder", call, null, svc, new object[] { "\\" });
                if (!on)
                {
                    try { root.GetType().InvokeMember("DeleteTask", call, null, root, new object[] { name, 0 }); }
                    catch (Exception) { } // not there
                    return;
                }
                string user = System.Security.SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
                string xml = "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                    + "<Triggers><LogonTrigger><UserId>" + user + "</UserId></LogonTrigger></Triggers>"
                    + "<Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>"
                    + "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"
                    + "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>2</Priority></Settings>"
                    + "<Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(AutoExe()) + "</Command><Arguments>--detached</Arguments></Exec></Actions></Task>";
                // 6 = create or update, 3 = interactive token
                root.GetType().InvokeMember("RegisterTask", call, null, root, new object[] { name, xml, 6, null, null, 3, null });
                Program.Log("logon task set");
            }
            catch (Exception ex) { Program.Log(ex); } // the Run value still starts the dock
        }

        public static int RegInt(string path, string name, int def)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(path))
                {
                    if (k == null) return def;
                    object v = k.GetValue(name);
                    return v is int ? (int)v : def;
                }
            }
            catch { return def; }
        }
        public static void RegSet(string path, string name, int value)
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(path)) k.SetValue(name, value, RegistryValueKind.DWord); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
        public static void BroadcastSettingChange(string what)
        {
            // off the UI thread: a slow or busy top-level window must never stall Settings
            var t = new System.Threading.Thread(() =>
            {
                try { UIntPtr r; SendMessageTimeout(new IntPtr(0xFFFF), 0x1A, UIntPtr.Zero, what, 2, 1000, out r); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
            t.IsBackground = true; t.Start();
        }

        // Shuts MacDock down for good: blocks self-relaunch, kills other MacDock.exe, exits.
        public static void ForceStop()
        {
            Program.QuitRequested = true;
            try
            {
                int me = Process.GetCurrentProcess().Id;
                foreach (var p in Process.GetProcessesByName("MacDock"))
                {
                    try { if (p.Id != me) p.Kill(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    p.Dispose();
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            Application.Exit();
        }

        public static void RestartApp()
        {
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--wait") { UseShellExecute = false });
                Application.Exit();
            }
            catch (Exception ex) { MacBox.Show("Could not restart MacDock:\n" + ex.Message, "MacDock"); }
        }
    }

    // ---------- controls ----------

    // macOS-style switch: green when on, white knob, grey when off, knob slides.
    sealed class SetToggle : Control
    {
        bool on;
        float pos;            // 0 = off, 1 = on (animated)
        FrameTimer anim;
        public event EventHandler Changed;
        public static readonly Color Green = Color.FromArgb(52, 199, 89);

        public SetToggle()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Size = new Size(40, 24);
            Cursor = Cursors.Hand;
        }

        public bool On
        {
            get { return on; }
            set { if (on == value) return; on = value; Animate(); }
        }

        void Animate()
        {
            if (!IsHandleCreated || !Visible) { pos = on ? 1f : 0f; Invalidate(); return; }
            if (anim != null) return; // already moving: it follows "on"
            var clock = new FrameClock(); clock.Reset();
            anim = new FrameTimer(this); // one step per monitor refresh
            anim.Tick += (s, e) =>
            {
                float target = on ? 1f : 0f;
                pos += (target - pos) * (float)(1 - Math.Exp(-28 * clock.Next()));
                if (Math.Abs(target - pos) < 0.02f) { pos = target; anim.Dispose(); anim = null; }
                Invalidate();
                Update();
            };
            anim.Start();
        }

        protected override void Dispose(bool disposing) { if (disposing && anim != null) { anim.Dispose(); anim = null; } base.Dispose(disposing); }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); pos = on ? 1f : 0f; }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            on = !on;
            Animate();
            if (Changed != null) Changed(this, EventArgs.Empty);
        }

        static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var track = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            Color tc = Mix(SetUi.Track, Green, pos);
            using (var path = SetUi.Round(track, track.Height / 2))
            using (var b = new SolidBrush(Color.FromArgb(Enabled ? 255 : 110, tc)))
                g.FillPath(b, path);
            float k = Height - 5;
            float x = 2.5f + (Width - k - 5f) * pos;
            using (var sh = new SolidBrush(Color.FromArgb(Enabled ? 40 : 15, 0, 0, 0)))
                g.FillEllipse(sh, x, 3f, k, k);
            using (var b = new SolidBrush(Color.FromArgb(Enabled ? 255 : 170, 255, 255, 255)))
                g.FillEllipse(b, x, 2.5f, k, k);
        }
    }

    sealed class SetRow : Control
    {
        public string Label, Value;
        public string Sub; // optional wrapped second line under the label; the row grows to fit it
        public int Symbol;  // RowSymbol drawn before the label (0: none)
        public int Indent;  // a row that belongs inside the group above it
        public string Icon, Glyph; // or a sidebar symbol: page key and icon-font glyph
        public bool Down;   // the chevron points down: what the row unfolds is showing
        int subW = -1, subH;
        public bool Chevron;
        public Control Widget;
        public Action Click;
        public Action Clear;   // a recorded value: the round x (or a right-click) removes it
        public bool Check;     // the chosen one of a list: a drawn tick at the right
        public Action Source;  // a small blue "Source" link before the value, with its own click
        public bool Out;       // the whole row is a link: blue label and an arrow
        Rectangle sourceAt;
        public bool Highlight; // set briefly when a search result jumps here
        public bool NoHover;   // text-field rows: the opaque TextBox would show as a dark box on a lit row
        int widgetW;

        // A dependent option whose master switch is off: label dimmed, control visible but inactive.
        public bool Greyed { set { greyed = value; if (Widget != null) Widget.Enabled = !value; Invalidate(); } }
        bool greyed;

        public SetRow(string label)
        {
            Label = label;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Height = SetCard.RowH;
        }

        int SubWidth(int w) { return Math.Max(60, w - 14 - 12 - (Widget != null ? widgetW + 12 : 0) - (Chevron ? 14 : 0) - (Symbol != 0 ? 34 : 0)); }

        public int HeightFor(int w)
        {
            if (string.IsNullOrEmpty(Sub)) return SetCard.RowH;
            int tw = SubWidth(w);
            if (tw != subW) { subW = tw; subH = SetText.MeasureText(Sub, Typography.Caption(), new Size(tw, 0), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Height; }
            return Math.Max(56, 9 + 20 + 2 + subH + 10);
        }

        public void SetWidget(Control w)
        {
            Widget = w;
            widgetW = w.Width;
            Controls.Add(w);
            w.MouseEnter += (s, e) => Point_();
            w.MouseLeave += (s, e) => Point_();
            PlaceWidget();
        }

        void PlaceWidget()
        {
            if (Widget == null) return;
            // Keep at least ~130px for the label so a wide widget never runs over it.
            int maxW = Math.Max(60, Width - 14 - 130 - 12 - (Chevron ? 14 : 0));
            Widget.Width = Math.Min(widgetW, maxW);
            Widget.Left = Width - 12 - (Chevron ? 14 : 0) - Widget.Width;
            Widget.Top = (Height - Widget.Height) / 2;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); PlaceWidget(); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            var m = e as MouseEventArgs;
            if (Clear != null && m != null && (m.Button == MouseButtons.Right || m.X >= Width - 38)) { Clear(); return; }
            if (Source != null && m != null && sourceAt.Contains(m.Location)) { Source(); return; }
            if (Click != null) Click();
        }

        // An arrow pointing up and right, as macOS marks a link that leaves the app.
        static void OutArrow(Graphics g, float x, float y)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.FromArgb(10, 132, 255), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLine(pen, x, y + 7, x + 7, y);
                g.DrawLines(pen, new[] { new PointF(x + 2, y), new PointF(x + 7, y), new PointF(x + 7, y + 5) });
            }
        }

        // Hover: the menus' rounded fill with the widgets' soft light at the pointer. Only one row is ever lit:
        // scrolling can move a row away from under the pointer without a MouseLeave.
        int litX = -1;
        static Bitmap glow;
        static SetRow litRow;
        public static void Unlight()
        {
            SetRow r = litRow;
            litRow = null;
            if (r != null && !r.IsDisposed) { r.litX = -1; r.Invalidate(); }
        }
        void Point_()
        {
            Point p = PointToClient(Cursor.Position);
            bool on = !greyed && !NoHover && (Click != null || Widget != null || Source != null) && ClientRectangle.Contains(p);
            if (Source != null) Cursor = on && (Click != null || sourceAt.Contains(p)) ? Cursors.Hand : Cursors.Default;
            int x = on ? p.X : -1;
            if (x == litX) return;
            if (on && litRow != this) { Unlight(); litRow = this; }
            litX = x;
            Cursor = on && (Click != null || (Source != null && sourceAt.Contains(p))) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Point_(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Point_(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            const TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            int right = Width - 12;
            if (litX >= 0)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = SetUi.Round(new RectangleF(4.5f, 3.5f, Width - 9, Height - 7), 7))
                using (var b = new SolidBrush(SetUi.HoverFill))
                {
                    g.FillPath(b, path);
                    if (PressFx.On)
                    {
                        if (glow == null) glow = PressFx.Glow(1);
                        var old = g.Save(); g.SetClip(path); g.DrawImage(glow, litX - glow.Width / 2, Height / 2 - glow.Height / 2); g.Restore(old);
                    }
                }
            }
            if (Highlight)
                using (var path = SetUi.Round(new RectangleF(4.5f, 3.5f, Width - 9, Height - 7), 10))
                using (var b = new SolidBrush(Color.FromArgb(90, 59, 130, 246))) g.FillPath(b, path);
            if (Chevron)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(SetUi.Chevron, 1.6f))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                    float cx = right - 5, cy = Height / 2f;
                    g.DrawLines(pen, Down ? new[] { new PointF(cx - 2, cy - 2), new PointF(cx + 2, cy + 2), new PointF(cx + 6, cy - 2) } : new[] { new PointF(cx, cy - 4), new PointF(cx + 4, cy), new PointF(cx, cy + 4) });
                }
                right -= 14;
            }
            if (Check)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float y = Height / 2f;
                using (var pen = new Pen(Color.FromArgb(10, 132, 255), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, new[] { new PointF(right - 14, y), new PointF(right - 10, y + 4.5f), new PointF(right - 2, y - 5) });
                right -= 22;
            }
            if (Clear != null)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float cx = right - 8, cy = Height / 2f;
                using (var b = new SolidBrush(SetUi.Chevron)) g.FillEllipse(b, cx - 8, cy - 8, 16, 16);
                using (var pen = new Pen(Color.White, 1.6f))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, cx - 3, cy - 3, cx + 3, cy + 3);
                    g.DrawLine(pen, cx - 3, cy + 3, cx + 3, cy - 3);
                }
                right -= 24;
            }
            int labelRight = Width - 12;
            if (!string.IsNullOrEmpty(Value))
            {
                Font vf = Typography.Body();
                int vw = SetText.MeasureText(g, Value, vf, new Size(int.MaxValue, Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 2;
                vw = Math.Min(vw, (int)(Width * 0.45f));
                int left = right - vw;
                SetText.DrawText(g, Value, vf, new Rectangle(left, 0, vw, Height), SetUi.Dim, f | TextFormatFlags.Right);
                labelRight = left - 12;
            }
            else if (Widget != null) labelRight = Widget.Left - 12;
            else labelRight = right;
            if (Source != null)
            {
                Font sf = Typography.Body();
                int sw = SetText.MeasureText(g, "Source", sf, new Size(int.MaxValue, Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 2;
                int end = string.IsNullOrEmpty(Value) ? labelRight : labelRight - 6;
                sourceAt = new Rectangle(end - sw - 14, 0, sw + 14, Height);
                SetText.DrawText(g, "Source", sf, new Rectangle(sourceAt.X, 0, sw, Height), Color.FromArgb(10, 132, 255), f | TextFormatFlags.Right);
                OutArrow(g, sourceAt.X + sw + 4, Height / 2f - 3.5f);
                labelRight = sourceAt.X - 12;
            }
            if (Out) { Chevron = false; OutArrow(g, Width - 22, Height / 2f - 3.5f); }
            if (!string.IsNullOrEmpty(Sub))
            {
                int x = 14 + Indent, tw = SubWidth(Width) - Indent;
                if (Symbol != 0) { RowSymbol.Draw(g, Symbol, new RectangleF(14 + Indent, (Height - 28) / 2f, 28, 28)); x += 38; tw -= 4; }
                if (!string.IsNullOrEmpty(Value) || Source != null) tw = Math.Max(60, Math.Min(tw, labelRight - x));
                SetText.DrawText(g, Label, Typography.Text(10.5f, Weight.Medium), new Rectangle(x, 6, tw, 25), SetUi.Text, f | TextFormatFlags.Left);
                SetText.DrawText(g, Sub, Typography.Caption(), new Rectangle(x, 31, tw, Math.Max(0, Height - 31)), SetUi.Dim, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                return;
            }
            int lead = 14 + Indent;
            if (Symbol != 0) { RowSymbol.Draw(g, Symbol, new RectangleF(14 + Indent, (Height - 24) / 2f, 24, 24)); lead = 50 + Indent; }
            else if (Icon != null && SideIcons.Draw(g, Icon, new RectangleF(14, (Height - 24) / 2f, 24, 24), Glyph ?? "", SetUi.IconFont)) lead = 50;
            SetText.DrawText(g, Label, Typography.Body(), new Rectangle(lead, 0, Math.Max(0, labelRight - lead), Height), greyed ? SetUi.Dim : Out ? Color.FromArgb(10, 132, 255) : SetUi.Text, f | TextFormatFlags.Left);
        }
    }

    sealed class SetCard : Control
    {
        public const int RowH = 46;
        readonly List<SetRow> rows = new List<SetRow>();

        public SetCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = SetUi.Content;
        }

        public IEnumerable<SetRow> Rows { get { return rows; } }

        public SetRow Add(SetRow r)
        {
            rows.Add(r);
            Controls.Add(r);
            Height = HeightFor(Width);
            LayoutRows();
            return r;
        }

        public int HeightFor(int w)
        {
            int h = 0;
            foreach (SetRow r in rows) h += r.HeightFor(w);
            return h;
        }

        void LayoutRows()
        {
            int y = 0;
            foreach (SetRow r in rows) { int h = r.HeightFor(Width); r.SetBounds(0, y, Width, h); y += h; }
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutRows(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(SetUi.Content);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var path = SetUi.Round(r, 12))
            {
                using (var b = new SolidBrush(SetUi.Card)) g.FillPath(b, path);
                using (var p = new Pen(SetUi.CardLine)) g.DrawPath(p, path);
            }
            using (var p = new Pen(SetUi.RowLine))
                for (int i = 1; i < rows.Count; i++) g.DrawLine(p, rows[i].Icon != null || rows[i].Symbol != 0 ? 50 : 14, rows[i].Top, Width - 14, rows[i].Top);
        }
    }

    // macOS-style slider: thin rounded track, accent fill, white knob. Changed fires for every move while dragging.
    sealed class SetSlider : Control
    {
        const int Pad = 11;
        double val;
        bool drag;
        public event Action<double> Changed;

        public SetSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Size = new Size(230, 28);
            Cursor = Cursors.Hand;
        }

        public double Value { get { return val; } set { val = Math.Max(0, Math.Min(1, value)); Invalidate(); } }

        void Pick(int x)
        {
            double v = (x - Pad) / (double)Math.Max(1, Width - 2 * Pad);
            val = Math.Max(0, Math.Min(1, v));
            Invalidate();
            Update(); // paint the knob before the handler's work
            if (Changed != null) Changed(val);
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { drag = true; Capture = true; Pick(e.X); } }
        int lit = -1; // pointer x while hovering
        Bitmap glow;
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); lit = e.X; if (drag) Pick(e.X); else Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); lit = -1; Invalidate(); }
        protected override void Dispose(bool disposing) { if (disposing && glow != null) glow.Dispose(); base.Dispose(disposing); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); drag = false; Capture = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int a = Enabled ? 255 : 110;
            float k = Height / 28f, cy = Height / 2f, x = Pad + (float)val * (Width - 2 * Pad);
            var track = new RectangleF(Pad, cy - 3 * k, Width - 2 * Pad, 6 * k);
            if (lit >= 0 && Enabled && PressFx.On)
                using (var area = SetUi.Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), (Height - 1) / 2f))
                using (var wash = new SolidBrush(Color.FromArgb(Theme.Light ? 14 : 22, Theme.Light ? Color.Black : Color.White)))
                {
                    g.FillPath(wash, area);
                    if (glow == null) glow = PressFx.Glow(k);
                    var old = g.Save(); g.SetClip(area); g.DrawImage(glow, lit - glow.Width / 2, (int)cy - glow.Height / 2); g.Restore(old);
                }
            Color fill = Color.FromArgb(a, Theme.Light ? Color.FromArgb(28, 28, 30) : Color.White);
            using (var p = SetUi.Round(track, 3 * k))
            using (var b = new SolidBrush(SetUi.Track)) g.FillPath(b, p);
            if (x > Pad)
                using (var p = SetUi.Round(new RectangleF(Pad, track.Y, x - Pad, track.Height), 3 * k))
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            if (Enabled) SliderKnob.Draw(g, track, val, drag, k, fill, SetUi.Track, this, () => { if (!IsDisposed) Invalidate(); });
        }
    }

    // Mini dock illustration for Settings > Dock: icon size and magnification follow the sliders; the pointer drives the zoom.
    sealed class SetDockPreview : Control
    {
        const int Count = 7;
        static readonly Color[] Cols = { Color.FromArgb(70, 140, 235), Color.FromArgb(235, 100, 90), Color.FromArgb(90, 190, 120), Color.FromArgb(240, 180, 70), Color.FromArgb(160, 110, 220), Color.FromArgb(70, 190, 200), Color.FromArgb(150, 150, 160) };
        public int DockSize = 48;
        public double Magnify = 1.75;
        float mx = -1;

        public SetDockPreview()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = SetUi.Content;
            Height = 150;
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); mx = e.X; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); mx = -1; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(SetUi.Content);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var path = SetUi.Round(r, 14))
            {
                using (var b = new LinearGradientBrush(r, Color.FromArgb(60, 80, 130), Color.FromArgb(30, 36, 60), 90f)) g.FillPath(b, path);
                using (var p = new Pen(SetUi.CardLine)) g.DrawPath(p, path);
            }
            const float k = 0.6f; // preview scale
            float s = DockSize * k, gap = 5, pad = 7;
            float total = Count * s + (Count - 1) * gap;
            float x0 = (Width - total) / 2f;
            float center = mx >= 0 ? mx : x0 + total / 2f;
            // zoom per icon: cosine falloff within ~2.2 icons of the pointer
            var sc = new float[Count]; var xs = new float[Count];
            float cx = x0 + s / 2f;
            float reach = 2.2f * (s + gap), sum = 0;
            for (int i = 0; i < Count; i++)
            {
                float d = Math.Abs(x0 + i * (s + gap) + s / 2f - center);
                float t = d >= reach ? 0 : (float)(0.5 + 0.5 * Math.Cos(Math.PI * d / reach));
                sc[i] = 1f + (float)(Magnify - 1) * t;
                sum += s * sc[i] + (i < Count - 1 ? gap : 0);
            }
            float x = (Width - sum) / 2f;
            float baseY = Height - 22 - pad;
            float dockH = s + pad * 2;
            using (var p = SetUi.Round(new RectangleF((Width - sum) / 2f - pad - 4, baseY - s - pad, sum + 2 * pad + 8, dockH), 16))
            {
                using (var b = new SolidBrush(Color.FromArgb(90, 255, 255, 255))) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(pen, p);
            }
            for (int i = 0; i < Count; i++)
            {
                float sz = s * sc[i];
                var rc = new RectangleF(x, baseY - sz, sz, sz);
                using (var p = SetUi.Round(rc, sz * 0.23f))
                using (var b = new LinearGradientBrush(rc, ControlPaint.Light(Cols[i], 0.25f), Cols[i], 90f)) g.FillPath(b, p);
                x += sz + gap;
            }
        }
    }

    // ---------- power and wallpaper plumbing ----------

    static class SetSys
    {
        [DllImport("powrprof.dll")] static extern uint PowerGetActualOverlayScheme(out Guid g);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveOverlayScheme(Guid g);
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

        [StructLayout(LayoutKind.Sequential)]
        struct PowerStatus { public byte Ac, Flag, Life, Saver; public int Left, Full; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus s);

        public static readonly Guid SubButtons = new Guid("4f971e89-eebd-4455-a8de-9e59040e7347");
        // The raw value of a power setting on the active plan, or -1.
        public static int Index(bool ac, Guid sub, string setting) { uint? v = ReadIndex(ac, sub, new Guid(setting)); return v.HasValue ? (int)v.Value : -1; }
        public static readonly Guid SubVideo = new Guid("7516b95f-f776-4464-8c53-06167f40cc99");
        static readonly Guid VideoIdle =new Guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");
        static readonly Guid SubSleep = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20"), StandbyIdle = new Guid("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
        static readonly Guid SubEnergy = new Guid("de830923-a562-41af-a086-e3a2c6bad2da"), BattThreshold = new Guid("e69653ca-cf7f-4f05-aa73-cb833fa90ad4");

        // Windows 11 "Power mode" is an overlay on the active plan.
        static readonly Guid[] Overlays =
        {
            new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), // best power efficiency
            Guid.Empty,                                       // balanced
            new Guid("ded574b5-45a0-4f42-8737-46345c09c238")  // best performance
        };
        public static readonly string[] OverlayNames = { "Best power efficiency", "Balanced", "Best performance" };

        public static int PowerMode()
        {
            Guid g;
            if (PowerGetActualOverlayScheme(out g) != 0) return -1;
            for (int i = 0; i < Overlays.Length; i++) if (Overlays[i] == g) return i;
            return g == new Guid("3af9b8d9-7c97-431d-ad78-34a8bfea439f") ? 2 : 1; // max performance counts as performance
        }

        public static bool SetPowerMode(int i) { return i >= 0 && i < Overlays.Length && PowerSetActiveOverlayScheme(Overlays[i]) == 0; }

        static uint? ReadIndex(bool ac, Guid sub, Guid setting)
        {
            IntPtr sp;
            if (PowerGetActiveScheme(IntPtr.Zero, out sp) != 0 || sp == IntPtr.Zero) return null;
            try
            {
                Guid scheme = (Guid)Marshal.PtrToStructure(sp, typeof(Guid));
                uint v;
                uint r = ac ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out v) : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out v);
                return r == 0 ? (uint?)v : null;
            }
            catch { return null; }
            finally { LocalFree(sp); }
        }

        // Minutes (0 = never), or -1 if unreadable.
        public static int ScreenOffMinutes(bool ac) { uint? v = ReadIndex(ac, SubVideo, VideoIdle); return v.HasValue ? (int)(v.Value / 60) : -1; }
        public static int SleepMinutes(bool ac) { uint? v = ReadIndex(ac, SubSleep, StandbyIdle); return v.HasValue ? (int)(v.Value / 60) : -1; }
        public static bool SetScreenOff(bool ac, int min) { return Powercfg("/change monitor-timeout-" + (ac ? "ac " : "dc ") + min); }
        public static bool SetSleep(bool ac, int min) { return Powercfg("/change standby-timeout-" + (ac ? "ac " : "dc ") + min); }

        // Battery Saver's "turn on automatically at" level (percent, 0 = never), or -1 if this PC doesn't expose it.
        public static int BatterySaverLevel() { uint? v = ReadIndex(false, SubEnergy, BattThreshold); return v.HasValue ? (int)v.Value : -1; }

        public static bool SetBatterySaverLevel(int percent)
        {
            return Powercfg("/setdcvalueindex SCHEME_CURRENT SUB_ENERGYSAVER ESBATTTHRESHOLD " + percent) && Powercfg("/setactive SCHEME_CURRENT");
        }

        public static bool BatterySaverOn() { PowerStatus s; return GetSystemPowerStatus(out s) && (s.Saver & 1) != 0; }

        public static bool Powercfg(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("powercfg.exe", args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                    return p.WaitForExit(10000) && p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        // ---- wallpaper ----
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(int action, int param, string value, int flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(int action, int param, StringBuilder value, int flags);

        public static string GetWallpaper()
        {
            var sb = new StringBuilder(520);
            return SystemParametersInfo(0x73, 520, sb, 0) ? sb.ToString() : "";
        }

        public static bool SetWallpaper(string path) { return SystemParametersInfo(0x14, 0, path, 3); } // persisted + broadcast

        public static readonly string[] StyleNames = { "Fill", "Fit", "Stretch", "Tile", "Center", "Span" };
        static readonly string[][] StyleValues = { new[] { "10", "0" }, new[] { "6", "0" }, new[] { "2", "0" }, new[] { "0", "1" }, new[] { "0", "0" }, new[] { "22", "0" } };

        public static int StyleIndex()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                {
                    string s = Convert.ToString(k.GetValue("WallpaperStyle", "10")), t = Convert.ToString(k.GetValue("TileWallpaper", "0"));
                    for (int i = 0; i < StyleValues.Length; i++) if (StyleValues[i][0] == s && StyleValues[i][1] == t) return i;
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return 0;
        }

        public static void WriteStyle(int i)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", true))
            {
                k.SetValue("WallpaperStyle", StyleValues[i][0], RegistryValueKind.String);
                k.SetValue("TileWallpaper", StyleValues[i][1], RegistryValueKind.String);
            }
        }

        public static bool SetStyle(int i)
        {
            try
            {
                WriteStyle(i);
                string cur = GetWallpaper();
                return cur.Length == 0 || SetWallpaper(cur); // re-apply so the new style takes effect
            }
            catch { return false; }
        }
    }

    // The list behind a SetPicker, drawn like a macOS pop-up menu: rounded glass, soft shadow, a check on the current
    // choice, accent highlight. Never takes focus; the settings window forwards arrows, Return and Esc to it.
    sealed class SetPopup : Form
    {
        const int RowH = 28, Pad = 5, Radius = 13, M = 22; // M: transparent margin that holds the shadow

        public static SetPopup Current;
        public readonly Control Owner_;
        readonly string[] options;
        readonly int selected;
        readonly Action<int> picked;
        readonly Rectangle menu; // screen rectangle of the glass itself
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15 };
        readonly Stopwatch clock = Stopwatch.StartNew();
        Surface surface;
        Bitmap backdrop;
        int hover;
        Point lastMouse;
        bool wasDown, closing, shownFully;

        readonly Image[] icons; // optional, one per option (entries may be null)

        public static void Open(Control owner, Rectangle button, string[] options, int selected, Action<int> picked, Image[] icons = null)
        {
            if (Current != null) Current.Close();
            Current = new SetPopup(owner, button, options, selected, picked, icons);
            Current.Show(owner.FindForm()); // owned: always above the settings window
        }

        public static void Dismiss() { if (Current != null) Current.FadeOut(); }

        SetPopup(Control owner, Rectangle button, string[] options, int selected, Action<int> picked, Image[] icons)
        {
            this.icons = icons;
            Owner_ = owner;this.options = options; this.selected = selected; this.picked = picked;
            SetStyle(ControlStyles.Selectable, false);
            hover = selected;
            lastMouse = Cursor.Position;
            int textW = 0;
            foreach (string o in options) textW = Math.Max(textW, SetText.MeasureText(o, Typography.Secondary(), new Size(int.MaxValue, RowH), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width);
            int w = Math.Max(button.Width + 8, textW + 62 + (icons == null ? 0 : 24)), h =options.Length * RowH + 2 * Pad;
            Rectangle area = Screen.FromRectangle(button).WorkingArea;
            // As on macOS, the current choice sits over the button; the list is then kept on screen.
            int x = Math.Max(area.Left + 6, Math.Min(button.Right + 4 - w, area.Right - w - 6));
            int y = button.Top + button.Height / 2 - (Pad + Math.Max(0, selected) * RowH + RowH / 2);
            y = Math.Max(area.Top + 6, Math.Min(y, area.Bottom - h - 6));
            menu = new Rectangle(x, y, w, h);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = Rectangle.Inflate(menu, M, M);
            timer.Tick += (s, e) => Poll();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x8; // layered, tool window, no-activate, topmost (the TopMost property would activate it and close the list)
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // A click must not give the list the focus: that deactivates Settings, which closes the list before the click is
        // finished, so nothing gets picked. (The form is also not selectable, or WinForms focuses it on mouse down.)
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; } // WM_MOUSEACTIVATE: MA_NOACTIVATE
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!LiveBlur.On) try
            {
                // Blurred snapshot of what is behind the list, taken before it becomes visible.
                using (var shot = new Bitmap(menu.Width, menu.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(menu.Location, Point.Empty, menu.Size);
                    backdrop = GlassPanel.BlurBitmap(shot, 16);
                }
            }
            catch { backdrop = null; }
            surface = new Surface(Width, Height);
            Redraw();
            timer.Start();
            StartFader();
        }

        int RowAt(Point screen)
        {
            if (!menu.Contains(screen)) return -1;
            int i = (screen.Y - menu.Top - Pad) / RowH;
            return screen.Y >= menu.Top + Pad && i < options.Length ? i : -1;
        }

        void Poll()
        {
            Point p = Cursor.Position;
            if (p != lastMouse)
            {
                lastMouse = p;
                int i = RowAt(p);
                if (i != hover) { hover = i; Redraw(); }
            }
            bool down = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Win32.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (down && !wasDown && !menu.Contains(p)) FadeOut();
            wasDown = down;
        }

        FrameTimer fader; // fade frames follow the monitor refresh rate; the 15 ms timer only watches the mouse

        void StartFader()
        {
            if (fader == null) { fader = new FrameTimer(this); fader.Tick += (s, e) => FadeFrame(); Disposed += (s, e) => fader.Dispose(); }
            fader.Start();
        }

        void FadeFrame()
        {
            if (IsDisposed || surface == null) return;
            double t = clock.Elapsed.TotalMilliseconds;
            if (closing) { if (t >= 90) { fader.Stop(); Close(); } else surface.Present(Handle, Left, Top, (byte)(255 * (1 - t / 90))); }
            else if (!shownFully) { shownFully = t >= 110; surface.Present(Handle, Left, Top, Opacity255()); } // always ends on a fully opaque frame, however late the tick
            else fader.Stop();
        }

        byte Opacity255() { double k = Math.Min(1, clock.Elapsed.TotalMilliseconds / 110); return (byte)(255 * (1 - Math.Pow(1 - k, 3))); }

        PressFx fx;
        PressFx Fx
        {
            get
            {
                if (fx == null)
                {
                    fx = new PressFx(this, p =>
                    {
                        int i = closing ? -1 : RowAt(PointToScreen(Point.Round(p)));
                        return i < 0 ? (RectangleF?)null : new RectangleF(M + Pad, M + Pad + i * RowH, menu.Width - 2 * Pad, RowH);
                    }, () => { if (!closing) Redraw(); }) { AlwaysHand = true, Radii = r => Radius - Pad };
                    Disposed += (s, e) => fx.Dispose();
                }
                return fx;
            }
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Fx.Move(e.Location); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Fx.Down(e.Location); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Fx.Leave(); }

        void FadeOut() { if (closing) return; closing = true; clock.Restart(); StartFader(); }

        void Pick(int i)
        {
            Close();
            if (i >= 0 && i < options.Length) picked(i);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = RowAt(PointToScreen(e.Location));
            if (!closing && e.Button == MouseButtons.Left && i >= 0) Pick(i);
        }

        // Keyboard while the list is open. Returns true when the key was used.
        public bool Key(Keys k)
        {
            if (closing) return false;
            if (k == Keys.Escape) FadeOut();
            else if (k == Keys.Up || k == Keys.Down)
            {
                int n = options.Length;
                hover = hover < 0 ? (k == Keys.Down ? 0 : n - 1) : Math.Max(0, Math.Min(n - 1, hover + (k == Keys.Down ? 1 : -1)));
                Redraw();
            }
            else if (k == Keys.Enter || k == Keys.Space) { if (hover >= 0) Pick(hover); else FadeOut(); }
            else return false;
            return true;
        }

        void Redraw()
        {
            if (surface == null) return;
            bool dark = SetUi.Dark;
            var glass = new RectangleF(M + 0.5f, M + 0.5f, menu.Width - 1, menu.Height - 1);
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                using (var path = SetUi.Round(glass, Radius))
                {
                    GraphicsState state = g.Save();
                    g.SetClip(path, CombineMode.Exclude);
                    for (int i = 16; i >= 1; i--)
                    {
                        RectangleF s = glass; s.Inflate(i, i); s.Offset(0, 5);
                        using (var sp = SetUi.Round(s, Radius + i))
                        using (var b = new SolidBrush(Color.FromArgb(dark ? 7 : 3, 0, 0, 0))) g.FillPath(b, sp);
                    }
                    g.Restore(state);
                    if (backdrop != null)
                        using (var tex = new TextureBrush(backdrop, WrapMode.TileFlipXY))
                        {
                            tex.TranslateTransform(M, M);
                            g.FillPath(tex, path);
                        }
                    int ta = backdrop != null ? 218 : LiveBlur.On ? 190 : 255;
                    Color tint = dark ? Color.FromArgb(ta, 44, 44, 49) : Color.FromArgb(ta, 250, 250, 252);
                    using (var b = new SolidBrush(tint)) g.FillPath(b, path);
                    using (var p = new Pen(dark ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(38, 0, 0, 0))) g.DrawPath(p, path);
                }
                using (var middle = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                    for (int i = 0; i < options.Length; i++)
                    {
                        var row = new RectangleF(M + Pad, M + Pad + i * RowH, menu.Width - 2 * Pad, RowH);
                        bool hot = i == hover;
                        if (hot)
                            using (var hp = SetUi.Round(row, Radius - Pad))
                            using (var b = new SolidBrush(SetUi.Accent)) g.FillPath(b, hp);
                        Color fg = hot ? Color.White : SetUi.Text;
                        if (i == selected)
                            using (var p = new Pen(fg, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                            {
                                float cx = row.Left + 13, cy = row.Top + row.Height / 2f;
                                g.DrawLines(p, new[] { new PointF(cx - 4.5f, cy + 0.5f), new PointF(cx - 1.5f, cy + 3.5f), new PointF(cx + 4.5f, cy - 4f) });
                            }
                        if (icons != null && icons[i] != null) g.DrawImage(icons[i], row.Left + 24, row.Top + (row.Height - 18) / 2, 18, 18);
                        float lead = icons == null ? 24 : 48;
                        using (var b = new SolidBrush(fg)) g.DrawStringAA(options[i], Typography.Secondary(), b, new RectangleF(row.Left + lead, row.Top, row.Width - lead - 2, row.Height), middle);
                    }
            }
            LiveBlur.Set(this, new GlassShape(new RectangleF(M + 0.5f, M + 0.5f, menu.Width - 1, menu.Height - 1), Radius));
            if (fx != null) fx.Apply(surface, 1, new Rectangle(0, 0, Width, Height));
            surface.Present(Handle, Left, Top, shownFully || closing ? (byte)255 : Opacity255());
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            if (Current == this) Current = null;
            if (Owner_ != null && !Owner_.IsDisposed) Owner_.Invalidate();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); if (surface != null) surface.Dispose(); if (backdrop != null) backdrop.Dispose(); surface = null; backdrop = null; }
            base.Dispose(disposing);
        }
    }

    // macOS pop-up button: a capsule with the current choice and up/down chevrons; opens a SetPopup.
    sealed class SetPicker : Control
    {
        string[] options = new string[0];
        int index;
        bool hover, closedByPress;
        public event Action<int> Changed;

        public SetPicker()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Size = new Size(210, 30);
        }

        public string[] Options { get { return options; } set { options = value ?? new string[0]; Invalidate(); } }
        public int Index { get { return index; } set { index = value; Invalidate(); } }
        public Image[] Icons; // optional, one per option
        Image IconAt { get { return Icons != null && index >= 0 && index < Icons.Length ? Icons[index] : null; } }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }

        // A second press on the button closes its open list instead of reopening it.
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            closedByPress = SetPopup.Current != null && SetPopup.Current.Owner_ == this;
            if (closedByPress) SetPopup.Dismiss();
        }

        Rectangle Capsule()
        {
            string text = index >= 0 && index < options.Length ? options[index] : "";
            int tw = SetText.MeasureText(text, Typography.Secondary(), new Size(int.MaxValue, Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
            int w = Math.Min(Width, Math.Max(64, tw + 46 + (IconAt == null ? 0 : 24)));
            return new Rectangle(Width - w, (Height - 28) / 2, w, 28);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (closedByPress) { closedByPress = false; return; }
            if (!Enabled || options.Length == 0) return;
            SetPopup.Open(this, RectangleToScreen(Capsule()), options, index, n => { if (IsDisposed) return; index = n; Invalidate(); if (Changed != null) Changed(n); }, Icons);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && SetPopup.Current != null && SetPopup.Current.Owner_ == this) SetPopup.Current.Close();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool dark = SetUi.Dark, lit = Enabled && (hover || (SetPopup.Current != null && SetPopup.Current.Owner_ == this));
            Rectangle c = Capsule();
            var r = new RectangleF(c.X + 0.5f, c.Y + 0.5f, c.Width - 1, c.Height - 1);
            using (var path = SetUi.Round(r, r.Height / 2))
            {
                Color fill = dark ? Color.FromArgb(lit ? 40 : 22, 255, 255, 255) : (lit ? Color.FromArgb(238, 238, 242) : Color.White);
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                using (var p = new Pen(dark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(32, 0, 0, 0))) g.DrawPath(p, path);
            }
            string text = index >= 0 && index < options.Length ? options[index] : "";
            Color fg = Enabled ? SetUi.Text : SetUi.Dim;
            int lead = IconAt == null ? 0 : 24;
            if (lead > 0) g.DrawImage(IconAt, c.X + 10, c.Y + (c.Height - 18) / 2, 18, 18);
            SetText.DrawText(g, text, Typography.Secondary(), new Rectangle(c.X + 12 + lead, c.Y, c.Width - 42 - lead, c.Height),fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            float cx = c.Right - 14, cy = c.Y + c.Height / 2f;
            using (var b = new SolidBrush(dark ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0))) g.FillEllipse(b, cx - 10, cy - 10, 20, 20);
            using (var pen = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(pen, new[] { new PointF(cx - 3.2f, cy - 2), new PointF(cx, cy - 5.2f), new PointF(cx + 3.2f, cy - 2) });
                g.DrawLines(pen, new[] { new PointF(cx - 3.2f, cy + 2), new PointF(cx, cy + 5.2f), new PointF(cx + 3.2f, cy + 2) });
            }
        }
    }

    interface IFlowGrid { int HeightFor(int width); }

    // Wallpaper thumbnails with a name under each; the picked one gets an accent ring.
    sealed class SetWallGrid : Control, IFlowGrid
    {
        public sealed class Cell { public string Title; public Bitmap Thumb; public int Badge = WallBadge.None; }
        const int TW = 164, TH = 103, Gap = 14, LabelH = 22;
        public readonly List<Cell> Cells = new List<Cell>();
        public int Selected = -1;
        public event Action<int> Picked;
        public event Action<int, Point> Asked; // right-click: the tile and where, in screen pixels
        int hover = -1;

        public SetWallGrid()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        int PerRow(int width) { return Math.Max(1, (width + Gap) / (TW + Gap)); }

        public int HeightFor(int width)
        {
            int per = PerRow(width), rows = Math.Max(1, (Cells.Count + per - 1) / per);
            return rows * (TH + LabelH + Gap) - Gap + 8;
        }

        Rectangle Rect(int i)
        {
            int per = PerRow(Width);
            return new Rectangle(4 + (i % per) * (TW + Gap), 4 + (i / per) * (TH + LabelH + Gap), TW, TH);
        }

        int IndexAt(Point p) { for (int i = 0; i < Cells.Count; i++) if (Rect(i).Contains(p)) return i; return -1; }

        // Each tile (picture, rounded corners, badge) is scaled once and then only copied: scaling fifty pictures on
        // every repaint made the page stutter. The copy is replaced when the badge changes.
        sealed class Art { public int Badge; public Bitmap Picture; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Art> arts = new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Art>();
        static Bitmap TileArt(Bitmap thumb, int badge)
        {
            Art art = arts.GetValue(thumb, k => new Art());
            if (art.Picture != null && art.Badge == badge) return art.Picture;
            var done = new Bitmap(TW, TH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var flat = new Bitmap(TW, TH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                var all = new Rectangle(0, 0, TW, TH);
                using (var g = Graphics.FromImage(flat))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(thumb, all);
                    if (badge != WallBadge.None) WallBadge.Draw(g, all, badge);
                }
                using (var g = Graphics.FromImage(done))
                using (var brush = new TextureBrush(flat))
                using (var path = SetUi.Round(new RectangleF(0, 0, TW, TH), 9))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPath(brush, path);
                }
            }
            if (art.Picture != null) art.Picture.Dispose();
            art.Picture = done; art.Badge = badge;
            return done;
        }

        void InvalidateTile(int i) { if (i >= 0) { Rectangle r = Rect(i); r.Inflate(5, 5); Invalidate(r); } }
        void Hover(int i) { if (i == hover) return; InvalidateTile(hover); hover = i; InvalidateTile(hover); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Hover(IndexAt(e.Location)); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hover(-1); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int i = IndexAt(e.Location);
            if (i < 0) return;
            if (e.Button == MouseButtons.Left && Picked != null) Picked(i);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = IndexAt(e.Location);
            if (i >= 0 && e.Button == MouseButtons.Right && Asked != null) Asked(i, PointToScreen(e.Location));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            for (int i = 0; i < Cells.Count; i++)
            {
                Rectangle r = Rect(i);
                if (!e.ClipRectangle.IntersectsWith(new Rectangle(r.X - 4, r.Y - 4, r.Width + 8, r.Height + LabelH + 8))) continue;
                if (Cells[i].Thumb != null) g.DrawImageUnscaled(TileArt(Cells[i].Thumb, Cells[i].Badge), r.X, r.Y);
                if (i == Selected)
                    using (var p = new Pen(SetUi.Accent, 3f))
                    using (var ring = SetUi.Round(new RectangleF(r.X - 2, r.Y - 2, r.Width + 4, r.Height + 4), 11)) g.DrawPath(p, ring);
                else
                    using (var p = new Pen(i == hover ? SetUi.Dim : SetUi.CardLine, 1f))
                    using (var path = SetUi.Round(new RectangleF(r.X, r.Y, r.Width, r.Height), 9)) g.DrawPath(p, path);
                SetText.DrawText(g, Cells[i].Title, Typography.Caption(), new Rectangle(r.X, r.Bottom + 3, r.Width, LabelH - 3), i == Selected ? SetUi.Text : SetUi.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
    }

    sealed partial class SetSide : Control
    {
        public sealed class Item
        {
            public string Key, Name, Glyph;
            public Color Color;
            public int Kind; // 0 page, 1 separator, 2 profile, 3 section label
        }

        public readonly List<Item> All = new List<Item>();
        List<Item> shown = new List<Item>();
        public string Selected;
        int hover = -1, off;
        public event Action<string> Picked;
        string iconFont;
        struct InkFit { public float Size; public Point Off; }
        static readonly Dictionary<string, InkFit> inkFits = new Dictionary<string, InkFit>();

        // Icon glyphs differ in drawn size and sit off the font's line box. Scale each so its visible pixels span ~13px
        // of the 24px plate, and shift it so those pixels are centred.
        static InkFit FitGlyph(string glyph, string fontName)
        {
            InkFit fit;
            if (inkFits.TryGetValue(glyph, out fit)) return fit;
            fit = new InkFit { Size = 9f };
            try
            {
                float size = 9f;
                for (int pass = 0; pass < 2; pass++)
                {
                    using (var font = new Font(Typography.SystemFamily(fontName), size))
                    using (var bmp = new Bitmap(40, 40))
                    {
                        using (Graphics bg = Graphics.FromImage(bmp))
                        {
                            bg.Clear(Color.Black);
                            TextRenderer.DrawText(bg, glyph, font, new Rectangle(0, 0, 40, 40), Color.White, Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                        }
                        int minX = 40, minY = 40, maxX = -1, maxY = -1;
                        for (int y = 0; y < 40; y++)
                            for (int x = 0; x < 40; x++)
                                if (bmp.GetPixel(x, y).R > 90)
                                {
                                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                                }
                        if (maxX < 0) break;
                        int dim = Math.Max(maxX - minX + 1, maxY - minY + 1);
                        if (pass == 0) { size = Math.Max(7f, Math.Min(13f, size * 13f / dim)); continue; }
                        fit.Size = size;
                        fit.Off = new Point((int)Math.Round(20.0 - (minX + maxX + 1) / 2.0), (int)Math.Round(20.0 - (minY + maxY + 1) / 2.0));
                    }
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            inkFits[glyph] = fit;
            return fit;
        }

        public SetSide()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = SetUi.Side;
            iconFont = SetUi.IconFont;
            bar = new OverlayScrollbar(Total, () => Height, () => off, (to, glide) =>
            {
                int n = (int)Math.Round(Math.Max(0, Math.Min(Math.Max(0, Total() - Height), to)));
                if (glide) { GlideTo(n); return; }
                Halt(off);
                ShowOffset(n);
            });
            Controls.Add(bar);
        }

        readonly OverlayScrollbar bar;
        void ShowOffset(int n) { if (n != off) { off = n; scrollInval = true; Invalidate(); scrollInval = false; Update(); bar.Poke(); } }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (bar == null) return;
            bar.SetBounds(Width - 13, 0, 12, Height);
            int max = Math.Max(0, Total() - Height); // a taller window must not leave blank space under the last item
            if (Moving || off > max) { Halt(Math.Max(0, Math.Min(off, max))); Invalidate(); }
            bar.Sync();
        }

        // keys == null shows everything; otherwise only those pages, each under its section label.
        public void Filter(ICollection<string> keys)
        {
            if (keys != null && !filtered) unfilteredOff = off;
            int to = keys != null ? 0 : filtered ? unfilteredOff : off;
            filtered = keys != null;
            if (keys == null) shown = new List<Item>(All);
            else
            {
                shown = new List<Item>();
                Item label = null;
                foreach (Item i in All)
                {
                    if (i.Kind == 3) label = i;
                    else if (i.Kind == 0 && keys.Contains(i.Key))
                    {
                        if (label != null) { shown.Add(label); label = null; }
                        shown.Add(i);
                    }
                }
            }
            Halt(Math.Max(0, Math.Min(Math.Max(0, Total() - Height), to)));
            Invalidate();
            bar.Reset();
        }

        bool filtered; int unfilteredOff;

        // Moves the list only as far as needed to show a page's row.
        public void Reveal(string key)
        {
            int top = 0;
            foreach (Item i in shown)
            {
                int h = HeightOf(i);
                if (i.Key == key && Height > h)
                {
                    int n = top < off ? top : Math.Max(off, top + h - Height);
                    if (n == off) return;
                    Halt(n);
                    Invalidate(); bar.Poke();
                    return;
                }
                top += h;
            }
        }

        static int HeightOf(Item i)
        {
            switch (i.Kind) { case 0: return 34; case 1: return 22; case 2: return 64; default: return 32; }
        }

        int Total() { int t = 0; foreach (Item i in shown) t += HeightOf(i); return t + 8; }
        public static bool BenchOn; public static readonly List<double> BGap = new List<double>(), BPaint = new List<double>();
        public int BenchTotal { get { return Total(); } }

        int IndexAt(int y)
        {
            y += off;
            int top = 0;
            for (int i = 0; i < shown.Count; i++)
            {
                int h = HeightOf(shown[i]);
                if (y >= top && y < top + h) return i;
                top += h;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Moving) return; // a hover change redraws the whole list: not in the middle of a scroll
            int i = IndexAt(e.Y);
            bool hand = i >= 0 && (shown[i].Kind == 0 || shown[i].Kind == 2);
            if (i >= 0 && shown[i].Kind != 0) i = -1;
            Cursor = hand ? Cursors.Hand : Cursors.Default;
            if (i != hover) { hover = i; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != -1) { hover = -1; Invalidate(); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (Moving) { Halt(Math.Max(0, Math.Min(Math.Max(0, Total() - Height), off))); bar.Sync(); } // a click stops the glide
            int i = IndexAt(e.Y);
            if (i >= 0 && shown[i].Kind == 2) { Selected = "profile"; Invalidate(); if (Picked != null) Picked(Selected); return; }
            if (i < 0 || shown[i].Kind != 0) return;
            Selected = shown[i].Key;
            Invalidate();
            if (Picked != null) Picked(Selected);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var psw = System.Diagnostics.Stopwatch.StartNew();
            int w = Math.Max(1, Width), h = Math.Max(1, Total());
            if (Moving)
            {
                lock (motion)
                {
                    if (cacheDirty) TakeFilm(); // something on the list changed while it moves
                    IntPtr dc = e.Graphics.GetHdc();
                    try { Blit(dc); } finally { e.Graphics.ReleaseHdc(dc); }
                }
                return;
            }
            EnsureCache(w, h);
            e.Graphics.Clear(SetUi.Side);
            e.Graphics.DrawImageUnscaled(cache, 0, -off);
            PaintSelection(e.Graphics);
            if (BenchOn) BPaint.Add(psw.Elapsed.TotalMilliseconds);
        }

        void EnsureCache(int w, int h)
        {
            if (cache != null && !cacheDirty && cache.Width == w && cache.Height == h) return;
            if (cache != null && (cache.Width != w || cache.Height != h)) { cache.Dispose(); cache = null; }
            if (cache == null) cache = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (Graphics cg = Graphics.FromImage(cache)) PaintList(cg);
            cacheDirty = false;
        }

        // The whole list is drawn once into a bitmap and only re-drawn when something changes (hover, selection, filter,
        // theme); scrolling just blits it, so a frame costs well under one refresh interval.
        Bitmap cache; bool cacheDirty = true, scrollInval;
        protected override void OnInvalidated(InvalidateEventArgs e) { if (!scrollInval) cacheDirty = true; base.OnInvalidated(e); }
        protected override void Dispose(bool disposing) { if (disposing) { lock (motion) { if (vsync != null) { vsync.Dispose(); vsync = null; } FreeFilm(); } } if (disposing && cache != null) { cache.Dispose(); cache = null; } base.Dispose(disposing); }

        // The blue selection is painted over the cached list, so choosing a row doesn't redraw the list.
        // It appears on the new row at once, as in System Settings: no travel between rows.
        void PaintSelection(Graphics g)
        {
            int y = -off;
            foreach (Item i in shown)
            {
                int h = HeightOf(i);
                if (i.Kind == 0 && i.Key == Selected)
                {
                    // Pill and text are drawn on a real GDI surface: ClearType drawn straight into a bitmap blends
                    // against near-black and leaves a dark stroke around the white letters on blue.
                    using (var buffer = BufferedGraphicsManager.Current.Allocate(g, new Rectangle(0, y, Width, h)))
                    {
                        Graphics b2 = buffer.Graphics;
                        using (var back = new SolidBrush(SetUi.Side)) b2.FillRectangle(back, 0, y, Width, h);
                        b2.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var path = SetUi.Round(new RectangleF(10, y + 1, Width - 20, 32), 8))
                        using (var b = new SolidBrush(Color.FromArgb(59, 130, 246))) b2.FillPath(b, path);
                        PaintRow(b2, i, y, h, true);
                        buffer.Render(g);
                    }
                    return;
                }
                y += h;
            }
        }

        void PaintList(Graphics g)
        {
            g.Clear(SetUi.Side);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            const TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.Left;
            int y = 0;
            for (int idx = 0; idx < shown.Count; idx++)
            {
                Item it = shown[idx];
                int h = HeightOf(it);
                if (it.Kind == 1)
                {
                    using (var p = new Pen(SetUi.SepLine)) g.DrawLine(p, 16, y + h / 2, Width - 16, y + h / 2);
                }
                else if (it.Kind == 3)
                {
                    SetText.DrawText(g, it.Name, Typography.Label(), new Rectangle(18, y, Width - 24, h), SetUi.Dim, (f & ~TextFormatFlags.VerticalCenter) | TextFormatFlags.Bottom);
                }
                else if (it.Kind == 2)
                {
                    Avatars.Draw(g, new Rectangle(14, y + 12, 42, 42));
                    SetText.DrawText(g, it.Name, Typography.Heading(), new Rectangle(68, y + 14, Width - 74, 22), SetUi.Text, f);
                    SetText.DrawText(g, it.Key, Typography.Caption(), new Rectangle(68, y + 35, Width - 74, 22), SetUi.Dim, f);
                }
                else
                {
                    if (idx == hover && it.Key != Selected)
                        using (var path = SetUi.Round(new RectangleF(10, y + 1, Width - 20, h - 2), 7))
                        using (var b = new SolidBrush(SetUi.HoverFill))
                            g.FillPath(b, path);
                    PaintRow(g, it, y, h, false); // the selection pill is painted over this
                }
                y += h;
            }
        }

        void PaintRow(Graphics g, Item it, int y, int h, bool sel)
        {
            const TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.Left;
            var icon = new RectangleF(17, y + (h - 22) / 2f, 22, 22);
            bool drawnIcon = SideIcons.Draw(g, it.Key, icon, it.Glyph, iconFont);
            if (!drawnIcon)
            using (var path = SetUi.Round(icon, 6.5f))
            using (var b = new SolidBrush(SetUi.Tile(it.Color))) g.FillPath(b, path);
            if (drawnIcon) { }
            else if (iconFont != null && it.Glyph.Length == 1 && it.Glyph[0] >= 0xE000)
            {
                InkFit fit = FitGlyph(it.Glyph, iconFont);
                using (var font = new Font(iconFont, fit.Size))
                {
                    Rectangle gr = Rectangle.Round(icon);
                    gr.Offset(fit.Off.X, fit.Off.Y);
                    SetText.DrawText(g, it.Glyph, font, gr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }
            else
            {
                string letter = it.Name.Substring(0, 1);
                SetText.DrawText(g, letter, Typography.Text(8.5f, Weight.Semibold), Rectangle.Round(icon), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            SetText.DrawText(g, it.Name, Typography.Text(10.5f, Weight.Medium), new Rectangle(47, y, Width - 57, h), sel ? Color.White : SetUi.Text, f);
        }
    }

    // ---------- the window ----------

    // Panel that composes its children off-screen and presents them once, so moving it while scrolling doesn't flicker.
    sealed class SmoothPanel : Panel
    {
        public SmoothPanel() { DoubleBuffered = true; SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); }
    }

    sealed partial class SettingsForm : Form, IMessageFilter
    {
        const int W = 960, H = 680, SideW = 300, TopH = 60, Margin = 30, Grip = 0;
        const int PillY = 17, PillH = 28, SideTop = PillY + PillH + 10; // search bar shares the back/forward pill's row

        static SettingsForm instance;

        // The first open used to pay for compiling the window's code and loading its fonts and icons. Do that once, shortly after
        // the dock starts: build a window, paint it into a bitmap and drop it. It is never shown.
        public static void PrewarmSoon(int ms)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (s, e) => { t.Dispose(); Prewarm(); };
            t.Start();
        }

        static void Prewarm()
        {
            if (instance != null && !instance.IsDisposed) return;
            WarmInBackground(); // compile the page code and load the wallpaper previews meanwhile
            try
            {
                var sw = Stopwatch.StartNew();
                using (var f = new SettingsForm())
                {
                    try { using (var b = new Bitmap(f.Width, f.Height)) f.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height)); }
                    finally { Application.RemoveMessageFilter(f); f.captureTimer.Dispose(); }
                }
                Program.Slow("Settings prewarm", sw);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void ShowSettings(string page = null)
        {
            try { ShowSettingsCore(page); }
            catch (Exception ex)
            {
                Program.Log("ShowSettings failed: " + ex);
                try { if (instance != null && !instance.IsDisposed) instance.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                instance = null;
                try { MacBox.Show("MacDock Settings could not open: " + ex.Message + "\r\nDetails are in dock.log. The dock keeps running.", "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        public static void CloseForTest() { try { if (instance != null && !instance.IsDisposed) instance.Close(); } catch (Exception ex) { Program.Log(ex); } }

        static void ShowSettingsCore(string page)
        {
            Program.Log("SET new"); Program.Mark = "SET new"; if (instance == null || instance.IsDisposed) instance = new SettingsForm(); Program.Log("SET ctor done");
            if (page != null) instance.GoTo(page, true);
            if (instance.Visible) { instance.Unminimize(); instance.Activate(); return; }
            // Build everything off-screen at opacity 0, let it paint fully, then fade in.
            instance.Opacity = 0;
            instance.fade = 0;
            instance.StartPosition = FormStartPosition.Manual;
            Rectangle av = instance.Avail(Screen.FromPoint(Cursor.Position));
            instance.Bounds = new Rectangle(av.Left + (av.Width - instance.Width) / 2, av.Top, instance.Width, av.Height + instance.FrameBorder());
            Program.Log("SET bounds"); instance.CreateControl(); Program.Log("SET created");
            instance.PerformLayout(); Program.Log("SET layout");
            instance.Show(); Program.Log("SET shown");
            instance.WindowState = FormWindowState.Normal;
            instance.Activate();
            instance.Update();
            var f = instance;
            Point home = f.Location;
            var sw = Stopwatch.StartNew();
            var t = new FrameTimer(f);
            t.Tick += (s, e) =>
            {
                if (f.IsDisposed || f.WindowState != FormWindowState.Normal) { t.Dispose(); if (!f.IsDisposed) f.SetFade(1); return; }
                double k = Math.Min(1.0, sw.ElapsedMilliseconds / 180.0), ease = 1 - Math.Pow(1 - k, 3);
                f.SetFade(ease);
                f.Location = new Point(home.X, home.Y + (int)Math.Round(10 * (1 - ease)));
                if (k >= 1.0) t.Dispose();
            };
            f.Location = new Point(home.X, home.Y + 10);
            t.Start();
        }

        bool fadingOut, fadedOut;

        // Fade out (~160ms) before really closing; timer is disposed afterwards.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!fadedOut && Visible && WindowState == FormWindowState.Normal && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (fadingOut) return;
                fadingOut = true;
                double start = fade;
                var sw = Stopwatch.StartNew();
                var t = new FrameTimer(this);
                t.Tick += (s, ev) =>
                {
                    double k = Math.Min(1.0, sw.ElapsedMilliseconds / 160.0);
                    if (IsDisposed) { t.Dispose(); return; }
                    SetFade(start * (1 - k));
                    if (k >= 1.0) { t.Dispose(); fadedOut = true; Close(); }
                };
                t.Start();
                return;
            }
            base.OnFormClosing(e);
        }

        readonly SetSide side = new SetSide();
        readonly Panel viewport = new SmoothPanel();
        Panel body = new SmoothPanel(), shownBody; // body: page being built or shown; shownBody: the one on screen
        readonly TextBox search = new TextBox();
        readonly Panel searchHost = new Panel();
        Label searchHint;
        readonly List<Control> flow = new List<Control>();
        readonly List<string> history = new List<string>();
        int historyAt = -1;
        int scroll;
        string current = "general";
        bool searchPlaceholder = true;

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        static readonly string[][] SystemPages =
        {
            // key, title, glyph, then label|uri pairs
            new[] { "sys-network", "Network & Bluetooth", "", "Wi-Fi|ms-settings:network-wifi", "Ethernet|ms-settings:network-ethernet", "VPN|ms-settings:network-vpn", "Bluetooth & devices|ms-settings:bluetooth", "Printers & scanners|ms-settings:printers", "Mouse|ms-settings:mousetouchpad", "Touchpad|ms-settings:devices-touchpad", "Typing|ms-settings:typing" },
            new[] { "sys-devices", "Devices", "", "Bluetooth & devices|ms-settings:bluetooth", "AutoPlay|ms-settings:autoplay" },
            new[] { "sys-notif", "Notifications & Focus", "", "Notifications|ms-settings:notifications", "Focus|ms-settings:quiethours" },
            new[] { "sys-display", "Display & Sound", "", "Display|ms-settings:display", "Night light|ms-settings:nightlight", "Sound|ms-settings:sound", "Multitasking|ms-settings:multitasking" },
            new[] { "sys-personal", "Personalization", "", "Background|ms-settings:personalization-background", "Colors|ms-settings:colors", "Themes|ms-settings:themes", "Lock screen|ms-settings:lockscreen", "Taskbar|ms-settings:taskbar" },
            new[] { "sys-access", "Accessibility", "", "Accessibility|ms-settings:easeofaccess" },
            new[] { "sys-privacy", "Privacy & Security", "", "Privacy & security|ms-settings:privacy", "Windows Security|windowsdefender:", "Location|ms-settings:privacy-location", "Camera|ms-settings:privacy-webcam", "Microphone|ms-settings:privacy-microphone" },
            new[] { "sys-power", "Power & Battery", "", "Battery|ms-settings:batterysaver", "Power & sleep|ms-settings:powersleep", "Storage|ms-settings:storagesense" },
            new[] { "sys-system", "Storage & System", "", "Storage|ms-settings:storagesense", "Multitasking|ms-settings:multitasking", "About|ms-settings:about" },
            new[] { "sys-input", "Keyboard, Mouse & Touchpad", "", "Typing|ms-settings:typing", "Mouse|ms-settings:mousetouchpad", "Touchpad|ms-settings:devices-touchpad" },
            new[] { "sys-apps", "Apps", "", "Installed apps|ms-settings:appsfeatures", "Default apps|ms-settings:defaultapps", "Startup apps|ms-settings:startupapps" },
            new[] { "sys-accounts", "Accounts", "", "Your info|ms-settings:yourinfo", "Sign-in options|ms-settings:signinoptions", "Email & accounts|ms-settings:emailandaccounts" },
            new[] { "sys-time", "Time & Language", "", "Date & time|ms-settings:dateandtime", "Language & region|ms-settings:regionlanguage" },
            new[] { "sys-update", "Windows Update", "", "Windows Update|ms-settings:windowsupdate", "Recovery|ms-settings:recovery" }
        };

        public SettingsForm()
        {
            Program.Mark = "SET apply-theme"; SetUi.Apply(SetUi.WantDark()); Program.Mark = "SET form-props";
            Text = "MacDock Settings";
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true; MinimizeBox = true;
            try { Icon = DockForm.LogoIcon(); ShowIcon = true; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            TopMost = false; // behave like a normal window: goes behind other apps when they are clicked
            KeyPreview = true;
            DoubleBuffered = true;
            BackColor = SetUi.Content;
            int h = Math.Min(H, Screen.PrimaryScreen.WorkingArea.Height - 40);
            ClientSize = new Size(W, h);
            MinimumSize = new Size(720, 480);

            // Sidebar
            side.SetBounds(Grip, SideTop, SideW - Grip, h - SideTop - Grip);
            side.Picked += key => GoTo(key, true);
            Action repaintAvatar = () => OnUi(() => { foreach (var it in side.All) if (it.Kind == 2) { it.Name = ProfileName.Current(); it.Glyph = Avatars.Initial(); } side.Invalidate(); if (current == "profile") body.Invalidate(true); });
            Avatars.Changed += repaintAvatar; Disposed += (ds, de) => Avatars.Changed -= repaintAvatar;
            Program.Mark = "SET sidebar-items"; AddSidebarItems(); Program.Mark = "SET sidebar-added";
            Controls.Add(side);

            // Same width as the sidebar selection; magnifier on the icon column, text on the row-label column.
            searchHost.SetBounds(10, PillY, SideW - 20, PillH);
            searchHost.BackColor = SetUi.Side;
            searchHost.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = SetUi.Round(new RectangleF(0.5f, 0.5f, searchHost.Width - 1, searchHost.Height - 1), (searchHost.Height - 1) / 2f))
                {
                    using (var b = new SolidBrush(SetUi.SearchFill)) e.Graphics.FillPath(b, path);
                    using (var p = new Pen(SetUi.SearchLine)) e.Graphics.DrawPath(p, path);
                }
                using (var p = new Pen(SetUi.Dim, 1.6f))
                {
                    p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    e.Graphics.DrawEllipse(p, 12.5f, 8, 9, 9); e.Graphics.DrawLine(p, 20.5f, 16, 24, 19.5f); // magnifier
                    if (Query.Length > 0) // clear: a filled circle with the x cut out
                    {
                        float x = searchHost.Width - 16, y = searchHost.Height / 2f;
                        using (var b = new SolidBrush(SetUi.Dim)) e.Graphics.FillEllipse(b, x - 7.5f, y - 7.5f, 15, 15);
                        using (var cut = new Pen(SetUi.SearchFill, 1.5f))
                        {
                            cut.StartCap = LineCap.Round; cut.EndCap = LineCap.Round;
                            e.Graphics.DrawLine(cut, x - 2.8f, y - 2.8f, x + 2.8f, y + 2.8f);
                            e.Graphics.DrawLine(cut, x + 2.8f, y - 2.8f, x - 2.8f, y + 2.8f);
                        }
                    }
                }
            };
            searchHost.MouseDown += (s, e) =>
            {
                if (Query.Length > 0 && e.X >= searchHost.Width - 32) { search.Text = ""; search.Select(0, 0); } // Select moves the caret back
                search.Focus();
            };
            search.BorderStyle = BorderStyle.None;
            search.BackColor = SetUi.SearchFill;
            search.ForeColor = SetUi.Dim;
            Program.Mark = "SET search-font"; search.Font = Typography.Body(); Program.Mark = "SET search-done";
            search.Text = "Search";
            search.SetBounds(36, 0, searchHost.Width - 66, search.Height);
            search.Top = (searchHost.Height - search.Height) / 2 + 1;
            search.GotFocus += (s, e) => { if (searchPlaceholder) { search.Text = ""; search.ForeColor = SetUi.Text; searchPlaceholder = false; } };
            search.LostFocus += (s, e) => { if (search.Text.Length == 0) FlushSearch(); if (search.Text.Length == 0) { searchPlaceholder = true; search.Text = "Search"; search.ForeColor = SetUi.Dim; } };
            // Results rebuild once typing pauses for a moment (a timer message waits behind queued keystrokes), not per key.
            searchTimer.Tick += (s, e) => FlushSearch();
            search.TextChanged += (s, e) => { if (!searchPlaceholder && !resettingSearch) { searchHost.Invalidate(); searchTimer.Stop(); searchTimer.Start(); } };
            Disposed += (s, e) => searchTimer.Dispose();
            searchHost.Controls.Add(search);
            SearchCaret.Attach(search);
            // The placeholder stays while the focused field is empty, as in System Settings.
            searchHint = new Label { Text = "Search", AutoSize = false, Font = search.Font, ForeColor = SetUi.Dim, BackColor = SetUi.SearchFill, UseMnemonic = false, Visible = false, Cursor = Cursors.IBeam };
            searchHint.MouseDown += (s, e) => search.Focus();
            searchHint.SetBounds(-2, -1, search.Width + 2, search.Height + 1); // a Label insets its text more than the field does
            search.Controls.Add(searchHint);
            EventHandler hint = (s, e) => searchHint.Visible = search.Focused && search.TextLength == 0;
            search.GotFocus += hint; search.LostFocus += hint; search.TextChanged += hint;
            Controls.Add(searchHost);

            // Content
            viewport.SetBounds(SideW + 1, TopH, W - SideW - 1 - Grip, h - TopH - Grip); // leaves the divider column uncovered
            viewport.BackColor = SetUi.Content;
            contentBar = new OverlayScrollbar(() => body.Height, () => viewport.Height, () => scroll, ScrollFromBar);
            viewport.Controls.Add(contentBar);
            viewport.Resize += (s, e) => { contentBar.SetBounds(viewport.Width - 13, 0, 13, viewport.Height); Relayout(); };
            Controls.Add(viewport);

            history.Add("general");
            historyAt = 0;
            side.Selected = "general";
            Program.Log("SET ctor-build"); BuildPage("general"); Program.Log("SET ctor-built");

            captureTimer.Tick += (s, e) => CancelCapture();
            Application.AddMessageFilter(this);
            FormClosed += (s, e) => { CancelCapture(); Application.RemoveMessageFilter(this); };
        }

        void AddSidebarItems()
        {
            Action<string, string, string, Color> page = (key, name, glyph, color) =>
                side.All.Add(new SetSide.Item { Kind = 0, Key = key, Name = name, Glyph = glyph, Color = color });

            side.All.Add(new SetSide.Item { Kind = 2, Name = ProfileName.Current(), Key = "Launcher settings", Glyph = Avatars.Initial() });
            Action<string> section = name => side.All.Add(new SetSide.Item { Kind = 3, Name = name });
            section("MacDock");
            page("general", "General", "", Color.FromArgb(142, 142, 147));
            page("appearance", "Appearance", "", Color.FromArgb(99, 99, 106));
            page("icons", "Icons", "", Color.FromArgb(255, 149, 0));
            section("Desktop & Dock");
            page("dock", "Dock", "", Color.FromArgb(90, 90, 96));
            page("windows", "Windows & Previews", "\uE737", Color.FromArgb(10, 132, 255));
            page("launchpad", "Launchpad", "", Color.FromArgb(94, 92, 230));
            page("widgets", "Widgets", "\uE8A1", Color.FromArgb(48, 209, 88));
            section("Wallpaper & Screensaver");
            page("wallpaper", "Wallpaper", "\uEB9F", Color.FromArgb(255, 95, 150));
            page("screensaver", "Screensaver", "\uE7F4", Color.FromArgb(94, 92, 230));
            section("Menu Bar & Island");
            page("menubar", "Menu Bar", "", Color.FromArgb(120, 120, 128));
            page("controlcenter", "Control Center", "\uE9E9", Color.FromArgb(120, 120, 128));
            page("island", "Dynamic Island", "\uEA8F", Color.FromArgb(90, 90, 96));
            page("island-nowplaying", "Now Playing", "", Color.FromArgb(255, 45, 85));
            page("island-siri", "Siri","", Color.FromArgb(94, 92, 230));
            page("phone", "Phone notifications", "E8EA", Color.FromArgb(48, 209, 88));
            section("Tools");
            page("capture", "Screenshots & Recording", "\uE722", Color.FromArgb(10, 132, 255));
            page("dictation", "Dictation", "\uE720", Color.FromArgb(10, 132, 255));
            page("shortcuts", "Shortcuts & Gestures", "\uE765", Color.FromArgb(99, 99, 106));
            section("MacDock App");
            page("advanced", "Advanced", "\uE90F", Color.FromArgb(142, 142, 147));
            page("about", "About MacDock", "\uE946", Color.FromArgb(10, 132, 255));
            side.All.Add(new SetSide.Item { Kind = 1 });
            side.All.Add(new SetSide.Item { Kind = 3, Name = "System" });
            Color[] colors = { Color.FromArgb(10, 132, 255), Color.FromArgb(10, 132, 255), Color.FromArgb(48, 209, 88), Color.FromArgb(0, 122, 255), Color.FromArgb(255, 69, 58), Color.FromArgb(142, 142, 147), Color.FromArgb(10, 132, 255), Color.FromArgb(142, 142, 147), Color.FromArgb(255, 159, 10), Color.FromArgb(142, 142, 147) };
            for (int i = 0; i < SystemPages.Length; i++)
                page(SystemPages[i][0], SystemPages[i][1], SystemPages[i][2], colors[i % colors.Length]);
            page("sys-files", "File Explorer", "", Color.FromArgb(10, 132, 255));
            page("sys-about", "About This PC", "", Color.FromArgb(142, 142, 147));
            side.Filter(null);
        }

        // ----- navigation -----

        public void GoTo(string key, bool record)
        {
            searchTimer.Stop(); // a still-pending search must not replace the page being opened
            if (key != "search") ResetSearch();
            if (record)
            {
                while (history.Count > historyAt + 1) history.RemoveAt(history.Count - 1);
                if (history[historyAt] != key) { history.Add(key); historyAt = history.Count - 1; }
            }
            side.Selected = ParentOf(key);
            side.Reveal(side.Selected);
            side.Invalidate();
            Bitmap from = null;
            bool fade = IsHandleCreated && Visible && viewport.Width > 0 && viewport.Height > 0 && key != current;
            var switching = Stopwatch.StartNew();
            if (fade)
            {
                from = ViewportImage();
                fade = from != null;
            }
            long tFrom = switching.ElapsedMilliseconds;
            HideFade();
            // The old page stays on screen as a cover while the new one is built and drawn beneath it, then fades away.
            if (fade) { fade = Cover(from); if (fade) SendMessage(viewport.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero); } // WM_SETREDRAW off: build without flicker
            if (record || !pageScroll.TryGetValue(key, out returnTo)) returnTo = 0;
            // Back / forward and sub-pages push like System Settings; choosing another category only cross-fades.
            int enter = navDir != 0 ? navDir : ParentOf(current) != ParentOf(key) ? 0 : Depth(key) > Depth(current) ? 1 : Depth(key) < Depth(current) ? -1 : 0;
            navDir = 0;
            string titleBefore = fade ? ShownTitle() : null;
            BuildPage(key);
            long tBuilt = switching.ElapsedMilliseconds;
            if (fade)
            {
                SendMessage(viewport.Handle, 0x000B, (IntPtr)1, IntPtr.Zero);
                PaintNow(); // the new page paints now, under the cover
                Invalidate(new Rectangle(SideW, 0, Width - SideW, TopH)); Update(); // the title changes in the same instant
                HideFade(); // swap at once, as System Settings does: any cross-fade showed both pages' text on top of each other
            }
            else { if (from != null) from.Dispose(); viewport.Invalidate(true); }
            long tPainted = switching.ElapsedMilliseconds;
                        if (fade) Program.Log("SET switch " + key + " ready in " + switching.ElapsedMilliseconds + " ms (old page picture " + tFrom + ", build " + (tBuilt - tFrom) + ", paint " + (tPainted - tBuilt) + ")");
            Invalidate(new Rectangle(SideW, 0, Width - SideW, TopH));
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr region, uint flags);
        // Paints the page and every control on it before returning: Update() paints only the viewport, leaving blank rows that fill in late.
        void PaintNow() { if (viewport.IsHandleCreated) RedrawWindow(viewport.Handle, IntPtr.Zero, IntPtr.Zero, 0x185); } // invalidate, erase, all children, now
        // Cross-fade between pages: the old page, as a picture in a layered window over the viewport, fades (and, for back / forward
        // and sub-pages, moves a little) while the live new page shows through.
        SetCover fadeCover;
        Bitmap coverPicture;
        FrameTimer fadeTimer;

        int fadeDir, navDir; Stopwatch fadeClock; string titleWas; float titleOld, titleNew;
        const double FadeMs = 100, PushMs = 200; // short, as in System Settings
        const float PushOld = 24; // how far the leaving page travels

        string ShownTitle() { return current == "search" ? "Search results" : TitleOf(current); }

        bool Cover(Bitmap from)
        {
            try
            {
                coverPicture = from;
                fadeCover = new SetCover(from, viewport.RectangleToScreen(viewport.ClientRectangle));
                fadeCover.Show(this); // owned: it stays with this window
                return true;
            }
            catch (Exception ex) { Program.Log(ex); HideFade(); if (from != null) from.Dispose(); return false; }
        }

        // enter: 1 into a sub-page (the old one leaves to the left), -1 back out of it (to the right), 0 another category.
        void StartFade(int enter, string title)
        {
            if (fadeTimer == null)
            {
                fadeTimer = new FrameTimer(this); // one step per monitor refresh
                fadeTimer.Tick += FadeStep;
                Disposed += (s, e) => fadeTimer.Dispose();
            }
            fadeDir = Motion.Reduced ? 0 : enter;
            titleWas = title; titleOld = 1; titleNew = 0;
            fadeClock = null; // starts with the first frame
            fadeTimer.Start();
        }

        void FadeStep(object s, EventArgs e)
        {
            if (fadeCover == null) { fadeTimer.Stop(); return; }
            // Time-based, so it lasts the same on every refresh rate.
            if (fadeClock == null) fadeClock = Stopwatch.StartNew();
            double t = Math.Min(1.0, fadeClock.Elapsed.TotalMilliseconds / (fadeDir != 0 ? PushMs : FadeMs)), k = 1 - (1 - t) * (1 - t) * (1 - t);
            bool done = t >= 1;
            float leaving = (float)Math.Max(0, 1 - t / 0.45), arriving = (float)Math.Max(0, (t - 0.2) / 0.8);
            arriving = 1 - (1 - arriving) * (1 - arriving);
            titleOld = leaving; titleNew = arriving;
            // The old page is mostly gone early in a push, so text never doubles up; a plain category change just fades it.
            double seen = fadeDir != 0 ? leaving : 1 - k;
            fadeCover.Show((int)Math.Round(-fadeDir * PushOld * k), (byte)Math.Round(255 * Math.Max(0, Math.Min(1, seen))));
            Invalidate(TitleRect());
            Update();
            if (benching) { if (pushTick != null && t > 0) bPush.Add(pushTick.Elapsed.TotalMilliseconds); pushTick = done ? null : Stopwatch.StartNew(); }
            if (done) HideFade();
        }

        void HideFade()
        {
            if (fadeCover == null) return;
            var cover = fadeCover; fadeCover = null;
            titleWas = null;
            Invalidate(TitleRect());
            if (fadeTimer != null) fadeTimer.Stop();
            cover.Close(); cover.Dispose();
            if (coverPicture != null) { coverPicture.Dispose(); coverPicture = null; }
        }

        // Pages reached from a row on another page. The sidebar keeps the parent selected; Back returns to it.
        static readonly string[][] SubPages =
        {
            // key, parent, title, row symbol
            new[] { "island-widgets", "island", "Widgets", "\uE8A9" },
            new[] { "island-alerts", "island", "Alerts", "\uE7E7" }, new[] { "island-popups", "island", "Pop-ups", "\uE8BD" },
            new[] { "island-gestures", "island", "Gestures", "\uE7C9" },
            new[] { "island-internet", "island", "Internet", "\uE774" }, new[] { "island-advanced", "island", "Advanced", "\uE72E" },
            new[] { "menubar-clock", "menubar", "Clock and Account" }, new[] { "menubar-controls", "menubar", "Controls" }, new[] { "menubar-status", "menubar", "System Status" }, new[] { "menubar-tools", "menubar", "Tools" }, new[] { "menubar-apps", "menubar", "Apps" },
            new[] { "menubar-readouts", "menubar", "System Readouts" }, new[] { "menubar-order", "menubar", "Item Order" },
            new[] { "dictation-engine", "dictation", "Speech Engine", "\uE720" }, new[] { "dictation-advanced", "dictation", "Advanced", "\uE713" },
            new[] { "tray", "menubar", "Tray Icons" }, new[] { "touchpad", "shortcuts", "Touchpad Gestures", "\uE962" },
            new[] { "windows-apps", "windows", "MacDock Apps" }, new[] { "windows-quicklook", "windows", "Quick Look" }, new[] { "windows-stage", "windows", "Stage Manager" },
            new[] { "windows-minimize", "windows", "Minimizing" }, new[] { "windows-previews", "windows", "Window Previews" },
            new[] { "widgets-gallery", "widgets", "Choose Widgets" }, new[] { "widgets-data", "widgets", "Region and Internet Data" },
            new[] { "capture-recording", "capture", "Screen Recording" },
            new[] { "screensaver-standby", "screensaver", "StandBy" }, new[] { "screensaver-media", "screensaver", "Photos and Video" },
            new[] { "sys-display-sound", "sys-display", "Sound Devices" },
            new[] { "sys-network-wifi", "sys-network", "Wi-Fi Networks" }, new[] { "sys-network-bluetooth", "sys-network", "Bluetooth Devices" }, new[] { "sys-network-advanced", "sys-network", "Hotspot, VPN and IP" },
            new[] { "sys-notif-apps", "sys-notif", "App Notifications" }, new[] { "sys-privacy-permissions", "sys-privacy", "App Permissions" },
            new[] { "sys-apps-startup", "sys-apps", "Start with Windows" }, new[] { "sys-apps-installed", "sys-apps", "Installed Apps" },
            new[] { "wallpaper-online", "wallpaper", "Online Gallery" }, new[] { "wallpaper-aerial", "wallpaper", "Aerial Videos" },
            new[] { "wallpaper-credits", "wallpaper", "Credits" }, new[] { "wallpaper-auto", "wallpaper", "Auto Change" }, new[] { "wallpaper-location", "wallpaper", "Download Location" }
        };

        static string ParentOf(string key)
        {
            foreach (string[] p in SubPages) if (p[0] == key) return p[1];
            return key;
        }

        static int Depth(string key) { return ParentOf(key) == key ? 0 : 1; }

        // A card of rows that each open a sub-page, with that page's sidebar symbol.
        void SubPageCard(params string[] keys)
        {
            SetCard c = NewCard();
            foreach (string each in keys)
            {
                string key = each;
                SetRow row = Link(c, TitleOf(key), null, () => BeginInvoke((Action)(() => GoTo(key, true))));
                row.Icon = key;
                foreach (string[] p in SubPages) if (p[0] == key && p.Length > 3) row.Glyph = p[3];
            }
        }

        string TitleOf(string key)
        {
            if (key == "profile") return "Profile";
            foreach (string[] p in SubPages) if (p[0] == key) return p[2];
            foreach (var i in side.All) if (i.Kind == 0 && i.Key == key) return i.Name;
            return "";
        }

        // ----- window chrome -----

        Rectangle TitleRect() { return new Rectangle(SideW + 90, 0, Math.Max(0, Width - SideW - 104), TopH); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(SetUi.Side)) g.FillRectangle(b, 0, 0, SideW, Height);
            using (var p = new Pen(SetUi.EdgeLine)) g.DrawLine(p, SideW, 0, SideW, Height);

            // back / forward pill
            var pill = new RectangleF(SideW + 14, 17, 58, 28);
            using (var path = SetUi.Round(pill, 13))
            {
                using (var b = new SolidBrush(SetUi.PillFill)) g.FillPath(b, path);
                using (var p = new Pen(SetUi.PillLine)) g.DrawPath(p, path);
            }
            Color backC = historyAt > 0 ? SetUi.Text : SetUi.NavDim;
            Color fwdC = historyAt < history.Count - 1 ? SetUi.Text : SetUi.NavDim;
            using (var p = new Pen(backC, 1.8f)) { p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; g.DrawLines(p, new[] { new PointF(SideW + 31f, 24.5f), new PointF(SideW + 26f, 31f), new PointF(SideW + 31f, 37.5f) }); }
            using (var p = new Pen(fwdC, 1.8f)) { p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; using (var sp = new Pen(SetUi.PillLine)) g.DrawLine(sp, SideW + 43, 23, SideW + 43, 39); g.DrawLines(p, new[] { new PointF(SideW + 55f, 24.5f), new PointF(SideW + 60f, 31f), new PointF(SideW + 55f, 37.5f) }); }

            string title = ShownTitle(); Color ink = SetUi.Text;
            if (titleWas != null && titleWas != title) // cross-fade through the background
            {
                float a = Math.Max(titleOld, titleNew);
                if (titleOld > titleNew) title = titleWas;
                Color back = SetUi.Content;
                ink = Color.FromArgb((int)(back.R + (ink.R - back.R) * a), (int)(back.G + (ink.G - back.G) * a), (int)(back.B + (ink.B - back.B) * a));
            }
            SetText.DrawText(g, title, Typography.Text(13f, Weight.Semibold), TitleRect(), ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (e.X >= SideW + 14 && e.X < SideW + 72 && e.Y >= 17 && e.Y < 45)
            {
                if (e.X < SideW + 43 && historyAt > 0) { historyAt--; navDir = -1; GoTo(history[historyAt], false); }
                else if (e.X >= SideW + 43 && historyAt < history.Count - 1) { historyAt++; navDir = 1; GoTo(history[historyAt], false); }
                return;
            }
            if (e.Y < TopH)
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, 2, 0);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (SetPopup.Current != null && SetPopup.Current.Key(keyData)) return true;
            if (SetPopup.Current == null && !AvatarCrop.IsOpen && ScrollKey(keyData)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnMove(EventArgs e) { base.OnMove(e); SetPopup.Dismiss(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                if (Query.Length > 0) search.Text = ""; else Close();
            }
            else if (e.KeyCode == Keys.Enter && search.Focused)
            {
                e.SuppressKeyPress = true;
                FlushSearch();
                if (Query.Length > 0 && firstHit != null) OpenHit(firstHit);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyBackdrop();
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

        void ApplyBackdrop()
        {
            if (!IsHandleCreated) return;
            // The window itself stays opaque charcoal, like System Settings.
            int dark = SetUi.WantDark() ? 1 : 0; // DWMWA_USE_IMMERSIVE_DARK_MODE: caption follows the theme
            try
            {
                DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
                int cap = SetUi.Content.R | (SetUi.Content.G << 8) | (SetUi.Content.B << 16); // COLORREF: caption + border blend with the page
                int txt = SetUi.Text.R | (SetUi.Text.G << 8) | (SetUi.Text.B << 16);
                DwmSetWindowAttribute(Handle, 35, ref cap, sizeof(int)); // DWMWA_CAPTION_COLOR
                DwmSetWindowAttribute(Handle, 34, ref cap, sizeof(int)); // DWMWA_BORDER_COLOR
                DwmSetWindowAttribute(Handle, 36, ref txt, sizeof(int)); // DWMWA_TEXT_COLOR
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Switches the whole window between the dark (acrylic) and light (opaque) palettes and rebuilds the page.
        public void ApplyTheme(bool dark)
        {
            SetUi.Apply(dark);
            BackColor = SetUi.Content;
            searchHost.BackColor = SetUi.Side;
            search.BackColor = SetUi.SearchFill;
            searchHint.BackColor = SetUi.SearchFill; searchHint.ForeColor = SetUi.Dim;
            search.ForeColor = searchPlaceholder ? SetUi.Dim : SetUi.Text;
            side.BackColor = SetUi.Side;
            viewport.BackColor = SetUi.Content;
            body.BackColor = SetUi.Content;
            ApplyBackdrop();
            BuildPage(current);
            searchHost.Invalidate();
            side.Invalidate();
            Invalidate(true);
        }

        public static void ReapplyTheme()
        {
            if (instance != null && !instance.IsDisposed && instance.IsHandleCreated)
                instance.BeginInvoke((Action)(() => instance.ApplyTheme(SetUi.WantDark()))); // after the clicked row's handler returns
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Size c = ClientSize; // not Width/Height: those include the title bar and borders
            if (side == null || viewport == null || c.Width < 100) return;
            side.SetBounds(Grip, SideTop, SideW - Grip, c.Height - SideTop - Grip);
            viewport.SetBounds(SideW + 1, TopH, c.Width - SideW - 1 - Grip, c.Height - TopH - Grip);
            Invalidate();
            ApplyGlass();
        }

        [StructLayout(LayoutKind.Sequential)] struct WINPOS { public IntPtr hwnd, after; public int x, y, cx, cy; public uint flags; }
        [StructLayout(LayoutKind.Sequential)] struct MINMAX { public Point ptReserved; public Size ptMaxSize; public Point ptMaxPosition; public Size ptMinTrackSize; public Size ptMaxTrackSize; }

        // The screen's work area: the dock's reserved strip is already outside it. The dock window itself is taller than
        // that strip (transparent room for magnification), so clipping to its top left a gap under Settings.
        Rectangle Avail(Screen scr) { return scr.WorkingArea; }

        internal static IntPtr Window; // the open Settings window, for the minimize effect
        protected override void OnHandleDestroyed(EventArgs e) { if (Window == Handle) Window = IntPtr.Zero; base.OnHandleDestroyed(e); }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0001) Window = m.HWnd; // WM_CREATE
            if (m.Msg == 0x0112) // WM_SYSCOMMAND: maximize (button, title bar double click) and restore down move smoothly
            {
                int what = (int)(m.WParam.ToInt64() & 0xFFF0);
                bool grow = what == 0xF030 && WindowState == FormWindowState.Normal, shrink = what == 0xF120 && WindowState == FormWindowState.Maximized;
                if ((grow || shrink) && Genie.Zoom(Handle, () => { zooming = true; ApplyGlass(); WindowState = grow ? FormWindowState.Maximized : FormWindowState.Normal; Refresh(); })) return;
                // Our own window: minimize and restore go through the effect here, however they were asked for (the effect
                // otherwise needs the pointer to be seen resting on the minimize button first).
                IntPtr own = Handle;
                if (what == 0xF020 && WindowState != FormWindowState.Minimized && Genie.TryMinimize(own, () => NativeMethods.ShowWindowAsync(own, 6))) return;
                if (what == 0xF120 && WindowState == FormWindowState.Minimized && Genie.TryRestore(own, () => NativeMethods.ShowWindowAsync(own, 9))) return;
            }
            if (m.Msg == 0x0046 && WindowState == FormWindowState.Normal) // WM_WINDOWPOSCHANGING: stay above the dock
            {
                var wp = (WINPOS)Marshal.PtrToStructure(m.LParam, typeof(WINPOS));
                bool noSize = (wp.flags & 0x0001) != 0, noMove = (wp.flags & 0x0002) != 0;
                if (!(noSize && noMove) && (noMove || wp.x > -30000)) // -32000: being minimised
                {
                    int x = noMove ? Left : wp.x, y = noMove ? Top : wp.y, cx = noSize ? Width : wp.cx, cy = noSize ? Height : wp.cy;
                    int x0 = x, y0 = y, cx0 = cx, cy0 = cy, b = FrameBorder();
                    Rectangle av = Avail(Screen.FromRectangle(new Rectangle(x, y, cx, cy))); // the monitor it is going to
                    // The side and bottom resize borders are invisible, so they may hang outside the area.
                    if (cx > av.Width + 2 * b) cx = av.Width + 2 * b;
                    if (cy > av.Height + b) cy = av.Height + b;
                    if (y + cy > av.Bottom + b) y = av.Bottom + b - cy;
                    if (y < av.Top) y = av.Top;
                    if (x != x0 || y != y0 || cx != cx0 || cy != cy0)
                    {
                        if (x != x0 || y != y0) { wp.x = x; wp.y = y; wp.flags &= ~0x0002u; }
                        if (cx != cx0 || cy != cy0) { wp.cx = cx; wp.cy = cy; wp.flags &= ~0x0001u; }
                        Marshal.StructureToPtr(wp, m.LParam, false);
                    }
                }
            }
            if (m.Msg == 0x0024) // WM_GETMINMAXINFO: maximizing fills the area between the menu bar and the dock
            {
                base.WndProc(ref m);
                Screen scr = Screen.FromControl(this);
                Rectangle av = Avail(scr), mon = scr.Bounds, prim = Screen.PrimaryScreen.Bounds;
                int b = FrameBorder(); // a maximised window hangs its borders outside the visible area
                var size = new Size(av.Width + 2 * b, av.Height + b); // the top stays below the menu bar
                var mm = (MINMAX)Marshal.PtrToStructure(m.LParam, typeof(MINMAX));
                mm.ptMaxPosition = new Point(av.Left - mon.Left - b, av.Top - mon.Top);
                // Windows stretches a size at least as large as the primary monitor by the monitors' difference.
                mm.ptMaxSize = new Size(size.Width >= prim.Width ? size.Width - (mon.Width - prim.Width) : size.Width,
                                        size.Height >= prim.Height ? size.Height - (mon.Height - prim.Height) : size.Height);
                mm.ptMaxTrackSize = size;
                Marshal.StructureToPtr(mm, m.LParam, false);
                return;
            }
            base.WndProc(ref m);
        }

        // Mouse wheel scrolls the page wherever the pointer is over the window.
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != 0x020A || !Visible || AvatarCrop.IsOpen) return false;
            // This filter sees every window's wheel: Launchpad, the island or widgets over Settings scroll themselves.
            Control under = Control.FromChildHandle(m.HWnd);
            Form owner = under == null ? null : under.FindForm();
            if (owner != this && (owner == null || owner != SetPopup.Current)) return false;
            if (SetPopup.Current != null) { SetPopup.Dismiss(); return true; }
            if (!Bounds.Contains(Cursor.Position)) return false;
            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            if (side.RectangleToScreen(side.ClientRectangle).Contains(Cursor.Position)) { side.Scroll(delta); return true; }
            Wheel(delta);
            return true;
        }

        // ----- scroll benchmark (MacDock.exe --scroll-bench <out.txt>) -----
        public static bool NoSnap;
        static readonly List<double> bGap = new List<double>(), bCost = new List<double>(), bPaint = new List<double>();
        static bool benching;
        static readonly List<double> bPush = new List<double>(); static Stopwatch pushTick;

        internal static void SnapPaintCost(double ms) { if (benching) bPaint.Add(ms); }

        static string Stats(string name, List<double> v, double refMs)
        {
            if (v.Count == 0) return name + ": n=0";
            var s = new List<double>(v); s.Sort();
            double mean = 0; foreach (double x in s) mean += x; mean /= s.Count;
            int late = 0; foreach (double x in s) if (x > refMs * 1.5) late++;
            return string.Format("{0}: n={1} mean={2:0.00} p50={3:0.00} p95={4:0.00} p99={5:0.00} max={6:0.00} late(>1.5xrefresh)={7:0.0}%",
                name, s.Count, mean, s[s.Count / 2], s[(int)(s.Count * 0.95)], s[Math.Min(s.Count - 1, (int)(s.Count * 0.99))], s[s.Count - 1], 100.0 * late / s.Count);
        }

        public static int ScrollBench(string outPath)
        {
            var lines = new List<string>();
            Application.EnableVisualStyles();
            ShowSettings();
            var f = instance;
            Action<int> pump = ms => { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); System.Threading.Thread.Sleep(1); } };
            pump(600);
            var dm = new VsyncDriver(f, () => { });
            double refMs = dm.Dt * 1000.0; dm.Dispose();
            lines.Add("refresh interval ms: " + refMs.ToString("0.00") + " (" + (1000.0 / refMs).ToString("0") + " Hz); window " + f.Width + "x" + f.Height);
            benching = true;
            foreach (bool nosnap in new[] { false })
                foreach (string page in new[] { "wallpaper", "wallpaper-credits", "widgets", "island" })
                {
                    NoSnap = nosnap;
                    try { if (page == "wallpaper-credits") f.openCredits = "Stills: Featured"; f.GoTo(page, false); } catch (Exception ex) { lines.Add("page " + page + " not built outside the dock: " + ex.Message); continue; } pump(1500);
                    bGap.Clear(); bCost.Clear(); bPaint.Clear();
                    if (f.body.Height > f.viewport.Height) { f.DropPageBitmap(); var one = Stopwatch.StartNew(); f.PageSnapshot(); double full = one.Elapsed.TotalMilliseconds; foreach (Control k in f.body.Controls) if (k is SetWallGrid) { k.Invalidate(); break; } one.Restart(); f.PageSnapshot(); lines.Add("snapshot " + page + ": whole page " + full.ToString("0") + " ms, after one part changed " + one.Elapsed.TotalMilliseconds.ToString("0.0") + " ms"); }
                    // a fast flick: 5 wheel notches per 16 ms frame-ish for ~1.2 s, then down/up
                    for (int pass = 0; pass < 2; pass++)
                    {
                        int sign = pass == 0 ? -120 : 120;
                        for (int i = 0; i < 40; i++) { f.Wheel(sign); pump(30); }
                        pump(900);
                    }
                    lines.Add("");
                    lines.Add("== page=" + page + " body=" + f.body.Height + "px view=" + f.viewport.Height + "px snapshot=" + (!nosnap));
                    lines.Add(Stats("  frame gap ms ", bGap, refMs));
                    lines.Add(Stats("  step cost ms ", bCost, refMs));
                    lines.Add(Stats("  snap paint ms", bPaint, refMs));
                }
            // push transitions: into a sub-page, back and forward again; frames of the last one are saved beside the report
            NoSnap = false; bPush.Clear(); pushTick = null; bPaint.Clear();
            var ready = new List<double>();
            f.GoTo("island", true); pump(600); f.GoTo("island-advanced", true); pump(600);
            for (int i = 0; i < 10; i++)
            {
                bool back = i % 2 == 0;
                f.historyAt += back ? -1 : 1; f.navDir = back ? -1 : 1;
                var sw = Stopwatch.StartNew(); f.GoTo(f.history[f.historyAt], false); ready.Add(sw.Elapsed.TotalMilliseconds);
                if (i == -1)
                {
                    var shot = Stopwatch.StartNew();
                    for (int n = 0; n < 9; n++)
                    {
                        using (var b = new Bitmap(f.Width, f.Height)) { using (var g = Graphics.FromImage(b)) g.CopyFromScreen(f.Location, Point.Empty, b.Size); b.Save(outPath + ".push" + n + ".png"); }
                        pump(15);
                    }
                }
                pump(600);
            }
            lines.Add(""); lines.Add("== back / forward transitions (target " + PushMs + " ms)");
            lines.Add(Stats("  prepare ms   ", ready, 1000)); lines.Add(Stats("  frame gap ms ", bPush, refMs)); lines.Add(Stats("  paint ms     ", bPaint, refMs));
            benching = false;
            f.Height = 560; pump(400);
            SetSide.BenchOn = true; SetSide.BGap.Clear(); SetSide.BPaint.Clear();
            for (int pass = 0; pass < 2; pass++) { for (int i = 0; i < 40; i++) { f.side.Scroll(pass == 0 ? -120 : 120); pump(30); } pump(900); }
            SetSide.BenchOn = false;
            lines.Add(""); lines.Add("== sidebar content=" + f.side.BenchTotal + "px view=" + f.side.Height + "px");
            lines.Add(Stats("  frame gap ms ", SetSide.BGap, refMs)); lines.Add(Stats("  paint ms     ", SetSide.BPaint, refMs));
            File.WriteAllLines(outPath, lines.ToArray());
            f.Close();
            return 0;
        }

        internal void Wheel(int delta)
        {
            if (body.Height <= viewport.Height) return;
            contentBar.Poke();
            Glide(); // first: starting from rest picks up the offset on screen
            lock (pageMotion) Kin.Wheel(delta);
        }

        OverlayScrollbar contentBar;

        // Dragging the thumb follows the pointer; a page click or a flick glides.
        void ScrollFromBar(float to, bool glide)
        {
            if (glide) { Glide(); lock (pageMotion) Kin.Glide(to); return; }
            StopPage();
            int n = (int)Math.Round(Math.Max(0, Math.Min(Math.Max(0, body.Height - viewport.Height), to)));
            EnsureSnapTimer();
            if (n != scroll && snap == null) BeginSnap();
            scroll = n; Kin.Jump(n);
            ApplyScroll();
            snapTimer.Stop(); snapTimer.Start(); // the real controls come back once the thumb rests
        }

        void EnsureSnapTimer()
        {
            if (snapTimer != null) return;
            snapTimer = new System.Windows.Forms.Timer { Interval = 260 };
            snapTimer.Tick += (s, e) => { if (contentBar.Dragging) return; if (vsync == null || !vsync.Active) EndSnap(); else snapTimer.Stop(); };
        }

        // The page scrolls on the vsync thread (like the sidebar): it steps the physics and copies the page picture to
        // the window, so work on the UI thread can't make it miss refreshes. Controls and the scrollbar follow after.
        readonly object pageMotion = new object();
        IntPtr snapWindow; int pageMax, pageView, viewWidth, followPending;

        void Glide()
        {
            if (vsync == null) vsync = new VsyncDriver(this, PageFrame) { OffThread = true };
            EnsureSnapTimer();
            snapTimer.Stop();
            lock (pageMotion) { pageMax = body.Height - viewport.Height; pageView = viewport.Height; viewWidth = viewport.Width; }
            // The page snapshot is costly to take, so one taken for the previous notch is reused instead of re-taken per notch.
            if (!vsync.Active)
            {
                Kin.Jump(scroll);
                if (snap == null) BeginSnap();
                vsyncClock.Reset(); vsync.Wake();
            }
        }

        void PageFrame()
        {
            var v = vsync;
            try
            {
                bool shown = false;
                lock (pageMotion)
                {
                    if (v == null || !v.Active) return;
                    var cw = Stopwatch.StartNew();
                    double raw = vsyncClock.Next();
                    if (benching) bGap.Add(raw * 1000.0);
                    double dt = v.Frame(raw);
                    // Launchpad's physics: speed builds and decays continuously, so notches blend into one glide.
                    bool more = Kin.Step(dt);
                    int n = (int)Math.Round(Kin.Value);
                    var s = snap;
                    shown = s != null && (n == scroll || s.Present(snapWindow, viewWidth, pageView, n));
                    scroll = n;
                    if (!more) v.Sleep();
                    if (benching) bCost.Add(cw.Elapsed.TotalMilliseconds);
                }
                if (System.Threading.Interlocked.Exchange(ref followPending, 1) == 0)
                    BeginInvoke((Action)(() =>
                    {
                        followPending = 0;
                        if (IsDisposed) return;
                        if (snap == null) ApplyScroll(); // no picture of this page: move the real controls
                        contentBar.Poke();
                        EnsureSnapTimer();
                        if (!v.Active && snap != null) snapTimer.Start(); // real controls come back shortly, unless the wheel turns again
                    }));
            }
            catch (Exception ex) { if (v != null) v.Sleep(); Program.Log(ex); }
        }

        SetGpuView snap, snapView; System.Windows.Forms.Timer snapTimer; // snap = snapView while it covers the page

        void BeginSnap()
        {
            EndSnap();
            try
            {
                SetRow.Unlight(); // the scrolling picture of the page carries no hover
                Bitmap bmp = PageSnapshot();
                if (bmp == null) return;
                if (snapView == null)
                {
                    snapView = new SetGpuView { Visible = false };
                    snapView.MouseDown += (s, e) => { StopPage(); ApplyScroll(); Kin.Jump(scroll); EndSnap(); }; // a click stops the glide and frees the controls
                    viewport.Controls.Add(snapView);
                }
                snap = snapView;
                snap.Under = bmp; snap.Off = scroll; snap.Bounds = viewport.ClientRectangle;
                snap.Visible = true;
                snapWindow = snap.Handle;
                snap.Ready();
                snap.BringToFront();
                contentBar.BringToFront();
                snap.Invalidate();
                snap.Update();
            }
            catch (Exception ex) { Program.Log(ex); EndSnap(); }
        }

        void EndSnap()
        {
            if (snapTimer != null) snapTimer.Stop();
            if (snap == null) return;
            SetGpuView s;
            lock (pageMotion) { s = snap; snap = null; }
            body.Top = -Math.Max(0, Math.Min(Math.Max(0, body.Height - viewport.Height), scroll));
            body.Update();
            s.Visible = false;
        }

        void StopPage() { lock (pageMotion) { if (vsync != null) vsync.Sleep(); } }

        bool Scrolling { get { return snap != null || (vsync != null && vsync.Active); } }

        KineticScroll kin;
        KineticScroll Kin { get { return kin ?? (kin = new KineticScroll(() => pageMax, () => pageView)); } }
        VsyncDriver vsync; readonly FrameClock vsyncClock = new FrameClock();

        // ----- page body -----

        // A page is assembled in a panel that isn't on screen yet, then attached in one go: adding controls one by one to a
        // visible window cost several milliseconds each (create, lay out, repaint per control).
        static Panel NewBody() { var p = new SmoothPanel(); p.BackColor = SetUi.Content; return p; }

        // Where each page was left: a rebuild of the page on screen keeps its offset, Back / Forward / leaving search return to it.
        string filledKey; int returnTo;
        readonly Dictionary<string, int> pageScroll = new Dictionary<string, int>();

        void ClearBody()
        {
            filledKey = null;
            HotkeyHook.Capture = null; // never leave key recording on across pages
            StopPage();
            scroll = 0;
            Kin.Jump(0);
            EndSnap();
            flow.Clear();
            DropPageBitmap();
            if (body != shownBody) body.Dispose(); // never attached (search index pass)
            body = NewBody();
        }

        // Puts the freshly built page on screen and drops the previous one.
        void AttachBody()
        {
            if (body == shownBody) return;
            Panel old = shownBody;
            shownBody = body;
            viewport.Controls.Add(body);
            body.BringToFront();
            contentBar.BringToFront();
            if (old != null) { if (GpuSurface.Usable && Visible) Retire(old); else { viewport.Controls.Remove(old); old.Dispose(); } }
            contentBar.Reset();
            Watch(body);
            PageChanged();
        }

        void Relayout()
        {
            EndSnap();
            int w = viewport.Width - 2 * Margin; // the cards fill the right pane, also when the window is maximized
            int x = Margin;
            int y = 6;
            for (int i = 0; i < flow.Count; i++)
            {
                Control c = flow[i];
                string kind = c.Tag as string;
                if (kind == "head") y += (i == 0 ? 0 : 26);
                int h = c.Height;
                if (kind == "grid") h = ((IFlowGrid)c).HeightFor(w);
                if (kind == "card" && c is SetCard) h = ((SetCard)c).HeightFor(w); // other "card" controls keep their own height
                if (kind == "note")
                    h =SetText.MeasureText(c.Text, c.Font, new Size(w - 8, 0), TextFormatFlags.NoPadding).Height + 6;
                c.SetBounds(x, y, w, h);
                y += h + (kind == "head" ? 12 : 16);
            }
            body.Height = y + 16;
            body.Width = viewport.Width;
            ApplyScroll();
            contentBar.Sync();
        }

        void ApplyScroll()
        {
            int max = Math.Max(0, body.Height - viewport.Height);
            // While moving, the offset may run past an end (the rubber band); at rest it is inside the page.
            if (vsync == null || !vsync.Active) scroll = Math.Max(0, Math.Min(max, scroll));
            if (snap != null) { if (snap.Off != scroll) { snap.Off = scroll; snap.Scrolled(); /* paint right after the vsync wake so it lands in the next DWM frame */ } return; }
            int top = -Math.Max(0, Math.Min(max, scroll));
            if (body.Top != top) body.Top = top;
        }

        void Head(string text)
        {
            var l = new CrispLabel();
            l.Text = text; l.Tag = "head"; l.AutoSize = false; l.Height = 26; l.UseMnemonic = false;
            l.Font = Typography.Text(10.5f, Weight.Semibold); l.ForeColor = SetUi.Text; l.BackColor = SetUi.Content;
            Add(l);
        }

        Label Note(string text)
        {
            var l = new CrispLabel();
            l.Text = text; l.Tag = "note"; l.AutoSize = false; l.UseMnemonic = false;
            l.Font = Typography.Caption(); l.ForeColor = SetUi.Dim; l.BackColor = SetUi.Content;
            Add(l);
            return l;
        }

        // ----- live system controls (Display & Sound, Network & Bluetooth) -----

        Label statusNote;

        void SetStatus(string text)
        {
            if (statusNote == null || statusNote.IsDisposed) return;
            statusNote.ForeColor = string.IsNullOrEmpty(text) ? SetUi.Dim : Color.FromArgb(255, 159, 10);
            statusNote.Text = text ?? "";
            Relayout();
        }

        void OnUi(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Toggle that really changes something: state == null means unavailable (shown disabled). apply runs off the UI
        // thread; if it returns false the switch snaps back and failMsg is shown.
        SetRow ToggleAsync(SetCard card, string label, bool? state, Func<bool, bool> apply, string failMsg, Action afterOk)
        {
            var row = new SetRow(label);
            var t = new SetToggle();
            t.On = state == true;
            t.Enabled = state.HasValue;
            t.Changed += (s, e) =>
            {
                bool want = t.On;
                t.Enabled = false;
                System.Threading.Tasks.Task.Run(() =>
                {
                    bool ok = false;
                    try { ok = apply(want); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    OnUi(() =>
                    {
                        if (t.IsDisposed) return;
                        t.Enabled = true;
                        if (!ok) { t.On = !want; SetStatus(failMsg); }
                        else { SetStatus(""); if (afterOk != null) afterOk(); }
                    });
                });
            };
            row.SetWidget(t);
            return card.Add(row);
        }

        SetRow SliderRow(SetCard card, string label, double value, bool enabled, Action<double> changed)
        {
            var row = new SetRow(label);
            var s = new SetSlider();
            s.Value = value;
            s.Enabled = enabled;
            s.Changed += changed;
            row.SetWidget(s);
            return card.Add(row);
        }

        // Menu bar padding: whole pixels around the default (0), applied to the bar while dragging.
        void PadRow(SetCard card, string label, string key, int lo, int hi)
        {
            int cur; int.TryParse(SetCfg.Get(key), out cur); cur = Math.Max(lo, Math.Min(hi, cur));
            Func<int, string> text = v => label + "  " + (v == 0 ? "Default" : (v > 0 ? "+" : "") + v + " px");
            SetRow row = null;
            row = SliderRow(card, text(cur), (cur - lo) / (double)(hi - lo), true, f =>
            {
                int v = lo + (int)Math.Round(f * (hi - lo));
                if (v == cur) return;
                cur = v;
                SetCfg.Set(key, v.ToString(), false);
                row.Label = text(v); row.Invalidate();
                TopBar.PadNow();
            });
        }

        // Click to step through a few presets; the value is stored in dock.txt.
        void CycleRow(SetCard card, string label, string key, int[] opts, int def, string unit)
        {
            int cur;
            if (!int.TryParse(SetCfg.Get(key), out cur)) cur = def;
            Link(card, label, cur + unit, () =>
            {
                int i = Array.IndexOf(opts, cur);
                SetCfg.Set(key, opts[(i + 1) % opts.Length].ToString(), false);
                BuildPage(current);
            });
        }

        bool sysReady, sysBusy; int sBr = -1; bool? sNight, sWifi, sBt; float sVol = -1; bool sMuted;

        bool watchingDisplays;

        // One slider per connected display; the page rebuilds itself when a monitor comes or goes.
        void DisplaySliders(SetCard c, int br)
        {
            if (!watchingDisplays)
            {
                watchingDisplays = true;
                Action rebuild = () => { try { if (IsHandleCreated) BeginInvoke((Action)(() => { if (current == "sys-display") BuildPage(current); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
                Displays.Changed += rebuild;
                Disposed += (s, e) => Displays.Changed -= rebuild;
            }
            List<DisplayInfo> screens = Displays.Shown();
            if (screens.Count == 0) SliderRow(c, "Brightness", br < 0 ? 0.5 : br / 100.0, br >= 0, v => Brightness.SetLatest((int)Math.Round(v * 100)));
            foreach (DisplayInfo d in screens)
            {
                string id = d.Id;
                int pct = d.Internal && br >= 0 ? br : d.Percent;
                string label = (!Displays.PerDisplay && d.Supported) || (screens.Count == 1 && d.Internal) ? "Brightness" : Typography.Safe(d.Name) + (d.Supported ? "" : " (no DDC/CI)");
                SliderRow(c, label, pct < 0 ? 0.5 : pct / 100.0, d.Supported, v => Displays.Set(id, (int)Math.Round(v * 100)));
            }
        }

        void DisplayControls()
        {
            Head("Display");
            SetCard c = NewCard();
            int br = sBr;
            DisplaySliders(c, br);
            bool? night = sNight;
            if (night.HasValue) ToggleAsync(c, "Night light", night, on => NightLight.Set(on), "Windows refused the Night light change.", null);
            else Open(c, "Night light", "ms-settings:nightlight");
            SetRow perRow = null, linkRow = null;
            Toggle(c, "External monitor brightness", Displays.Enabled, v => { SetCfg.SetBool(Displays.EnabledKey, v); perRow.Greyed = linkRow.Greyed = !v; Displays.Refresh(); });
            perRow = Toggle(c, "Show a slider per display", Displays.PerDisplay, v => { SetCfg.SetBool(Displays.PerDisplayKey, v); BeginInvoke((Action)(() => { if (current == "sys-display") BuildPage(current); })); });
            linkRow = Toggle(c, "Link all displays", Displays.Linked, v => SetCfg.SetBool(Displays.LinkKey, v));
            perRow.Greyed = linkRow.Greyed = !Displays.Enabled;
            Toggle(c, "Brightness pop-up", IslandCfg.BrightOn, v => SetCfg.SetBool("island-brightness", v));
            Toggle(c, "Scroll to adjust brightness and volume", WheelLevels.On, v => SetCfg.SetBool("wheel-levels", v));
            Toggle(c, "Reverse scroll direction on sliders", SetCfg.GetBool("wheel-levels-reverse", false), v => SetCfg.SetBool("wheel-levels-reverse", v));
            if (br < 0 && !Displays.List().Exists(d => d.Supported)) Note("No adjustable display found; check DDC/CI on the monitor.");

            Head("Sound");
            c = NewCard();
            float vol = sVol;
            bool hasAudio = vol >= 0;
            SetToggle muteT = null;
            SliderRow(c, "Output volume", hasAudio ? vol : 0, hasAudio, v =>
            {
                Audio.Volume = (float)v;
                if (muteT != null && muteT.On) { Audio.Muted = false; muteT.On = false; }
            });
            SetRow muteRow = Toggle(c, "Mute", hasAudio && sMuted, v => Audio.Muted = v);
            muteT = (SetToggle)muteRow.Widget;
            muteT.Enabled = hasAudio;
            if (!hasAudio) Note("No audio output device found.");
        }

        void NetworkControls()
        {
            Head("Wireless");
            SetCard c = NewCard();
            bool? wifi = sWifi, bt = sBt;
            Action refresh = () => { if (current == "sys-network") BuildPage("sys-network"); };
            const string refused = " Windows refused the change. It may need administrator rights, or a policy or hardware switch is blocking it.";
            ToggleAsync(c, "Wi-Fi", wifi, on => DeviceFeed.SetRadio("WiFi", on), "Couldn't change Wi-Fi." + refused, refresh);
            ToggleAsync(c, "Bluetooth", bt, on => DeviceFeed.SetRadio("Bluetooth", on), "Couldn't change Bluetooth." + refused, refresh);
            bool? air = wifi.HasValue || bt.HasValue ? (bool?)(wifi != true && bt != true) : null;
            ToggleAsync(c, "Airplane mode", air, on =>
            {
                bool ok = true;
                if (wifi.HasValue) ok &= DeviceFeed.SetRadio("WiFi", !on);
                if (bt.HasValue) ok &= DeviceFeed.SetRadio("Bluetooth", !on);
                return ok;
            }, "Couldn't change Airplane mode." + refused, refresh);
            string missing = (wifi == null ? "No Wi-Fi radio found on this PC. " : "") + (bt == null ? "No Bluetooth radio found on this PC." : "");
            statusNote = Note(missing.Trim());
            if (missing.Length == 0) Note("Turns Wi-Fi and Bluetooth off together.");
        }

        // Picker row; apply runs off the UI thread and returns false if Windows refused (the picker then reverts).
        SetRow PickerRow(SetCard card, string label, string[] options, int index, Func<int, bool> apply, string failMsg)
        {
            var row = new SetRow(label);
            var pk = new SetPicker();
            pk.Options = options;
            pk.Index = index;
            pk.Enabled = index >= 0;
            int prev = index;
            pk.Changed += n =>
            {
                int old = prev;
                prev = n;
                pk.Enabled = false;
                System.Threading.Tasks.Task.Run(() =>
                {
                    bool ok = false;
                    try { ok = apply(n); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    OnUi(() =>
                    {
                        if (pk.IsDisposed) return;
                        pk.Enabled = true;
                        if (!ok) { prev = old; pk.Index = old; SetStatus(failMsg); }
                        else SetStatus("");
                    });
                });
            };
            row.SetWidget(pk);
            return card.Add(row);
        }

        static readonly int[] TimeoutMinutes = { 0, 1, 2, 3, 5, 10, 15, 20, 25, 30, 45, 60, 120, 180, 240, 300 };

        static string TimeoutText(int m)
        {
            if (m == 0) return "Never";
            if (m < 60) return m == 1 ? "1 minute" : m + " minutes";
            return m % 60 == 0 ? (m / 60 == 1 ? "1 hour" : m / 60 + " hours") : (m / 60) + " h " + (m % 60) + " min";
        }

        // Option list for a timeout picker; a value set elsewhere (say 7 minutes) is slotted in so it shows as selected.
        static string[] TimeoutOptions(int current, out List<int> values)
        {
            values = new List<int>(TimeoutMinutes);
            if (current >= 0 && !values.Contains(current)) { values.Add(current); values.Sort(); }
            return values.Select(TimeoutText).ToArray();
        }

        void TimeoutRow(SetCard card, string label, int current, Func<int, bool> set)
        {
            List<int> values;
            string[] opts = TimeoutOptions(current, out values);
            PickerRow(card, label, opts, current < 0 ? -1 : values.IndexOf(current), i => set(values[i]), "Windows refused the change to \"" + label + "\".");
        }

        void PowerControls()
        {
            SystemInfo.UpdateFast();
            const string refused = " Windows refused the change, which may need administrator rights or be blocked by policy.";
            Head("Battery");
            SetCard c = NewCard();
            bool battery = SystemInfo.HasBattery;
            Action refresh = () => { if (current == "sys-power") BuildPage("sys-power"); };
            if (!battery) Info(c, "Battery", "None detected (desktop PC)");
            else
            {
                string state = SystemInfo.Charging ? "Charging" : (SystemInfo.OnAc ? "Plugged in" : "On battery");
                Info(c, "Battery level", SystemInfo.BatteryPercent + "%  -  " + state);
                if (!SystemInfo.OnAc && SystemInfo.BatterySecondsLeft > 0)
                    Info(c, "Time remaining", (SystemInfo.BatterySecondsLeft / 3600) + " h " + (SystemInfo.BatterySecondsLeft % 3600 / 60) + " min");
                Info(c, "Battery Saver now", SetSys.BatterySaverOn() ? "On" : "Off");
                int lvl = SetSys.BatterySaverLevel();
                ToggleAsync(c, "Turn on Battery Saver automatically", lvl < 0 ? (bool?)null : lvl > 0, on => SetSys.SetBatterySaverLevel(on ? 20 : 0), "Couldn't change Battery Saver." + refused, refresh);
                int[] levels = { 0, 10, 20, 30, 40, 50 };
                int li = Array.IndexOf(levels, lvl);
                string[] lo = levels.Select(l => l == 0 ? "Never" : l + "%").ToArray();
                if (lvl >= 0 && li < 0) { lo = lo.Concat(new[] { lvl + "%" }).ToArray(); li = lo.Length - 1; }
                PickerRow(c, "Turn on Battery Saver at", lo, lvl < 0 ? -1 : li, i => SetSys.SetBatterySaverLevel(i < levels.Length ? levels[i] : lvl), "Couldn't change the Battery Saver level." + refused);
                if (lvl < 0) Note("Read-only: this PC hides the Battery Saver level.");
            }

            Head("Power mode");
            c = NewCard();
            int mode = SetSys.PowerMode();
            PickerRow(c, "Power mode", SetSys.OverlayNames, mode, i => SetSys.SetPowerMode(i), "Couldn't change the power mode." + refused);

            Head("Screen and sleep");
            c = NewCard();
            TimeoutRow(c, battery ? "Turn screen off - on battery" : "Turn screen off", SetSys.ScreenOffMinutes(false), m => SetSys.SetScreenOff(false, m));
            TimeoutRow(c, "Turn screen off - plugged in", SetSys.ScreenOffMinutes(true), m => SetSys.SetScreenOff(true, m));
            TimeoutRow(c, battery ? "Sleep - on battery" : "Sleep", SetSys.SleepMinutes(false), m => SetSys.SetSleep(false, m));
            TimeoutRow(c, "Sleep - plugged in", SetSys.SleepMinutes(true), m => SetSys.SetSleep(true, m));
            statusNote = Note("");
        }

        SetCard NewCard() { var c = new SetCard(); c.Tag = "card"; Add(c); return c; }

        void Add(Control c) { flow.Add(c); body.Controls.Add(c); }

        SetRow Toggle(SetCard card, string label, bool value, Action<bool> changed)
        {
            var row = new SetRow(label);
            var t = new SetToggle();
            t.On = value;
            t.Changed += (s, e) => changed(t.On);
            row.SetWidget(t);
            return card.Add(row);
        }

        SetRow Link(SetCard card, string label, string value, Action click)
        {
            var row = new SetRow(label);
            row.Value = value; row.Chevron = true; row.Click = click; row.Cursor = Cursors.Hand;
            return card.Add(row);
        }

        SetRow Info(SetCard card, string label, string value)
        {
            var row = new SetRow(label);
            row.Value = value;
            return card.Add(row);
        }

        SetRow Field(SetCard card, string label, string value, string hint, bool secret, Action<string> commit)
        {
            var row = new SetRow(label);
            var tb = new TextBox();
            tb.BorderStyle = BorderStyle.None;
            tb.BackColor = SetUi.Card; tb.ForeColor = SetUi.Text;
            tb.Font = Typography.Body();
            tb.TextAlign = HorizontalAlignment.Right;
            tb.Width = 260;
            tb.UseSystemPasswordChar = secret;
            tb.Text = value ?? "";
            string last = tb.Text;
            Action save = () => { string v = tb.Text.Trim(); if (v != last) { last = v; commit(v); } };
            tb.GotFocus += (s, e) => NameEditor.ThinCaret(tb);
            tb.Leave += (s, e) => save();
            tb.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; save(); card.Focus(); } };
            row.NoHover = true;
            row.SetWidget(tb);
            if (!string.IsNullOrEmpty(hint)) row.Value = null;
            return card.Add(row);
        }

        void Open(SetCard card, string label, string uri)
        {
            Link(card, label, null, () => SetUi.OpenTarget(uri));
        }

        void RestartRow(SetCard card)
        {
            Link(card, "Restart MacDock now", null, SetUi.RestartApp);
        }

        // A row that records a key combo: click it, press the shortcut (Esc cancels). Saved as "@<cfgKey> = Win+Tab".
        Action cancelCapture;
        readonly System.Windows.Forms.Timer captureTimer = new System.Windows.Forms.Timer();

        void CancelCapture()
        {
            captureTimer.Stop();
            if (HotkeyHook.Capture != null) HotkeyHook.Capture = null;
            if (cancelCapture != null) { var a = cancelCapture; cancelCapture = null; a(); }
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); CancelCapture(); SetPopup.Dismiss(); }

        static readonly string[][] HotkeySlots =
        {
            new[] { "hotkey-spotlight", HotkeyHook.DefaultSpotlight, "Search (Spotlight)" },
            new[] { "hotkey-launchpad", HotkeyHook.DefaultLaunchpad, "Launchpad" },
            new[] { "hotkey-island-note", IslandForm.DefaultNoteKey, "Quick note" },
            new[] { "hotkey-island-calc", IslandForm.DefaultCalcKey, "Calculator" },
            new[] { "hotkey-island-siri", IslandForm.DefaultSiriKey, "Siri" },
            new[] { "hotkey-mission", HotkeyHook.DefaultMission, "Mission Control" },
            new[] { "hotkey-shot-full", "None", "Capture full screen" },
            new[] { "hotkey-shot-region", "None", "Capture selection" },
            new[] { "hotkey-shot-window", "None", "Capture window" },
            new[] { "hotkey-record", "None", "Start/stop recording" },
            new[] { "hotkey-record-window", "None", "Record window" },
            new[] { EmojiKeys.CfgKey, EmojiKeys.Default, "Emoji & Symbols" },
            new[] { "hotkey-dictation", Dictation.ToggleKey, "Start/stop dictation" },
            new[] { "hotkey-dictation-hold", "None", "Hold to talk" }
        };

        // Combinations Windows itself uses; a capture shortcut on one is kept, with a warning.
        static readonly string[] WindowsKeys = { "Win+Shift+S", "Win+Alt+R", "Win+Alt+PrintScreen", "Win+PrintScreen", "Alt+PrintScreen", "Alt+F4", "Alt+Tab", "Alt+Escape", "Alt+Space", "Ctrl+Escape", "Ctrl+Shift+Escape", "Win+L", "Win+D", "Win+E", "Win+R", "Win+G", "Win+V" };

        void CaptureWarning(string cfgKey, string text, int mods, int vk)
        {
            if (!CaptureKeys.Slots.Any(s => s[0] == cfgKey)) return;
            bool windows = WindowsKeys.Any(w => { int m, k; return HotkeyHook.TryParse(w, out m, out k) && m == mods && k == vk; });
            bool taken = CaptureKeys.Taken(cfgKey);
            if (!windows && !taken) return;
            string why = taken ? text + " is already taken by Windows or another app, so it won't work here. Pick a different combination."
                               : text + " is a Windows shortcut. MacDock may override it or never receive it.";
            BeginInvoke((Action)(() => MacBox.Show(this, why, "MacDock")));
        }

        const string RecDefaultKey = "Ctrl+Alt+Shift+R"; // the older on/off recording shortcut (rec-hotkey)

        // inline: no "Reset" row; the value is cleared with the row's x or a right-click.
        void HotkeyRow(SetCard card, string label, string cfgKey, string def, bool inline = false)
        {
            bool record = cfgKey == "hotkey-record";
            Func<string> show = () =>
            {
                string own = SetCfg.Get(cfgKey);
                if (!record || !RecCfg.Hotkey) return own ?? def;
                return own == null ? RecDefaultKey : own + ", " + RecDefaultKey;
            };
            var row = Link(card, label, show(), null);
            if (inline)
            {
                row.Chevron = false;
                if (show() != def) row.Clear = () =>
                {
                    CancelCapture();
                    SetCfg.Set(cfgKey, null, true);
                    if (record && RecCfg.Hotkey) RecCfg.Hotkey = false;
                    CaptureKeys.Apply();
                    BuildPage(current);
                };
            }
            row.Click = () =>
            {
                CancelCapture();
                row.Value = "Press shortcut... (Esc cancels)";
                row.Invalidate();
                cancelCapture = () => { row.Value = show(); row.Invalidate(); };
                captureTimer.Interval = 8000;
                captureTimer.Start();
                HotkeyHook.Capture = (mods, vk) =>
                {
                    HotkeyHook.Capture = null;
                    captureTimer.Stop();
                    cancelCapture = null;
                    if (vk == 0x1B && mods == 0) { row.Value = show(); row.Invalidate(); return; }
                    string text = HotkeyHook.Format(mods, vk);
                    int m, k;
                    if (!HotkeyHook.TryParse(text, out m, out k, inline)) { row.Value = show(); row.Invalidate(); MacBox.Show("Use at least one modifier key (Win, Ctrl, Alt or Shift) with the shortcut.", "MacDock"); return; }
                    // Refuse a combo another shortcut already uses.
                    int dm, dk;
                    foreach (string fixedKey in new[] { "Ctrl+Alt+Shift+D", RecCfg.Hotkey && !record ? RecDefaultKey : "" })
                        if (HotkeyHook.TryParse(fixedKey, out dm, out dk) && dm == m && dk == k)
                        {
                            row.Value = show(); row.Invalidate();
                            MacBox.Show(text + " is already used by " + (dk == 'D' ? "Dock keyboard focus" : "the recording shortcut") + ". Pick a different combination.", "MacDock");
                            return;
                        }
                    foreach (string[] other in HotkeySlots)
                    {
                        if (other[0] == cfgKey) continue;
                        int om, ok;
                        if (HotkeyHook.TryParse(SetCfg.Get(other[0]) ?? other[1], out om, out ok, true) && om == m && ok == k)
                        {
                            row.Value = show(); row.Invalidate();
                            MacBox.Show(text + " is already used by " + other[2] + ". Pick a different combination.", "MacDock");
                            return;
                        }
                    }
                    // One place for recording: Ctrl+Alt+Shift+R is the old switch, any other key replaces it.
                    bool old = record && text == RecDefaultKey;
                    SetCfg.Set(cfgKey, old ? null : text, true);
                    if (record && RecCfg.Hotkey != old) RecCfg.Hotkey = old;
                    HotkeyHook.Reload();
                    CaptureKeys.Apply();
                    EmojiKeys.Apply();
                    row.Value = text;
                    row.Invalidate();
                    if (inline) BeginInvoke((Action)(() => BuildPage(current)));
                    CaptureWarning(cfgKey, text, m, k);
                };
            };
            if (!inline) Link(card, "Reset " + label + " shortcut", def, () => { CancelCapture(); SetCfg.Set(cfgKey, null, true); HotkeyHook.Reload(); CaptureKeys.Apply(); EmojiKeys.Apply(); BuildPage(current); });
        }

        // ----- backup & restore -----

        static void WriteBackup(string zipPath)
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using (ZipArchive z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                if (File.Exists(AppPaths.Config)) z.CreateEntryFromFile(AppPaths.Config, "dock.txt");
                if (File.Exists(AppPaths.IconMap)) z.CreateEntryFromFile(AppPaths.IconMap, "iconmap.txt");
                if (Directory.Exists(AppPaths.IconsDir))
                    foreach (string f in Directory.GetFiles(AppPaths.IconsDir, "*", SearchOption.AllDirectories))
                        z.CreateEntryFromFile(f, "icons/" + f.Substring(AppPaths.IconsDir.Length).TrimStart('\\', '/').Replace('\\', '/'));
            }
        }

        void DoBackup()
        {
            using (var d = new MacSaveDialog())
            {
                d.Title = "Back up MacDock settings";
                d.Filter = "Zip archive (*.zip)|*.zip";
                d.FileName = "MacDock-backup-" + DateTime.Now.ToString("yyyyMMdd") + ".zip";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    WriteBackup(d.FileName);
                    MacBox.Show("Backup saved to\n" + d.FileName, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex) { MacBox.Show("Backup failed:\n" + ex.Message, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        static string SafeDestination(string name)
        {
            name = name.Replace('\\', '/');
            if (name == "dock.txt") return AppPaths.Config;
            if (name == "iconmap.txt") return AppPaths.IconMap;
            if (!name.StartsWith("icons/", StringComparison.OrdinalIgnoreCase) || name.EndsWith("/")) return null;
            string full = Path.GetFullPath(Path.Combine(AppPaths.IconsDir, name.Substring(6)));
            string root = Path.GetFullPath(AppPaths.IconsDir).TrimEnd('\\') + "\\";
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null; // never write outside the icons folder
        }

        void InstallIconPack(string source)
        {
            string err;
            int n = IconPack.InstallPack(source, out err);
            if (n < 0) { MacBox.Show(err, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            IconChoice.Changed();
            BuildPage("icons");
            MacBox.Show("Installed " + n + " icon(s). They show for apps whose name matches a file name.", "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void DoRestore()
        {
            using (var d = new MacOpenDialog())
            {
                d.Title = "Restore MacDock settings";
                d.Filter = "Zip archive (*.zip)|*.zip";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var plan = new List<KeyValuePair<ZipArchiveEntry, string>>();
                    using (ZipArchive z = ZipFile.OpenRead(d.FileName))
                    {
                        foreach (ZipArchiveEntry en in z.Entries)
                        {
                            string dest = SafeDestination(en.FullName);
                            if (dest != null) plan.Add(new KeyValuePair<ZipArchiveEntry, string>(en, dest));
                        }
                        if (plan.Count == 0) { MacBox.Show("That zip has no MacDock settings (dock.txt, iconmap.txt or icons/).", "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }

                        string safety = Path.Combine(AppPaths.DataDir, "backups", "before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip");
                        Directory.CreateDirectory(Path.GetDirectoryName(safety));
                        WriteBackup(safety);

                        foreach (var item in plan)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(item.Value));
                            item.Key.ExtractToFile(item.Value, true);
                        }
                        HotkeyHook.Reload();
                        if (MacBox.Show("Restored " + plan.Count + " file(s). Your previous files were saved to\n" + safety + "\n\nRestart MacDock now to apply everything?", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                            SetUi.RestartApp();
                        else ApplyTheme(SetUi.WantDark());
                    }
                }
                catch (Exception ex) { MacBox.Show("Restore failed:\n" + ex.Message, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        static Action Confirm(string question, Action action)
        {
            return () => { if (MacBox.Show(question, "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) action(); };
        }

        const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        void BuildPage(string key)
        {
            bool same = key == filledKey; // a setting changed on the page being shown: it must not move
            int keep = same ? scroll : returnTo;
            if (filledKey != null && !same) pageScroll[filledKey] = scroll;
            bool waits = (key == "sys-display" || key == "sys-network") && !sysReady;
            if (!(same && waits)) ClearBody(); // while fresh values are fetched the filled page stays up
            current = key;
            if (waits)
            {
                // WMI / WinRT radio queries can take seconds: fetch off the UI thread, then rebuild this page with the answers.
                if (!sysBusy)
                {
                    sysBusy = true;
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            if (key == "sys-display") { sBr = Brightness.GetInternal(); Displays.WaitList(4000); sNight = NightLight.IsOn(); sVol = Audio.Volume; sMuted = sVol >= 0 && Audio.Muted; }
                            else { sWifi = DeviceFeed.RadioOn("WiFi"); sBt = DeviceFeed.RadioOn("Bluetooth"); }
                        }
                        catch (Exception ex) { Program.Log(ex); }
                        sysReady = true; sysBusy = false;
                        try { BeginInvoke((Action)(() => { if (current == key) BuildPage(key); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    });
                }
                if (flow.Count == 0) { Note("Loading…"); Relayout(); } // never an empty page while waiting
                AttachBody();
                return;
            }
            if (key == "search") { returnTo = 0; BuildSearch(); AttachBody(); return; }
            bool quiet = same && Visible && IsHandleCreated; // swap in place without a flash
            if (quiet) SendMessage(viewport.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);
            try
            {
                FillPage(key);
                scroll = keep; returnTo = 0;
                Relayout(); // clamps the offset to the new page height
                Kin.Jump(scroll);
                AttachBody();
                filledKey = key;
            }
            finally { if (quiet) { SendMessage(viewport.Handle, 0x000B, (IntPtr)1, IntPtr.Zero); PaintNow(); } }
            FocusPendingHit();
        }

        void FillPage(string key)
        {
            SetCard c;
            switch (key)
            {
                case "general":
                    Head("Startup");
                    c = NewCard();
                    Toggle(c, "Open MacDock at login", SetUi.GetAutostart(), SetUi.SetAutostart);
                    Head("Performance");
                    c = NewCard();
                    Toggle(c, "Use GPU rendering", SetCfg.GetBool("gpu-render", true), v => SetCfg.SetBool("gpu-render", v));
                    PickerRow(c, "Graphics processor", GpuChoice.Options, GpuChoice.Index, GpuChoice.Set, "Could not save the graphics choice.");
                    Note("Turn off if you see flicker; restart to change processor.");
                    Head("Backup & Restore");
                    c = NewCard();
                    Link(c, "Back up settings...", null, DoBackup);
                    Link(c, "Restore from backup...", null, DoRestore);
                    Note("A backup is a .zip of your Dock settings and icons.");
                    break;

                case "advanced":
                    Head("Files");
                    c = NewCard();
                    Link(c, "Configuration file", "dock.txt", () => Process.Start("notepad.exe", "\"" + AppPaths.Config + "\""));
                    Link(c, "Open data folder", null, () => SetUi.OpenTarget(AppPaths.DataDir));
                    Note("Settings, pins and icons are saved in MacDock's data folder.");
                    Head("Stop or restart");
                    c = NewCard();
                    RestartRow(c);
                    Link(c, "Force stop MacDock", null, () =>
                    {
                        if (MacBox.Show("Stop MacDock completely?\n\nThe dock will close and will not come back on its own until you start MacDock yourself.", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                            SetUi.ForceStop();
                    });
                    break;

                case "tray":
                    Head("Tray icons shown in the menu bar");
                    c = NewCard();
                    {
                        var traySel = TrayIcons.Selected();
                        var trayItems = TrayIcons.Cached;
                        foreach (TrayItem ti in trayItems)
                        {
                            TrayItem t2 = ti;
                            Toggle(c, t2.Title + (t2.Hidden ? "  (hidden)" : ""), traySel.Contains(t2.Key), v => { TrayIcons.SetSelected(t2.Key, v); });
                        }
                        if (trayItems.Count == 0) Note("No tray icons yet. Press Scan tray icons.");
                        Link(c, "Scan tray icons (briefly opens the hidden-icons flyout)", null, () => TrayIcons.Scan(() => OnUi(() => BuildPage(current))));
                    }
                    break;

                case "profile":
                    Add(new SetAvatarHero { Tag = "grid" });
                    Head("Name");
                    c = NewCard();
                    bool resettingName = false; // a half-typed name must not come back when the page is rebuilt
                    Field(c, "Display name", ProfileName.Current(), null, false, v => { if (!resettingName) { ProfileName.Set(v); BeginInvoke(new Action(() => { if (current == "profile") BuildPage(current); })); } });
                    Link(c, "Reset to Windows name", Environment.UserName, () => { resettingName = true; ProfileName.Set(null); BuildPage(current); });
                    Note("Shown by MacDock only; your Windows name is unchanged.");
                    Head("Picture");
                    c = NewCard();
                    Toggle(c, "Avatar pictures", Avatars.Enabled, v => { Avatars.SetEnabled(v); BeginInvoke(new Action(() => { if (current == "profile") BuildPage(current); })); });
                    if (!Avatars.Enabled) { Note("Off: MacDock shows your Windows account picture."); break; }
                    Head("Photo");
                    Add(new SetAvatarGrid(Avatars.PictureIds()) { Tag = "grid" });
                    c = NewCard();
                    Link(c, "Choose photo...", null, () => { AvatarCrop.Choose(this); if (current == "profile") BuildPage(current); });
                    Note("The first choice is your Windows account picture.");
                    Head("Monogram");
                    Add(new SetAvatarGrid(Avatars.MonogramIds()) { Tag = "grid" });
                    Head("Illustrations");
                    Add(new SetAvatarGrid(Avatars.IllustrationIds()) { Tag = "grid" });
                    Head("Memoji");
                    c = NewCard();
                    Link(c, "Create Memoji...", null, () => { MemojiMaker.Choose(this); if (current == "profile") BuildPage(current); });
                    Add(new SetAvatarGrid(Avatars.MemojiIds()) { Tag = "grid" });
                    Note("Tapback Memojis, MIT License, © 2024 Wes Wimell.");
                    Head("Faces");
                    Add(new SetAvatarGrid(Avatars.FaceIds()) { Tag = "grid" });
                    Head("Emoji");
                    c = NewCard();
                    Link(c, "Create Emoji...", null, () => { MemojiMaker.Choose(this, true); if (current == "profile") BuildPage(current); });
                    Add(new SetAvatarGrid(Avatars.EmojiIds()) { Tag = "grid" });
                    break;

                case "appearance":
                    Head("Theme");
                    c = NewCard();
                    string theme = SetUi.ThemeSetting();
                    Toggle(c, "Match Windows appearance", theme == "system", v => { SetCfg.Set("theme", v ? "system" : (SetUi.Dark ? "dark" : "light"), false); ReapplyTheme(); });
                    Toggle(c, "Dark mode", SetUi.Dark, v => { SetCfg.Set("theme", v ? "dark" : "light", false); DarkMode.Set(v); ReapplyTheme(); });
                    Note("Dark mode also switches Windows apps.");
                    Head("Icon and widget style");
                    c = NewCard();
                    PickerRow(c, "Widget style", Styles.WidgetNames, Styles.ClearWidgets ? 1 : 0, Styles.SetWidgetStyle, "Could not change the widget style.");
                    PickerRow(c, "App icon style", Styles.IconNames, Styles.IconStyle, i => { bool ok = Styles.SetIconStyle(i); OnUi(() => BuildPage("appearance")); return ok; }, "Could not change the icon style.");
                    if (Styles.IconStyle == IconGlass.Tinted)
                    {
                        PickerRow(c, "Tint colour", Styles.TintNames.Concat(new[] { "Custom" }).ToArray(), Styles.TintIndex < 0 ? Styles.TintNames.Length : Styles.TintIndex, i => i >= Styles.TintNames.Length || Styles.SetTint(i), "Could not change the tint.");
                        Link(c, "Choose a custom colour...", null, () =>
                        {
                            Color? picked = MacColorPicker.Pick(this, Styles.Tint);
                            if (picked != null) { Styles.SetTint(picked.Value); BuildPage("appearance"); }
                        });
                    }
                    Note("Clear widgets need the Live blur style.");
                    FontControls();
                    Head("Glass");
                    c = NewCard();
                    PickerRow(c, "Blur style", BlurStyle.Options, BlurStyle.Index, BlurStyle.Set, "Could not save the blur style.");
                    Toggle(c, "Glass rim", GlassRim.On, v => SetCfg.SetBool("glass-rim", v));
                    Note("Live blur moves with what is behind; Custom glass is still.");
                    Head("Motion");
                    c = NewCard();
                    Toggle(c, "Animate menus and panels", SetCfg.GetBool("cc-animation", true), v => SetCfg.SetBool("cc-animation", v));
                    Note("Off: menus and panels use a plain fade.");
                    break;

                case "wallpaper": WallpaperPage(); break;
                case "wallpaper-online": WallpaperOnlinePage(); break;
                case "wallpaper-aerial": WallpaperAerialPage(); break;
                case "wallpaper-credits": WallpaperCreditsPage(); break;
                case "wallpaper-auto": WallpaperAutoPage(); break;
                case "wallpaper-location": WallpaperLocationPage(); break;

                case "dock":
                    Head("Size and magnification");
                    {
                        var prev = new SetDockPreview();
                        prev.Tag = "card";
                        prev.DockSize = DockForm.CurrentSize; prev.Magnify = DockForm.CurrentMagnify;
                        Add(prev);
                        double lastMag = DockForm.CurrentMagnify > 1.0 ? DockForm.CurrentMagnify : 1.75;
                        double sizeSpan = DockForm.MaxSize - DockForm.MinSize, magLo = 1.2, magSpan = DockForm.MaxMagnify - 1.2;
                        SetCard dc = NewCard();
                        SetSlider magSlider = null;
                        Action<int, double> push = (sz, mg) => { prev.DockSize = sz; prev.Magnify = mg; prev.Invalidate(); DockForm.Instance.ApplyDockSize(sz, mg); };
                        SliderRow(dc, "Size", (DockForm.CurrentSize - DockForm.MinSize) / sizeSpan, true,
                            v => push((int)Math.Round(DockForm.MinSize + v * sizeSpan), DockForm.CurrentMagnify));
                        bool magOn = DockForm.CurrentMagnify > 1.0 + 0.001;
                        SetRow mt = null;
                        mt = Toggle(dc, "Magnification", magOn, on =>
                        {
                            if (magSlider != null) magSlider.Enabled = on;
                            push(DockForm.CurrentSize, on ? lastMag : 1.0);
                        });
                        SetRow mr = SliderRow(dc, "Magnification amount", Math.Max(0, (lastMag - magLo) / magSpan), magOn, v =>
                        {
                            lastMag = magLo + v * magSpan;
                            push(DockForm.CurrentSize, lastMag);
                        });
                        magSlider = (SetSlider)mr.Widget;
                        Note("The preview follows your pointer.");
                    }
                    Head("Visibility");
                    c = NewCard();
                    Toggle(c, "Show Dock", SetCfg.GetBool("show-dock", true), v => { SetCfg.SetBool("show-dock", v); DockForm.Instance.ApplyDockMode(); });
                    Toggle(c, "Auto-hide Dock", SetCfg.GetBool("auto-hide-dock", false), v => { SetCfg.SetBool("auto-hide-dock", v); DockForm.Instance.ApplyDockMode(); });
                    Note("Auto-hide slides the dock away while an app is in front.");
                    Head("Buttons and folders");
                    c = NewCard();
                    Toggle(c, "Show Launchpad button in Dock", DockForm.Instance.LaunchpadPinned, v => DockForm.Instance.SetLaunchpadButton(v));
                    Toggle(c, "Show Start icon in Dock", SetCfg.GetBool("show-start-icon", true), v => DockForm.Instance.SetStartIcon(v));
                    Toggle(c, "Open folder fans on click instead of hover", SetCfg.GetBool("fan-click", false), v => SetCfg.SetBool("fan-click", v));
                    Toggle(c, "App folders (drag one app onto another)", SetCfg.GetBool("dock-folders", true), v => SetCfg.SetBool("dock-folders", v));
                    Toggle(c, "Lock Dock Positions (icons can't be dragged)", DockForm.LockAll, v => SetCfg.SetBool("dock-lock-all", v));
                    Head("Windows taskbar");
                    c = NewCard();
                    Toggle(c, "Hide the Windows taskbar while MacDock runs", SetCfg.GetBool("hide-taskbar", true), v => SetCfg.SetBool("hide-taskbar", v));
                    Note("The taskbar is restored when MacDock quits.");
                    Head("Pinned items");
                    c = NewCard();
                    Link(c, "Add folder to Dock...", null, () => DockForm.Instance.PromptAddFolder());
                    Link(c, "Add app or file to Dock...", null, () => DockForm.Instance.PromptAddApp());
                    Link(c, "Add website to Dock...", null, () => DockForm.Instance.PromptAddWebsite());
                    Link(c, "Edit Dock items...", "dock.txt", () => Process.Start("notepad.exe", "\"" + AppPaths.Config + "\""));
                    Note("Drag an app onto the dock to pin it.");
                    break;

                case "windows":
                    Head("Apps and files");
                    SubPageCard("windows-apps", "windows-quicklook");
                    Head("Windows");
                    SubPageCard("windows-stage", "windows-minimize", "windows-previews");
                    break;

                case "windows-apps":
                    Head("MacDock apps");
                    c = NewCard();
                    Toggle(c, "Notes", NotesApp.Enabled, v => { SetCfg.SetBool("notes-app", v); AppDirectory.Forget(NotesApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)); });
                    Note("Open from Launchpad or search. Shared with widgets and the Island.");
                    c = NewCard();
                    Toggle(c, "Calculator", CalculatorApp.Enabled, v => { SetCfg.SetBool("calculator-app", v); AppDirectory.Forget(CalculatorApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)); });
                    Note("MacDock's own Calculator. It shares sums and history with the Calculator widget.");
                    c = NewCard();
                    Toggle(c, "Reminders", RemindersApp.Enabled, v => { SetCfg.SetBool("reminders-app", v); AppDirectory.Forget(RemindersApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)); });
                    Note("The same reminders and alerts as the Island and the Reminders widget.");
                    c = NewCard();
                    Toggle(c, "Calendar", CalendarApp.Enabled, v => { SetCfg.SetBool("calendar-app", v); AppDirectory.Forget(CalendarApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)); });
                    Note("The same events as the Calendar widgets and the Island.");
                    c = NewCard();
                    Toggle(c, "PC Manager", PCManagerApp.Enabled, v => { SetCfg.SetBool("pcmanager-app", v); AppDirectory.Forget(PCManagerApp.Target.Substring(ShellIcons.AppsFolderPrefix.Length)); });
                    Note("Boost, cleanup, startup apps and security. It asks before deleting anything.");
                    c = NewCard();
                    Toggle(c, "Quiet MacDock during Game Boost", SetCfg.GetBool("pcmanager-game-quiet", false), v => { SetCfg.SetBool("pcmanager-game-quiet", v); PcGame.Apply(); });
                    Toggle(c, "Do Not Disturb during Game Boost", SetCfg.GetBool("pcmanager-game-dnd", false), v => SetCfg.SetBool("pcmanager-game-dnd", v));
                    Note("Pauses animations, widgets and banners. All come back when the boost stops.");
                    break;

                case "windows-quicklook":
                    Head("Quick Look");
                    c = NewCard();
                    Toggle(c, "Preview files with Space", QuickLook.Enabled, v => SetCfg.SetBool("quicklook", v));
                    Toggle(c, "Share, markup and info tools", QuickLookWindow.Tools, v => SetCfg.SetBool("quicklook-tools", v));
                    Note("Select a file in Explorer or on the desktop and press Space. Space or Esc closes it.");
                    break;

                case "windows-stage":
                    Head("Stage Manager");
                    c = NewCard();
                    Toggle(c, "Stage Manager", StageManager.On, v => StageManager.Set(v));
                    Toggle(c, "Show recent apps on the left", StageManager.ShowRecents, v => SetCfg.SetBool("stage-recents", v));
                    Toggle(c, "Show desktop items", StageManager.DesktopItems, v => { SetCfg.SetBool("stage-desktop-items", v); StageManager.Reapply(); });
                    PickerRow(c, "Show windows from an application", new[] { "All at once", "One at a time" }, StageManager.OneAtATime ? 1 : 0, i => { SetCfg.Set("stage-windows", i == 1 ? "one" : "all", false); StageManager.Reapply(); return true; }, "Couldn't change how windows are shown.");
                    Note("Other apps wait as cards on the left; click to switch.");
                    break;

                case "windows-minimize":
                    Head("Minimizing");
                    c = NewCard();
                    Toggle(c, "Genie effect", SetCfg.GetBool("genie", true), v => SetCfg.SetBool("genie", v));
                    { string[] gfx = { "genie", "scale", "fade" }; int gi = Array.IndexOf(gfx, SetCfg.Get("genie-style") ?? "genie"); PickerRow(c, "Minimize effect", new[] { "Genie", "Scale", "Fade" }, gi < 0 ? 0 : gi, i => { SetCfg.Set("genie-style", gfx[i], false); Program.Log("SET minimize effect " + gfx[i]); if (!SetCfg.GetBool("genie", true)) { SetCfg.SetBool("genie", true); OnUi(() => BuildPage(current)); } return SetCfg.Get("genie-style") == gfx[i]; }, "Couldn't change the minimize effect."); } // choosing an effect switches effects on
                    { string[] gsp = { "slow", "normal", "fast", "veryfast" }; int si = Array.IndexOf(gsp, SetCfg.Get("genie-speed") ?? "normal"); PickerRow(c, "Effect speed", new[] { "Slow", "Normal", "Fast", "Very fast" }, si < 0 ? 1 : si, i => { SetCfg.Set("genie-speed", gsp[i], false); Program.Log("SET minimize speed " + gsp[i]); return (SetCfg.Get("genie-speed") ?? "") == gsp[i]; }, "Couldn't change the effect speed."); } // read again at every effect
                    Link(c, "Preview effect", null, () =>
                    {
                        if (!SetCfg.GetBool("genie", true)) { SetStatus("Turn on Genie effect to preview it."); return; }
                        DockForm.Instance.BeginInvoke(new Action(() => { try { Genie.Preview(); } catch (Exception ex) { Program.Log(ex); } }));
                    });
                    Toggle(c, "Minimize windows into the Dock (as thumbnails)", MinimizedDock.On, v => { SetCfg.SetBool("minimize-to-dock", v); DockForm.Instance.RebuildSoon(); });
                    break;

                case "windows-previews":
                    Head("Window previews");
                    c = NewCard();
                    {
                        SetRow when = null, multi = null;
                        Toggle(c, "Show window previews", SetCfg.GetBool("window-previews", true), v => { SetCfg.SetBool("window-previews", v); if (when != null) when.Widget.Enabled = v; if (multi != null) multi.Widget.Enabled = v; });
                        string[] wtv = { "hover", "click" };
                        when = PickerRow(c, "Show previews", new[] { "On hover", "On click" }, SetCfg.Get("window-preview-trigger") == "click" ? 1 : 0, i => { SetCfg.Set("window-preview-trigger", wtv[i], false); return true; }, "Couldn't change when previews appear.");
                        when.Widget.Enabled = SetCfg.GetBool("window-previews", true);
                        multi = Toggle(c, "Only show previews for apps with multiple windows", SetCfg.GetBool("preview-multi-only", true), v => SetCfg.SetBool("preview-multi-only", v));
                        multi.Widget.Enabled = SetCfg.GetBool("window-previews", true);
                    }
                    Note("Previews show an app's open windows from its Dock icon.");
                    break;

                case "menubar":
                    Head("Status bar");
                    c = NewCard();
                    {
                        SetRow auto = null;
                        Toggle(c, "Show status bar", SetCfg.GetBool("bar-show", true), v => { SetCfg.SetBool("bar-show", v); auto.Widget.Enabled = v; TopBar.VisibilityNow(); });
                        auto = Toggle(c, "Automatically hide the status bar", SetCfg.GetBool("bar-autohide", false), v => { SetCfg.SetBool("bar-autohide", v); TopBar.VisibilityNow(); });
                        auto.Widget.Enabled = SetCfg.GetBool("bar-show", true);
                    }
                    Note("With auto-hide, point at the top edge to show the bar.");
                    StatusIconsCard();
                    Head("Date and time");
                    c = NewCard();
                    PickerRow(c, "Clicking the date opens", new[] { "MacDock calendar", "Windows calendar" }, TopBar.ClockOpensWindows ? 1 : 0, i => { SetCfg.SetBool("bar-clock-windows", i == 1); return true; }, "Couldn't change what the date and time opens.");
                    string[] timeKeys = { "clock", "calendar", "both" };
                    PickerRow(c, "Clicking the time opens", new[] { "Clock", "Same as the date", "Clock and calendar" }, Math.Max(0, Array.IndexOf(timeKeys, ClockCities.TimeOpens)), i => { SetCfg.Set("bar-time-opens", timeKeys[i], false); return true; }, "Couldn't change what the time opens.");
                    Head("Readouts and order");
                    SubPageCard("menubar-readouts", "menubar-order");

                    Head("Display and spacing");
                    c = NewCard();
                        { int[] tr = { 0, 2, 4, 6, 8, 10 }; int tc; int.TryParse(SetCfg.Get("bar-reserve-trim"), out tc); int ti = Array.IndexOf(tr, tc); if (ti < 0) ti = 0;
                          PickerRow(c, "Space reserved under the menu bar", tr.Select(v => v == 0 ? "Full bar height" : "Bar height minus " + v + " px").ToArray(), ti, i => { SetCfg.Set("bar-reserve-trim", tr[i].ToString(), false); TopBar.ReserveNow(); return true; }, "Couldn't change the reserved space."); }
                        { var scr = Screen.AllScreens; string cm = SetCfg.Get("bar-monitor"); int mi = 0;
                          for (int k = 0; k < scr.Length; k++) if (string.Equals(scr[k].DeviceName, cm, StringComparison.OrdinalIgnoreCase)) mi = k + 1;
                          var mo = new List<string> { "Main display" };
                          for (int k = 0; k < scr.Length; k++) mo.Add("Display " + (k + 1) + " (" + scr[k].Bounds.Width + "x" + scr[k].Bounds.Height + ")" + (scr[k].Primary ? " - main" : ""));
                          PickerRow(c, "Menu bar and island display", mo.ToArray(), mi, i => { SetCfg.Set("bar-monitor", i == 0 ? "" : scr[i - 1].DeviceName, false); return true; }, "Couldn't change the display."); }
                        { int[] sp = { 0, 2, 4, 6, 8, 10, 14, 18, 24 }; int cur; int.TryParse(SetCfg.Get("bar-spacing"), out cur); int si = Array.IndexOf(sp, cur); if (si < 0) si = 0;
                          PickerRow(c, "Extra spacing between items", sp.Select(v => v == 0 ? "None" : v + " px").ToArray(), si, i => { SetCfg.Set("bar-spacing", sp[i].ToString(), false); return true; }, "Couldn't change the spacing."); }
                    Note("Extra spacing adds room after every item.");

                    Head("Padding");
                    c = NewCard();
                    PadRow(c, "Horizontal padding", "bar-pad-x", TopBar.MinPadX, TopBar.MaxPadX);
                    PadRow(c, "Vertical padding", "bar-pad-y", TopBar.MinPadY, TopBar.MaxPadY);
                    Link(c, "Reset padding", null, () => { SetCfg.Set("bar-pad-x", "0", false); SetCfg.Set("bar-pad-y", "0", false); TopBar.PadNow(); BuildPage(current); });

                    Head("Windows tray icons");
                    c = NewCard();
                    Toggle(c, "Show tray icons in the menu bar", TrayIcons.BarOn, v => { TrayIcons.BarOn = v; });
                    Toggle(c, "Show the tray arrow", TrayIcons.Arrow, v => { TrayIcons.Arrow = v; });
                    Toggle(c, "Fold tray icons into a small handle", TrayIcons.Collapsible, v => { TrayIcons.Collapsible = v; });
                    Toggle(c, "Keep them folded", TrayIcons.Collapsed, v => { TrayIcons.Collapsed = v; });
                    Link(c, "Choose tray icons", TrayIcons.Selected().Count + " shown", () => GoTo("tray", true));
                    Note("Click an icon to use it; scanning briefly opens the tray.");
                    break;

                case "menubar-clock": case "menubar-controls": case "menubar-status": case "menubar-tools": case "menubar-apps":
                    StatusIconsPage(key);
                    break;

                case "menubar-readouts":
                    Head("Show in the menu bar");
                    c = NewCard();
                    Toggle(c, "CPU usage", SetCfg.GetBool("stats-cpu", true), v => SetCfg.SetBool("stats-cpu", v));
                    Toggle(c, "Memory (RAM) usage", SetCfg.GetBool("stats-ram", true), v => SetCfg.SetBool("stats-ram", v));
                    Toggle(c, "Disk usage", SetCfg.GetBool("stats-disk", false), v => SetCfg.SetBool("stats-disk", v));
                    Toggle(c, "Network speed", SetCfg.GetBool("stats-net", false), v => SetCfg.SetBool("stats-net", v));
                    { string[] nmv = { "both", "down", "up" }; int ni = Array.IndexOf(nmv, SetCfg.Get("stats-net-mode") ?? "both"); PickerRow(c, "Network speed shows", new[] { "Download and upload", "Download only", "Upload only" }, ni < 0 ? 0 : ni, i => { SetCfg.Set("stats-net-mode", nmv[i], false); return true; }, "Couldn't change the network display."); }
                    Toggle(c, "Arrows next to network speed", SetCfg.GetBool("stats-net-arrows", true), v => SetCfg.SetBool("stats-net-arrows", v));
                    Toggle(c, "Temperature", SetCfg.GetBool("stats-temp", false), v => SetCfg.SetBool("stats-temp", v));
                    Toggle(c, "Weather as text with the readouts", SetCfg.GetBool("stats-weather", false), v => SetCfg.SetBool("stats-weather", v));
                    Toggle(c, "Use Activity Monitor", SetCfg.GetBool("taskmgr-own", true), v => SetCfg.SetBool("taskmgr-own", v));
                    Note("Click a readout to open Activity Monitor (Windows' Task Manager when the switch is off).");
                    break;

                case "menubar-order":
                    Head("Order of items on the right");
                    c = NewCard();
                    {
                        var names = BarLayout.Names;
                        var order = BarLayout.Order();
                        var posOpts = Enumerable.Range(1, order.Count).Select(n => n == 1 ? "1 (far right)" : n == order.Count ? n + " (leftmost)" : n.ToString()).ToArray();
                        for (int oi = 0; oi < order.Count; oi++)
                        {
                            string oid = order[oi];
                            PickerRow(c, names[oid], posOpts, oi, pos => { BarLayout.Move(oid, pos); BeginInvoke((Action)(() => BuildPage(current))); return true; }, "Couldn't move that item.");
                        }
                        Link(c, "Reset order", null, () => { SetCfg.Set("bar-order", string.Join(",", BarLayout.BarDefaultOrder), false); SetCfg.Set("bar-spacing", "0", false); BuildPage(current); });
                    }
                    Note("Drag icons on the menu bar, or set positions here.");
                    break;

                case "controlcenter":
                    Head("Layout");
                    c = NewCard();
                    Toggle(c, "Show camera, microphone and location use", CcPrivacy.On, v => SetCfg.SetBool("cc-privacy", v));
                    Link(c, "Reset Control Center to default", null, () => { CcLayout.Reset(); if (TopBar.CcHost != null) TopBar.CcHost.CcRefresh(); BeginInvoke((Action)(() => BuildPage("controlcenter"))); });
                    Note("Use \"Edit Controls\" in Control Center to arrange it.");

                    Head("Motion");
                    c = NewCard();
                    Toggle(c, "Animate Control Center icons", SetCfg.GetBool("cc-icon-animation", true), v => SetCfg.SetBool("cc-icon-animation", v));

                    Head("Capture tiles");
                    c = NewCard();
                    Toggle(c, "Screenshot tile", ScreenCapture.TileShot, v => Panels.CcSetMember("shot", v));
                    Toggle(c, "Screen record tile", ScreenCapture.TileRec, v => Panels.CcSetMember("rec", v));
                    Note("Choose which capture tiles appear in Control Center.");

                    Head("File Share");
                    c = NewCard();
                    Toggle(c, "Send and receive with phones and computers", PhoneShareServer.Enabled, v => { PhoneShareServer.Enabled = v; Panels.CcSetMember("iphone", v); });
                    Link(c, "Open File Share", null, () => ShareCard.Open(null));
                    Note("Shares over the same Wi-Fi by code or address; not AirDrop.");
                    c = NewCard();
                    FolderRows(c, "received files", PhoneShareServer.ChosenDir, PhoneShareServer.DefaultDir, PhoneShareServer.ChooseDir, PhoneShareServer.ResetDir, () =>
                    {
                        try { string d = PhoneShareServer.ChosenDir; System.IO.Directory.CreateDirectory(d); System.Diagnostics.Process.Start("explorer.exe", "\"" + d + "\""); }
                        catch (Exception ex) { Program.Log(ex); }
                    });

                    Head("Screen Mirroring");
                    c = NewCard();
                    Toggle(c, "Screen Mirroring tile", Panels.CcHas("cast"), v => Panels.CcSetMember("cast", v));
                    Note("Adds a tile to connect wireless (Miracast) displays.");
                    break;

                case "island":
                    IslandPage();
                    break;
                case "island-widgets": IslandWidgetsPage(); break;
                case "island-nowplaying": IslandNowPlayingPage(); break;
                case "island-alerts": IslandAlertsPage(); break;
                case "island-popups": IslandPopupsPage(); break;
                case "island-gestures": IslandGesturesPage(); break;
                case "island-internet": InternetSettings(); break;
                case "island-siri": SiriSettings(); break;
                case "island-advanced": IslandAdvancedPage(); break;

                case "capture": CapturePage(); break;
                case "dictation": DictationPage(); break;
                case "dictation-engine": DictationEnginePage(); break;
                case "dictation-advanced": DictationAdvancedPage(); break;
                case "phone": PhonePage(); break;
                case "screensaver": ScreensaverPage(); break;

                case "widgets":
                    WidgetsPage();
                    break;
                case "widgets-gallery": WidgetGalleryPage(); break;
                case "widgets-data": WidgetDataSettings(); break;
                case "capture-recording": RecordingPage(); break;
                case "screensaver-standby": StandByPage(); break;
                case "screensaver-media": SaverMediaPage(); break;
                case "sys-display-sound": case "sys-network-wifi": case "sys-network-bluetooth": case "sys-network-advanced": case "sys-notif-apps": case "sys-privacy-permissions": case "sys-apps-startup": case "sys-apps-installed":
                    SysSubPage(key);
                    break;

                case "shortcuts":
                    Head("Apps and system");
                    c = NewCard();
                    HotkeyRow(c, "Search (Spotlight)", "hotkey-spotlight", HotkeyHook.DefaultSpotlight);
                    HotkeyRow(c, "Launchpad", "hotkey-launchpad", HotkeyHook.DefaultLaunchpad);
                    Info(c, "Lock screen", "Win + L");
                    Toggle(c, "Calculator key opens Calculator", CalculatorKey.On, v => { SetCfg.SetBool("calculator-key", v); CalculatorKey.Apply(); });
                    Note("Click a shortcut, then press keys with Win, Ctrl, Alt or Shift.");
                    Head("Emoji");
                    c = NewCard();
                    HotkeyRow(c, "Emoji & Symbols", EmojiKeys.CfgKey, EmojiKeys.Default);
                    Toggle(c, "Apple-style emoji in MacDock", EmojiFont.InText, v => EmojiFont.InText = v);
                    Toggle(c, "Suggest emoji while typing", EmojiSuggest.On, v => EmojiSuggest.On = v);
                    Note("Type : and two letters. Apps that share no text can't show it; passwords are skipped.");
                    c = NewCard();
                    Toggle(c, "Online GIFs", GifCfg.On, v => { if (v) MacBox.Show(this, GifCfg.Notice, "Online GIFs"); GifCfg.On = v; });
                    Note("From Wikimedia Commons, no key needed. They load only while the GIF tab is open.");
                    Note("Emoji are Google's Noto Color Emoji (SIL OFL); Apple's font can't be bundled.");
                    Head("Trackpad gestures");
                    SubPageCard("touchpad");
                    break;

                case "touchpad": TouchpadGesturesPage(); break;

                case "launchpad":
                    Head("Appearance");
                    c = NewCard();
                    PickerRow(c, "Launchpad style", new[] { "Applications panel", "Classic", "Full screen" }, Array.IndexOf(new[] { "panel", "classic", "fullscreen" }, MissionControl.StyleName), i => { string s = new[] { "panel", "classic", "fullscreen" }[i]; SetCfg.Set("launchpad-style", s, false); return MissionControl.StyleName == s; }, "Couldn't change the Launchpad style.");
                    Note("Applications panel: a glass panel over the desktop with categories and a Grid or List view (the \"...\" button). Right-click an app to change its category. Classic: the earlier centred panel. Full screen: pages of large icons, as in older macOS; hold an icon to rearrange or remove.");
                    c = NewCard();
                    Toggle(c, "Hover animation", MissionControl.HoverSetting, v => SetCfg.SetBool("launchpad-hover", v));
                    Note("Icons lift under the pointer. Off: a plain highlight.");
                    Head("Folders");
                    c = NewCard();
                    Toggle(c, "Show folders in Launchpad", LaunchpadFolders.Shown, v => { SetCfg.SetBool("launchpad-folders", v); MissionControl.FoldersChanged(); });
                    Note("Right-click a folder or app in Launchpad to hide it.");
                    List<string> hiddenFolders = LaunchpadFolders.Names().Where(LaunchpadFolders.IsHidden).ToList();
                    if (hiddenFolders.Count > 0)
                    {
                        Head("Hidden folders");
                        c = NewCard();
                        foreach (string name in hiddenFolders)
                        {
                            string folder = name;
                            Link(c, folder, "Unhide", () => { LaunchpadFolders.SetHidden(folder, false); MissionControl.FoldersChanged(); BeginInvoke((Action)(() => { if (current == "launchpad") BuildPage(current); })); });
                        }
                    }
                    Head("Open now");
                    c = NewCard();
                    Link(c, "Launchpad (all apps)", null, () => MissionControl.Toggle(true));
                    Head("Related settings");
                    c = NewCard();
                    Link(c, "Launchpad shortcut", null, () => GoTo("shortcuts", true));
                    Link(c, "Launchpad button in the Dock", null, () => GoTo("dock", true));
                    break;

                case "icons":
                    Head("Icon style");
                    c = NewCard();
                    Toggle(c, "Use original app icons", SetCfg.GetBool("original-icons", false), v => { SetCfg.SetBool("original-icons", v); IconChoice.Changed(); });
                    Toggle(c, "Use macOS-style icons", SetCfg.GetBool("icons", true), v => SetCfg.SetBool("icons", v));
                    RestartRow(c);
                    Note("On: apps show their own icons instead of MacDock's.");
                    Head("Custom icon pack");
                    c = NewCard();
                    Info(c, "Installed icons", IconPack.CustomPackCount() + " in custom-pack");
                    Link(c, "Install icon pack from folder...", null, () =>
                    {
                        using (var fd = new MacFolderDialog { Description = "Choose a folder of icons (PNG, ICO or ICNS named after each app)" })
                            if (fd.ShowDialog(this) == DialogResult.OK) InstallIconPack(fd.SelectedPath);
                    });
                    Link(c, "Install icon pack from .zip...", null, () =>
                    {
                        using (var od = new MacOpenDialog { Title = "Choose an icon pack", Filter = "Zip archive (*.zip)|*.zip" })
                            if (od.ShowDialog(this) == DialogResult.OK) InstallIconPack(od.FileName);
                    });
                    Link(c, "Open custom pack folder", null, () => { try { Directory.CreateDirectory(IconPack.CustomDir); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } SetUi.OpenTarget(IconPack.CustomDir); });
                    Link(c, "Remove custom pack", null, () => { IconPack.RemovePack(); IconChoice.Changed(); BuildPage("icons"); });
                    Note("One image per app, named like the app (Chrome.png).");
                    Head("macOS icon downloads");
                    c = NewCard();
                    Field(c, "macosicons.com API key", SetCfg.Get("macosicons-key"), null, true, v => SetCfg.Set("macosicons-key", v.Length == 0 ? null : v, true));
                    Link(c, "Find macOS icons for Dock apps...", null, () => IconFetcher.FindIcons(DockForm.Instance.AppsWithoutMacIcon()));
                    Link(c, "Open icons folder", null, () => { try { Directory.CreateDirectory(AppPaths.IconsDir); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } SetUi.OpenTarget(AppPaths.IconsDir); });
                    break;

                case "sys-personal":
                    BuildSystemLinks(key);
                    break;

                case "sys-files":
                    Head("File Explorer");
                    c = NewCard();
                    Toggle(c, "Show file name extensions", SetUi.RegInt(Advanced, "HideFileExt", 1) == 0, v => { SetUi.RegSet(Advanced, "HideFileExt", v ? 0 : 1); SetUi.BroadcastSettingChange("ShellState"); });
                    Toggle(c, "Show hidden files and folders", SetUi.RegInt(Advanced, "Hidden", 2) == 1, v => { SetUi.RegSet(Advanced, "Hidden", v ? 1 : 2); SetUi.BroadcastSettingChange("ShellState"); });
                    Note("Press F5 in open Explorer windows to update them.");
                    Head("More");
                    c = NewCard();
                    Link(c, "Folder options", null, () => Process.Start("control.exe", "folders"));
                    Open(c, "Open This PC", "shell:MyComputerFolder");
                    break;

                case "sys-about":
                    Head("This PC");
                    c = NewCard();
                    Info(c, "Device name", Environment.MachineName);
                    Info(c, "User", Environment.UserName);
                    Info(c, "Windows", Environment.OSVersion.VersionString);
                    Info(c, "System type", Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit");
                    Info(c, "Processors", Environment.ProcessorCount.ToString());
                    Head("More");
                    c = NewCard();
                    Open(c, "About (Windows Settings)", "ms-settings:about");
                    Link(c, "Task Manager", "Ctrl + Shift + Esc", () => Process.Start("taskmgr.exe"));
                    break;

                case "about":
                    Head("About MacDock");
                    c = NewCard();
                    Info(c, "Credits", null).Sub = Credits.Line; // under the title, wrapped, so it is never cut off
                    Link(c, "What's New...", null, () => WhatsNewForm.Open());
                    Link(c, "Welcome tour...", null, () => OnboardingForm.Open());
                    Head("Follow us");
                    c = NewCard();
                    foreach (string[] l in Credits.Links) { string u = l[1]; Link(c, l[0], null, () => SetUi.OpenTarget(u)); }
                    break;

                default:
                    BuildSystemLinks(key);
                    break;
            }
        }

        // ----- search -----

        sealed class Hit { public string Page, PageName, Section, Label, Note = ""; public int Rank; }
        List<Hit> index;
        Hit firstHit, pendingHit;
        string beforeSearch = "general";
        bool resettingSearch;

        string Query { get { return searchPlaceholder ? "" : search.Text.Trim(); } }

        static readonly string[] OwnPages = { "general", "appearance", "icons", "windows-apps", "windows-quicklook", "windows-stage", "windows-minimize", "windows-previews", "widgets-gallery", "widgets-data", "capture-recording", "screensaver-standby", "screensaver-media", "menubar-clock", "menubar-controls", "menubar-status", "menubar-tools", "menubar-apps", "menubar-readouts", "menubar-order", "wallpaper", "wallpaper-online", "wallpaper-aerial", "wallpaper-credits", "wallpaper-auto", "wallpaper-location", "dock", "windows", "launchpad", "widgets", "capture", "dictation", "dictation-engine", "dictation-advanced", "screensaver", "menubar", "tray", "island", "island-widgets", "island-nowplaying", "island-alerts", "island-popups", "island-gestures", "island-internet", "island-siri", "island-advanced", "phone", "controlcenter", "touchpad", "shortcuts", "advanced", "about", "profile", "sys-files", "sys-about" };

        // Rows of the Windows pages that are built from live queries, listed here so searching never has to run those queries.
        static readonly string[] LiveRows = {
            "sys-network-wifi|Wi-Fi networks|Wi-Fi networks", "sys-network-wifi|Saved networks|Saved networks", "sys-network-bluetooth|Bluetooth devices|Bluetooth devices", "sys-network-advanced|Hotspot and VPN|Mobile hotspot", "sys-network-advanced|Hotspot and VPN|VPN", "sys-network-advanced|Connections|IP and DNS", "sys-network-advanced|Connections|Data usage", "sys-network-advanced|Proxy|Proxy",
            "sys-display|Display & Sound|HDR", "sys-display|Display & Sound|Resolution", "sys-display|Display & Sound|Refresh rate", "sys-display|Display & Sound|Orientation", "sys-display|Display & Sound|Multiple displays", "sys-display-sound|Sound devices|Input volume", "sys-display-sound|Sound devices|Output device", "sys-display-sound|App volume|App volume", "sys-display-sound|Sound options|Mono audio",
            "sys-power|Power & Battery|Lid close action", "sys-power|Power & Battery|Power button action", "sys-power|Power & Battery|Hibernate",
            "sys-personal|Personalization|Taskbar auto-hide", "sys-personal|Personalization|Taskbar alignment", "sys-personal|Personalization|Hidden files",
            "sys-notif|Notifications & Focus|Do Not Disturb", "sys-notif|Notifications & Focus|Notification sounds", "sys-notif-apps|Apps|App notifications",
            "sys-input|Keyboard, Mouse & Touchpad|Key repeat rate", "sys-input|Keyboard, Mouse & Touchpad|On-screen keyboard", "sys-input|Keyboard, Mouse & Touchpad|Pointer speed", "sys-input|Keyboard, Mouse & Touchpad|Scroll lines", "sys-input|Keyboard, Mouse & Touchpad|Touchpad", "sys-input|Keyboard, Mouse & Touchpad|Tap to click",
            "sys-system|Storage & System|Storage Sense", "sys-system|Storage & System|Empty Recycle Bin", "sys-system|Storage & System|Clipboard history", "sys-system|Storage & System|Game Mode", "sys-system|Storage & System|Snap layouts",
            "sys-apps-startup|Start with Windows|Startup apps", "sys-apps-installed|Installed apps (click to uninstall)|Uninstall apps", "sys-time|Time & Language|24-hour clock", "sys-update|Windows Update|Pause updates", "sys-accounts|Accounts|Dynamic lock",
            "sys-privacy-permissions|Camera|Camera access", "sys-privacy-permissions|Microphone|Microphone access", "sys-privacy-permissions|Location|Location access", "sys-privacy|Privacy & Security|Firewall", "sys-privacy|Privacy & Security|Defender quick scan",
            "sys-access|Accessibility|Magnifier", "sys-access|Accessibility|Narrator", "sys-access|Accessibility|Sticky keys", "sys-access|Accessibility|Filter keys", "sys-access|Accessibility|Visual alerts",
            "sys-devices|Devices|Printers and scanners", "sys-devices|Devices|Eject USB", "sys-devices|Devices|AutoPlay",
            "sys-display|Display|Brightness", "sys-display|Display|External monitor brightness", "sys-display|Display|Link all displays", "sys-display|Display|Show a slider per display", "sys-display|Display|Brightness pop-up", "sys-display|Display|Night light", "sys-display|Sound|Output volume", "sys-display|Sound|Mute",
            "sys-network|Wireless|Wi-Fi", "sys-network|Wireless|Bluetooth", "sys-network|Wireless|Airplane mode",
            "sys-power|Battery|Battery level", "sys-power|Battery|Turn on Battery Saver automatically", "sys-power|Power mode|Power mode",
            "sys-power|Screen and sleep|Turn screen off - plugged in", "sys-power|Screen and sleep|Sleep - plugged in",
            "sys-power|Power|Sleep", "sys-power|Power|Lock screen", "sys-power|Power|Restart...", "sys-power|Power|Shut down...",
            "sys-personal|Appearance|Dark mode", "sys-personal|Appearance|Transparency effects" };

        // Built from the pages themselves (once per window), so a newly added setting is searchable without extra bookkeeping.
        // One page per timer tick: all of them at once froze the dock for seconds. The pages are real controls, so
        // this cannot move to another thread.
        System.Windows.Forms.Timer indexTimer;
        List<Hit> indexing;
        int indexAt;
        Stopwatch indexClock;

        void StartIndex()
        {
            if (indexTimer == null) { indexTimer = new System.Windows.Forms.Timer { Interval = 15 }; indexTimer.Tick += (s, e) => IndexStep(); }
            if (indexTimer.Enabled) return;
            indexing = new List<Hit>(); indexAt = 0; indexClock = Stopwatch.StartNew();
            indexTimer.Start();
        }

        void IndexStep()
        {
            // left the search page (or closed): building more would replace the page now showing
            if (IsDisposed || current != "search") { indexTimer.Stop(); return; }
            if (indexAt < OwnPages.Length)
            {
                string page = OwnPages[indexAt++];
                ClearBody();
                current = page;
                try { FillPage(page); }
                catch (Exception ex) { Program.Log(ex); }
                string section = "";
                var last = new List<Hit>();
                foreach (Control ctl in flow)
                {
                    var card = ctl as SetCard;
                    if ((ctl.Tag as string) == "head") { section = ctl.Text; last.Clear(); }
                    else if (card != null)
                    {
                        last.Clear();
                        foreach (SetRow r in card.Rows) last.Add(new Hit { Page = page, PageName = TitleOf(page), Section = section, Label = r.Label, Note = r.Sub });
                        indexing.AddRange(last.Where(h => !card.Rows.Any(r => r.Label == h.Label && r.Icon != null))); // sub-page rows are indexed on their own page
                    }
                    else if (ctl is Label) { foreach (Hit h in last) h.Note += " " + ctl.Text; }
                    else if (ctl is SetAvatarGrid) indexing.Add(new Hit { Page = page, PageName = TitleOf(page), Section = section, Label = section });
                }
                ClearBody();
                current = "search";
                return;
            }
            indexTimer.Stop();
            foreach (string row in LiveRows)
            {
                string[] p = row.Split('|');
                indexing.Add(new Hit { Page = p[0], PageName = TitleOf(p[0]), Section = p[1], Label = p[2] });
            }
            foreach (string[] p in SystemPages)
            {
                bool live = p[0] == "sys-display" || p[0] == "sys-network" || p[0] == "sys-power" || p[0] == "sys-personal";
                for (int i = 3; i < p.Length; i++)
                    indexing.Add(new Hit { Page = p[0], PageName = p[1], Section = live ? "More..." : p[1], Label = p[i].Substring(0, p[i].IndexOf('|')) });
            }
            index = indexing; indexing = null;
            Program.Log("SET search index " + index.Count + " entries in " + indexClock.ElapsedMilliseconds + " ms, one page per tick");
            ApplySearch();
        }

        static bool HasAll(string text, string[] words)
        {
            foreach (string w in words) if (text.IndexOf(w, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        // Best matches first: the label itself, then section / category names, then the description under the card.
        List<Hit> FindHits(string q)
        {
            string[] words = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var hits = new List<Hit>();
            foreach (Hit h in index)
            {
                string named = h.Label + " " + h.Section + " " + h.PageName;
                if (HasAll(h.Label, words)) h.Rank = 0;
                else if (HasAll(named, words)) h.Rank = 1;
                else if (HasAll(named + " " + h.Note, words)) h.Rank = 2;
                else continue;
                hits.Add(h);
            }
            if (hits.Any(h => h.Rank < 2)) hits.RemoveAll(h => h.Rank == 2); // description matches only when nothing is named that way
            return hits.OrderBy(h => h.Rank).ToList(); // stable: page order is kept inside a rank
        }

        readonly System.Windows.Forms.Timer searchTimer = new System.Windows.Forms.Timer { Interval = 40 };

        void FlushSearch()
        {
            if (!searchTimer.Enabled) return;
            searchTimer.Stop();
            if (!searchPlaceholder) ApplySearch();
        }

        void ApplySearch()
        {
            searchHost.Invalidate();
            if (Query.Length == 0)
            {
                if (current != "search") return;
                side.Filter(null);
                GoTo(beforeSearch, false);
                return;
            }
            if (current != "search") beforeSearch = current;
            HideFade();
            SendMessage(viewport.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero); // WM_SETREDRAW off: build without flicker
            try { side.Selected = null; BuildPage("search"); }
            finally { SendMessage(viewport.Handle, 0x000B, (IntPtr)1, IntPtr.Zero); viewport.Invalidate(true); }
            Invalidate(new Rectangle(SideW, 0, Width - SideW, TopH));
        }

        void BuildSearch()
        {
            const int Max = 60;
            if (index == null) { firstHit = null; side.Filter(null); Note("Searching…"); Relayout(); StartIndex(); return; }
            string q = Query;
            List<Hit> hits = FindHits(q);
            side.Filter(new HashSet<string>(hits.Select(h => ParentOf(h.Page))));
            firstHit = hits.Count > 0 ? hits[0] : null;
            if (hits.Count == 0)
            {
                Head("No results");
                Note("No settings match your search. Press Esc to clear.");
            }
            else
                foreach (var group in hits.Take(Max).GroupBy(h => h.Page))
                {
                    Head(ParentOf(group.Key) == group.Key ? group.First().PageName : TitleOf(ParentOf(group.Key)) + "  \u203a  " + group.First().PageName);
                    SetCard c = NewCard();
                    foreach (Hit h in group)
                    {
                        Hit hit = h;
                        Link(c, h.Label, h.Section == h.Label || h.Section == h.PageName ? null : h.Section, () => BeginInvoke((Action)(() => OpenHit(hit))));
                    }
                }
            if (hits.Count > Max) Note((hits.Count - Max) + " more results. Type more to narrow them down.");
            Relayout();
        }

        void OpenHit(Hit hit)
        {
            pendingHit = hit;
            GoTo(hit.Page, true);
        }

        void ResetSearch()
        {
            if (Query.Length == 0) return;
            resettingSearch = true;
            searchPlaceholder = !search.Focused;
            search.Text = searchPlaceholder ? "Search" : "";
            search.ForeColor = searchPlaceholder ? SetUi.Dim : SetUi.Text;
            resettingSearch = false;
            side.Filter(null);
            searchHost.Invalidate();
        }

        // Scrolls a freshly built page to the row a search result pointed at, and flashes it.
        void FocusPendingHit()
        {
            Hit hit = pendingHit;
            if (hit == null || hit.Page != current) return;
            string section = "";
            Control target = null;
            SetRow row = null;
            foreach (Control ctl in flow)
            {
                if ((ctl.Tag as string) == "head")
                {
                    section = ctl.Text;
                    if (section == hit.Section && target == null) target = ctl; // fallback: picture grids, live values
                    continue;
                }
                var card = ctl as SetCard;
                if (card == null || section != hit.Section) continue;
                row = card.Rows.FirstOrDefault(r => r.Label == hit.Label);
                if (row != null) { target = card; break; }
            }
            if (target == null) return;
            pendingHit = null;
            scroll = Math.Max(0, row != null ? target.Top + row.Top - viewport.Height / 3 : target.Top - 6);
            ApplyScroll();
            Kin.Jump(scroll);
            if (row == null) return;
            row.Highlight = true;
            var t = new System.Windows.Forms.Timer { Interval = 2500 };
            t.Tick += (s, e) => { t.Dispose(); if (!row.IsDisposed) { row.Highlight = false; row.Invalidate(true); } };
            t.Start();
        }

        void BuildSystemLinks(string key)
        {
            SetCard c;
            foreach (string[] p in SystemPages)
            {
                if (p[0] != key) continue;
                if (key == "sys-personal")
                {
                    Head("Appearance");
                    c = NewCard();
                    Toggle(c, "Dark mode", SetUi.RegInt(Personalize, "AppsUseLightTheme", 1) == 0, v =>
                    {
                        SetUi.RegSet(Personalize, "AppsUseLightTheme", v ? 0 : 1);
                        SetUi.RegSet(Personalize, "SystemUsesLightTheme", v ? 0 : 1);
                        SetUi.BroadcastSettingChange("ImmersiveColorSet");
                        if (SetUi.ThemeSetting() == "system") ReapplyTheme();
                    });
                    Toggle(c, "Transparency effects", SetUi.RegInt(Personalize, "EnableTransparency", 1) == 1, v =>
                    {
                        SetUi.RegSet(Personalize, "EnableTransparency", v ? 1 : 0);
                        SetUi.BroadcastSettingChange("ImmersiveColorSet");
                    });
                }
                statusNote = null;
                bool live = key == "sys-display" || key == "sys-network" || key == "sys-power" || key == "sys-personal";
                if (key == "sys-display") { DisplayControls(); sysReady = false; }
                else if (key == "sys-network") { NetworkControls(); sysReady = false; }
                else if (key == "sys-power") PowerControls();
                else if (key == "sys-personal")
                {
                    Head("Wallpaper");
                    c = NewCard();
                    Link(c, "Choose a wallpaper...", null, () => GoTo("wallpaper", true));
                }
                SysPanel(key);
                Head(live ? "More..." : p[1]);
                c = NewCard();
                for (int i = 3; i < p.Length; i++)
                {
                    int bar = p[i].IndexOf('|');
                    Open(c, p[i].Substring(0, bar), p[i].Substring(bar + 1));
                }
                if (key == "sys-power")
                {
                    Head("Power");
                    c = NewCard();
                    Link(c, "Sleep", null, () => Application.SetSuspendState(PowerState.Suspend, false, false));
                    Link(c, "Lock screen", "Win + L", Saver.Lock);
                    Link(c, "Restart...", null, Confirm("Restart this PC now?", () => Process.Start("shutdown", "/r /t 0")));
                    Link(c, "Shut down...", null, Confirm("Shut down this PC now?", () => Process.Start("shutdown", "/s /t 0")));
                }
                return;
            }
        }
    }
}
