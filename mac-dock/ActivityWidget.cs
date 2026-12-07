// Task Manager widget, after the macOS Activity Monitor widgets: rolling CPU (user / system), memory pressure, network
// and disk graphs on live glass, in a small and a medium size, with a second view listing the top processes (End process
// asks first). Samples only while the dock or the panel is on screen. Kernel calls, interface counters and Windows
// performance counters only. Written for C# 5.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class ActivityData
    {
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)] struct MemStat { public uint Len, Load; public ulong TotPhys, AvailPhys, TotPage, AvailPage, TotVirt, AvailVirt, AvailExt; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStat m);

        public const int Points = 40;
        public static readonly float[] User = new float[Points], Sys = new float[Points], Mem = new float[Points],
            Down = new float[Points], Up = new float[Points], Read = new float[Points], Write = new float[Points];
        public static ulong MemTotal, MemUsed, Committed;
        public static int Count;                    // samples taken; changes when there is something new to draw

        static long pIdle, pKernel, pUser;
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static long last = -10000;

        static readonly object io = new object();   // guards the counters read on the thread pool
        static int reading;
        static float down, up, read, write;
        static long rx, tx; static long netAt = -1;
        static PerformanceCounter readCounter, writeCounter; static bool noDisk;
        public static bool DiskMissing { get { return noDisk; } }

        // UI thread. At most once per 0.9 s, however many callers ask.
        public static void Sample()
        {
            long now = clock.ElapsedMilliseconds;
            if (now - last < 900) return;
            last = now;
            float u = 0, s = 0, m = 0;
            long i, k, us;
            if (GetSystemTimes(out i, out k, out us))
            {
                long total = (k - pKernel) + (us - pUser); // kernel time includes idle
                if (pKernel != 0 && total > 0)
                {
                    u = Clamp((float)(us - pUser) / total);
                    s = Clamp((float)((k - pKernel) - (i - pIdle)) / total);
                }
                pIdle = i; pKernel = k; pUser = us;
            }
            var ms = new MemStat(); ms.Len = (uint)Marshal.SizeOf(typeof(MemStat));
            if (GlobalMemoryStatusEx(ref ms))
            {
                m = ms.Load / 100f; MemTotal = ms.TotPhys; MemUsed = ms.TotPhys - ms.AvailPhys; Committed = ms.TotPage - ms.AvailPage;
            }
            Push(User, u); Push(Sys, s); Push(Mem, m);
            Push(Down, down); Push(Up, up); Push(Read, read); Push(Write, write);
            Count++;
            // Interface and disk counters can take milliseconds (seconds the first time): off the UI thread.
            if (Interlocked.CompareExchange(ref reading, 1, 0) == 0)
                ThreadPool.QueueUserWorkItem(_ => { try { ReadIo(); } finally { reading = 0; } });
        }

        static void ReadIo()
        {
            lock (io)
            {
                try
                {
                    long r = 0, t = 0;
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                        var st = ni.GetIPv4Statistics(); r += st.BytesReceived; t += st.BytesSent;
                    }
                    long at = clock.ElapsedMilliseconds;
                    double secs = (at - netAt) / 1000.0;
                    if (netAt >= 0 && secs > 0.2) { down = (float)Math.Max(0, (r - rx) / secs); up = (float)Math.Max(0, (t - tx) / secs); }
                    rx = r; tx = t; netAt = at;
                }
                catch (Exception e) { Program.Log(e); }
                if (noDisk) return;
                try
                {
                    if (readCounter == null)
                    {
                        readCounter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
                        writeCounter = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", true);
                    }
                    read = Math.Max(0, readCounter.NextValue()); write = Math.Max(0, writeCounter.NextValue());
                }
                catch (Exception e) { noDisk = true; Program.Log("Task Manager: disk counters are not available: " + e.Message); }
            }
        }

        // The widget was switched off.
        public static void Release()
        {
            if (readCounter == null && netAt < 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (io)
                {
                    if (readCounter != null) readCounter.Dispose();
                    if (writeCounter != null) writeCounter.Dispose();
                    readCounter = writeCounter = null; netAt = -1; down = up = read = write = 0;
                }
            });
        }

        static float Clamp(float f) { return f < 0 ? 0 : f > 1 ? 1 : f; }
        static void Push(float[] h, float v) { Array.Copy(h, 1, h, 0, h.Length - 1); h[h.Length - 1] = v; }
    }

    sealed class ProcRow
    {
        public int Pid; public string Name; public float Cpu; public long Memory, Born; public bool Protected;
    }

    static class ProcessList
    {
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);

        static readonly string[] Critical = { "System", "Idle", "Registry", "Secure System", "Memory Compression", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "dwm", "fontdrvhost" };

        // Creation time and total CPU time, without the exceptions Process throws for system processes.
        static bool Times(int pid, out long born, out long busy)
        {
            born = busy = 0;
            IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return false;
            long x, k, u;
            bool ok = GetProcessTimes(h, out born, out x, out k, out u);
            Native.CloseHandle(h);
            busy = k + u;
            return ok;
        }

        // "before": CPU time per process at the last reading, taken at "beforeAt" (DateTime ticks); both are updated.
        public static List<ProcRow> Read(Dictionary<int, long> before, ref long beforeAt)
        {
            var rows = new List<ProcRow>();
            var seen = new Dictionary<int, long>();
            long now = DateTime.UtcNow.Ticks, span = (now - beforeAt) * Environment.ProcessorCount;
            int me, session;
            using (Process self = Process.GetCurrentProcess()) { me = self.Id; session = self.SessionId; }
            foreach (Process p in Process.GetProcesses())
                using (p)
                    try
                    {
                        if (p.Id == 0) continue;
                        var r = new ProcRow { Pid = p.Id, Name = p.ProcessName, Memory = p.WorkingSet64 };
                        long busy, was;
                        bool known = Times(r.Pid, out r.Born, out busy);
                        if (known)
                        {
                            seen[r.Pid] = busy;
                            if (before.TryGetValue(r.Pid, out was) && span > 0) r.Cpu = Math.Max(0, Math.Min(1, (float)(busy - was) / span));
                        }
                        r.Protected = !known || r.Pid <= 4 || r.Pid == me || p.SessionId != session || Critical.Contains(r.Name, StringComparer.OrdinalIgnoreCase);
                        rows.Add(r);
                    }
                    catch (InvalidOperationException) { } // it ended meanwhile
            before.Clear(); foreach (var kv in seen) before[kv.Key] = kv.Value;
            beforeAt = now;
            return rows;
        }

        // Ends exactly the process that was listed (same id and start time), never MacDock itself. Null, or what went wrong.
        public static string End(ProcRow r)
        {
            if (r.Protected) return "This process is protected.";
            try
            {
                using (Process p = Process.GetProcessById(r.Pid))
                {
                    long born, busy;
                    using (Process self = Process.GetCurrentProcess()) if (self.Id == p.Id) return "MacDock can't end itself.";
                    if (!Times(r.Pid, out born, out busy) || born != r.Born) return "That process has already ended.";
                    p.Kill();
                }
                return null;
            }
            catch (ArgumentException) { return "That process has already ended."; }
            catch (Exception e) { Program.Log(e); return "Windows didn't allow ending " + r.Name + "."; }
        }
    }

    sealed class ActivityWidget : DockWidget, IWidgetMenu
    {
        public static readonly Color UserBlue = Color.FromArgb(10, 132, 255), SysRed = Color.FromArgb(255, 69, 58),
            Green = Color.FromArgb(48, 209, 88), Yellow = Color.FromArgb(255, 214, 10);

        public override string Id { get { return "activity"; } }
        public override string Name { get { return "Task Manager"; } }
        public override string Category { get { return "System"; } }
        public override string Desc { get { return "Live CPU, memory, network and disk graphs in two sizes, with the top processes. Click to open."; } }
        public override bool DefaultOn { get { return true; } }
        public override bool HasPanel { get { return false; } }
        public override bool Click() { ActivityPanel.Toggle(Widgets.LastAnchor); return true; }
        public override string Sig() { return ActivityData.Count.ToString(); }
        public override void Tick() { if (DockForm.Instance != null && DockForm.Instance.Visible) ActivityData.Sample(); }
        public override void Removed() { ActivityPanel.CloseOpen(); ActivityData.Release(); }

        public void Menu(List<MenuEntry> list)
        {
            Point at = Widgets.LastAnchor;
            list.Add(MenuEntry.Item("Open Task Manager", null, () => ActivityPanel.Open(at)));
            var small = MenuEntry.Item("Small", null, () => { ActivityPanel.SetSmall(true); ActivityPanel.Open(at); });
            var medium = MenuEntry.Item("Medium", null, () => { ActivityPanel.SetSmall(false); ActivityPanel.Open(at); });
            small.Checked = ActivityPanel.Small; medium.Checked = !ActivityPanel.Small;
            list.Add(small); list.Add(medium);
            list.Add(MenuEntry.Sep());
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(48, 48, 54), Color.FromArgb(20, 20, 24));
            int n = ActivityData.Points - 1;
            int pct = (int)Math.Round((ActivityData.User[n] + ActivityData.Sys[n]) * 100);
            Txt(g, "CPU", s * 0.12f, FontStyle.Bold, Color.FromArgb(160, 255, 255, 255), new RectangleF(s * 0.14f, s * 0.1f, s * 0.5f, s * 0.18f), StringAlignment.Near, StringAlignment.Center, null);
            Txt(g, pct + "%", s * 0.15f, FontStyle.Bold, Color.White, new RectangleF(s * 0.4f, s * 0.09f, s * 0.47f, s * 0.2f), StringAlignment.Far, StringAlignment.Center, null);
            const int bars = 10;
            float x0 = s * 0.14f, w = s * 0.72f, step = w / bars, bw = step * 0.66f, bottom = s * 0.86f, h = s * 0.50f;
            for (int i = 0; i < bars; i++)
            {
                int k = ActivityData.Points - bars + i;
                float x = x0 + i * step, sh = h * ActivityData.Sys[k], uh = h * ActivityData.User[k];
                using (var b = new SolidBrush(Color.FromArgb(34, 255, 255, 255))) g.FillRectangle(b, x, bottom - h, bw, h);
                using (var b = new SolidBrush(SysRed)) g.FillRectangle(b, x, bottom - sh, bw, Math.Max(1.5f, sh));
                using (var b = new SolidBrush(UserBlue)) g.FillRectangle(b, x, bottom - sh - uh, bw, uh);
            }
        }
    }

    // The widget itself: a glass card above the dock. Never takes focus; closes on a click elsewhere.
    sealed class ActivityPanel : Form
    {
        static ActivityPanel open; static DateTime closedAt = DateTime.MinValue;
        public static bool Small { get { return SetCfg.Get("activity-size") == "small"; } }

        public static void SetSmall(bool small)
        {
            SetCfg.Set("activity-size", small ? "small" : "medium", false);
            if (open != null) open.Resized();
        }

        public static void Toggle(Point anchor)
        {
            if (open != null) { open.Leave(); return; }
            if ((DateTime.UtcNow - closedAt).TotalMilliseconds < 300) return; // the press that closed it was this click
            Open(anchor);
        }

        public static void Open(Point anchor)
        {
            if (open != null) return;
            ActivityData.Sample();
            open = new ActivityPanel(anchor);
            open.Show();
        }

        public static void CloseOpen() { if (open != null) open.Close(); }

        const double OpenMs = 200, CloseMs = 120, SizeMs = 240, ScrollMs = 320;
        readonly float sc; readonly Point anchor;
        readonly FrameTimer anim;
        readonly System.Windows.Forms.Timer second = new System.Windows.Forms.Timer { Interval = 1000 }, poll = new System.Windows.Forms.Timer { Interval = 40 };
        readonly Stopwatch opened = new Stopwatch(), scrolled = Stopwatch.StartNew(), sized = new Stopwatch(), leaving = new Stopwatch();
        readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
        Surface surface; Bitmap backdrop; Rectangle backdropRect;
        Rectangle target, from;
        int seen;
        bool processes, byMemory;
        List<ProcRow> list; ProcRow confirm; string note; DateTime noteAt;
        readonly Dictionary<int, long> before = new Dictionary<int, long>(); long beforeAt; // used by one reader at a time
        int listing; int ticks;

        ActivityPanel(Point anchorAbove)
        {
            anchor = anchorAbove;
            sc = Math.Max(1f, Dpi.Of(new Rectangle(anchor, new Size(1, 1))));
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true;
            Text = "MacDock Task Manager";
            target = Area(Small);
            Bounds = target;
            if (!LiveBlur.On) try
            {
                backdropRect = Rectangle.Union(Area(true), Area(false));
                using (var shot = new Bitmap(backdropRect.Width, backdropRect.Height, PixelFormat.Format32bppPArgb))
                {
                    using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(backdropRect.Location, Point.Empty, backdropRect.Size);
                    backdrop = GlassPanel.BlurBitmap(shot, 20);
                }
            }
            catch (Exception e) { Program.Log(e); backdrop = null; }
            anim = new FrameTimer(this); anim.Tick += (s, e) => Frame();
            second.Tick += (s, e) => Second();
            poll.Tick += (s, e) => { if (Control.MouseButtons != MouseButtons.None && !Bounds.Contains(Cursor.Position)) Leave(); };
        }

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x8 | 0x08000000; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } }

        Rectangle Area(bool small)
        {
            int w = (int)((small ? 248 : 468) * sc), h = (int)((small ? 248 : 264) * sc);
            Rectangle a = Screen.FromPoint(anchor).WorkingArea;
            int x = Math.Max(a.Left + 8, Math.Min(a.Right - w - 8, anchor.X - w / 2));
            int y = Math.Max(a.Top + 8, anchor.Y - (int)(10 * sc) - h);
            return new Rectangle(x, y, w, h);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            seen = ActivityData.Count;
            opened.Start(); Draw(0);
            second.Start(); poll.Start(); anim.Start();
        }

        void Second()
        {
            if (leaving.IsRunning) return;
            ActivityData.Sample();
            if (processes && ++ticks % 2 == 0) ReadProcesses();
            if (note != null && (DateTime.UtcNow - noteAt).TotalSeconds > 4) { note = null; anim.Start(); }
            if (ActivityData.Count != seen) { seen = ActivityData.Count; if (!processes) { scrolled.Restart(); anim.Start(); } }
        }

        void ReadProcesses()
        {
            if (Interlocked.CompareExchange(ref listing, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (before.Count == 0) { ProcessList.Read(before, ref beforeAt); Thread.Sleep(400); }
                    List<ProcRow> rows = ProcessList.Read(before, ref beforeAt);
                    if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => { list = rows; if (processes) anim.Start(); }));
                }
                catch (Exception e) { Program.Log(e); }
                finally { listing = 0; }
            });
        }

        void Resized()
        {
            from = Bounds; target = Area(Small); sized.Restart(); anim.Start();
        }

        void Leave() { if (!leaving.IsRunning) { leaving.Start(); poll.Stop(); anim.Start(); } }

        // One frame per display refresh while something moves, then asleep until the next sample or click.
        void Frame()
        {
            bool still = Motion.Reduced;
            if (leaving.IsRunning)
            {
                double c = still ? 1 : Math.Min(1, leaving.Elapsed.TotalMilliseconds / CloseMs);
                if (c >= 1 || surface == null) { Close(); return; }
                surface.Present(Handle, Left, target.Top + (int)(c * 6 * sc), (byte)(255 * (1 - c)));
                return;
            }
            double o = still ? 1 : Ease(opened.Elapsed.TotalMilliseconds / OpenMs);
            bool resizing = sized.IsRunning;
            if (resizing)
            {
                double k = still ? 1 : Ease(sized.Elapsed.TotalMilliseconds / SizeMs);
                Bounds = new Rectangle(Mix(from.X, target.X, k), Mix(from.Y, target.Y, k), Mix(from.Width, target.Width, k), Mix(from.Height, target.Height, k));
                if (k >= 1) sized.Reset();
            }
            double sk = still ? 1 : Ease(scrolled.Elapsed.TotalMilliseconds / ScrollMs);
            Draw((float)(1 - o));
            if (o >= 1 && sk >= 1 && !sized.IsRunning) anim.Stop();
        }

        static double Ease(double k) { return Tokens.EaseOut(k); }
        static int Mix(int a, int b, double k) { return a + (int)Math.Round((b - a) * k); }

        // "rising": 1 at the start of the opening, 0 once landed.
        void Draw(float rising)
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (surface == null || surface.Width != Width || surface.Height != Height) { if (surface != null) surface.Dispose(); surface = new Surface(Width, Height); }
            float radius = 22 * sc;
            LiveBlur.Set(this, new GlassShape(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), radius));
            hits.Clear();
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                Typography.Prepare(g);
                GlassPanel.DrawLaunchpadGlass(g, new Rectangle(0, 0, Width - 1, Height - 1), (int)radius, backdrop, new Point(backdropRect.X - Left, backdropRect.Y - Top));
                if (GlassRim.On) GlassRim.Draw(g, new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f), radius, sc, false);
                bool small = target.Width < 300 * sc;
                Header(g, small);
                var body = new RectangleF(10 * sc, 40 * sc, Width - 20 * sc, Height - 50 * sc);
                if (processes) Processes(g, body, small); else Cards(g, body, small);
            }
            if (fx != null && rising <= 0.001f) fx.Apply(surface, 1, new Rectangle(0, 0, Width, Height));
            surface.Present(Handle, Left, Top + (int)(rising * 10 * sc), (byte)(255 * (1 - rising)));
        }

        static readonly Color Dim = Color.FromArgb(165, 255, 255, 255);

        void T(Graphics g, string t, float px, FontStyle st, Color c, RectangleF r, StringAlignment h)
        {
            t = Typography.Safe(t ?? "");
            using (var f = Typography.Pixel(px * sc, st, t)) using (var b = new SolidBrush(c))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = h, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawStringAA(t, f, b, r, sf);
        }

        void Pill(Graphics g, RectangleF r, Color c)
        {
            using (var p = Layered.RoundedRect(r, r.Height / 2)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        void Header(Graphics g, bool small)
        {
            T(g, processes ? "Processes" : "Activity", 13, FontStyle.Bold, Color.White, new RectangleF(16 * sc, 10 * sc, 110 * sc, 24 * sc), StringAlignment.Near);
            float d = 24 * sc, y = 10 * sc, x = Width - 12 * sc - d;
            var sizeBtn = new RectangleF(x, y, d, d);
            var viewBtn = new RectangleF(x - d - 6 * sc, y, d, d);
            Pill(g, sizeBtn, Color.FromArgb(34, 255, 255, 255)); Pill(g, viewBtn, Color.FromArgb(processes ? 80 : 34, 255, 255, 255));
            using (var pen = new Pen(Color.White, 1.5f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                // arrow.up.left.and.arrow.down.right (grow) or its inward form (shrink)
                float cx = sizeBtn.X + d / 2, cy = sizeBtn.Y + d / 2;
                foreach (int dir in new[] { -1, 1 })
                {
                    float far = 5.5f * sc * dir, near = 1.5f * sc * dir, tip = small ? far : near, tail = small ? near : far, arm = 3.2f * sc * (small ? -dir : dir);
                    g.DrawLine(pen, cx + tail, cy + tail, cx + tip, cy + tip);
                    g.DrawLines(pen, new[] { new PointF(cx + tip + arm, cy + tip), new PointF(cx + tip, cy + tip), new PointF(cx + tip, cy + tip + arm) });
                }
                float vx = viewBtn.X + d / 2, vy = viewBtn.Y + d / 2;
                if (processes) // chart.bar
                    for (int i = -1; i <= 1; i++) g.DrawLine(pen, vx + i * 4.5f * sc, vy + 5 * sc, vx + i * 4.5f * sc, vy + (i == 0 ? -5 : i < 0 ? 0 : -2) * sc);
                else // list.bullet
                    for (int i = -1; i <= 1; i++)
                    {
                        float ly = vy + i * 4.5f * sc;
                        g.DrawLine(pen, vx - 5.5f * sc, ly, vx - 5.4f * sc, ly);
                        g.DrawLine(pen, vx - 2 * sc, ly, vx + 5.5f * sc, ly);
                    }
            }
            hits.Add(new KeyValuePair<RectangleF, Action>(sizeBtn, () => { confirm = null; SetSmall(!Small); }));
            hits.Add(new KeyValuePair<RectangleF, Action>(viewBtn, () =>
            {
                processes = !processes; confirm = null; note = null; list = null; before.Clear(); ticks = 0;
                if (processes) ReadProcesses(); else scrolled.Restart();
            }));
            if (!processes) return;
            // CPU | Memory segmented control
            float sw = (small ? 38 : 62) * sc, sx = viewBtn.X - 8 * sc - sw * 2;
            if (small) sx = viewBtn.X - 6 * sc - sw * 2;
            var seg = new RectangleF(sx, y + 1 * sc, sw * 2, d - 2 * sc);
            Pill(g, seg, Color.FromArgb(30, 255, 255, 255));
            Pill(g, new RectangleF(seg.X + (byMemory ? sw : 0) + 2 * sc, seg.Y + 2 * sc, sw - 4 * sc, seg.Height - 4 * sc), Color.FromArgb(80, 255, 255, 255));
            for (int i = 0; i < 2; i++)
            {
                bool mem = i == 1;
                var r = new RectangleF(seg.X + i * sw, seg.Y, sw, seg.Height);
                T(g, mem ? (small ? "RAM" : "Memory") : "CPU", 10, FontStyle.Bold, Color.White, r, StringAlignment.Center);
                hits.Add(new KeyValuePair<RectangleF, Action>(r, () => { byMemory = mem; confirm = null; }));
            }
        }

        static string Rate(float b, bool brief)
        {
            string unit = b >= 1048576 ? "MB" : "KB";
            double v = b >= 1048576 ? b / 1048576.0 : b / 1024.0;
            return v.ToString(v < 10 && b >= 1048576 ? "0.0" : "0", CultureInfo.CurrentCulture) + " " + unit + (brief ? "" : "/s");
        }
        static string Gb(ulong b) { return (b / 1073741824.0).ToString("0.0", CultureInfo.CurrentCulture) + " GB"; }
        static string Pct(float f) { return (int)Math.Round(f * 100) + "%"; }

        void Cards(Graphics g, RectangleF body, bool small)
        {
            float gap = 8 * sc, w = (body.Width - gap) / 2, h = (body.Height - gap) / 2;
            int n = ActivityData.Points - 1;
            float u = ActivityData.User[n], s = ActivityData.Sys[n], m = ActivityData.Mem[n];
            Color pressure = m >= 0.9f ? ActivityWidget.SysRed : m >= 0.75f ? ActivityWidget.Yellow : ActivityWidget.Green;
            for (int i = 0; i < 4; i++)
            {
                var card = new RectangleF(body.X + (i % 2) * (w + gap), body.Y + (i / 2) * (h + gap), w, h);
                using (var p = Layered.RoundedRect(card, 14 * sc)) using (var b = new SolidBrush(Color.FromArgb(30, 255, 255, 255))) g.FillPath(b, p);
                float pad = 9 * sc;
                var line1 = new RectangleF(card.X + pad, card.Y + 5 * sc, card.Width - 2 * pad, 16 * sc);
                var line2 = new RectangleF(line1.X, line1.Bottom, line1.Width, 15 * sc);
                var graph = new RectangleF(line1.X, line2.Bottom + 3 * sc, line1.Width, card.Bottom - line2.Bottom - 10 * sc);
                string title = i == 0 ? "CPU" : i == 1 ? "Memory" : i == 2 ? "Network" : "Disk";
                T(g, title, 11, FontStyle.Bold, Dim, line1, StringAlignment.Near);
                if (i == 0)
                {
                    T(g, Pct(u + s), 12, FontStyle.Bold, Color.White, line1, StringAlignment.Far);
                    Legend(g, line2, "User " + Pct(u), ActivityWidget.UserBlue, (small ? "Sys " : "System ") + Pct(s), ActivityWidget.SysRed, small);
                    Bars(g, graph);
                }
                else if (i == 1)
                {
                    T(g, Pct(m), 12, FontStyle.Bold, pressure, line1, StringAlignment.Far);
                    T(g, small ? Gb(ActivityData.MemUsed) + " used" : Gb(ActivityData.MemUsed) + " of " + Gb(ActivityData.MemTotal), 10, FontStyle.Regular, Color.White, line2, StringAlignment.Near);
                    if (!small) T(g, "Pressure", 10, FontStyle.Regular, Dim, line2, StringAlignment.Far);
                    Area(g, graph, ActivityData.Mem, 1, pressure, true);
                }
                else
                {
                    bool net = i == 2;
                    float[] a = net ? ActivityData.Down : ActivityData.Read, b = net ? ActivityData.Up : ActivityData.Write;
                    Color ca = net ? ActivityWidget.UserBlue : ActivityWidget.Green, cb = net ? ActivityWidget.SysRed : Color.FromArgb(255, 159, 10);
                    if (!net && ActivityData.DiskMissing) { T(g, "Not available", 10, FontStyle.Regular, Dim, line2, StringAlignment.Near); continue; }
                    string la = (net ? "↓ " : "R ") + Rate(a[n], small), lb = (net ? "↑ " : "W ") + Rate(b[n], small);
                    Legend(g, line2, la, ca, lb, cb, small);
                    if (!small) T(g, "per second", 9, FontStyle.Regular, Dim, line1, StringAlignment.Far);
                    float max = Math.Max(65536, Math.Max(a.Max(), b.Max()) * 1.1f);
                    Area(g, graph, a, max, ca, true); Area(g, graph, b, max, cb, false);
                }
            }
        }

        void Legend(Graphics g, RectangleF r, string a, Color ca, string b, Color cb, bool small)
        {
            float half = r.Width / 2;
            T(g, a, small ? 9.5f : 10.5f, FontStyle.Bold, ca, new RectangleF(r.X, r.Y, half + 2 * sc, r.Height), StringAlignment.Near);
            T(g, b, small ? 9.5f : 10.5f, FontStyle.Bold, cb, new RectangleF(r.X + half - 2 * sc, r.Y, half + 2 * sc, r.Height), StringAlignment.Far);
        }

        // How far the newest sample still has to slide in, in steps (1 .. 0).
        float Shift { get { return Motion.Reduced ? 0 : (float)(1 - Ease(scrolled.Elapsed.TotalMilliseconds / ScrollMs)); } }

        // Rolling stacked bars: system (red) under user (blue).
        void Bars(Graphics g, RectangleF r)
        {
            const int shown = 28;
            float step = r.Width / shown, bw = Math.Max(1f, step - 1.5f * sc), shift = Shift;
            var state = g.Save();
            g.SetClip(r);
            for (int i = -1; i < shown; i++)
            {
                int k = ActivityData.Points - shown + i;
                float x = r.X + (i + shift) * step, sh = r.Height * ActivityData.Sys[k], uh = r.Height * ActivityData.User[k];
                using (var b = new SolidBrush(Color.FromArgb(22, 255, 255, 255))) g.FillRectangle(b, x, r.Y, bw, r.Height);
                using (var b = new SolidBrush(ActivityWidget.SysRed)) g.FillRectangle(b, x, r.Bottom - sh, bw, sh);
                using (var b = new SolidBrush(ActivityWidget.UserBlue)) g.FillRectangle(b, x, r.Bottom - sh - uh, bw, uh);
            }
            g.Restore(state);
        }

        void Area(Graphics g, RectangleF r, float[] h, float max, Color c, bool fill)
        {
            if (r.Height < 4) return;
            const int shown = 30;
            float step = r.Width / (shown - 1), shift = Shift;
            var pts = new PointF[shown + 1];
            for (int i = 0; i <= shown; i++)
            {
                float v = Math.Max(0, Math.Min(1, h[ActivityData.Points - shown - 1 + i] / max));
                pts[i] = new PointF(r.X + (i - 1 + shift) * step, r.Bottom - 1 - (r.Height - 2) * v);
            }
            var state = g.Save();
            g.SetClip(r);
            if (fill)
                using (var p = new GraphicsPath())
                {
                    p.AddLines(pts); p.AddLine(pts[shown].X, r.Bottom + 1, pts[0].X, r.Bottom + 1); p.CloseFigure();
                    using (var b = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 3), Color.FromArgb(110, c), Color.FromArgb(10, c), 90f)) g.FillPath(b, p);
                }
            using (var pen = new Pen(c, 1.5f * sc) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts);
            g.Restore(state);
        }

        void Processes(Graphics g, RectangleF body, bool small)
        {
            if (list == null) { T(g, "Reading processes…", 12, FontStyle.Regular, Dim, body, StringAlignment.Center); return; }
            if (confirm != null) { Confirm(g, body); return; }
            float foot = note != null ? 18 * sc : 0, rh = 29 * sc;
            int count = Math.Max(1, (int)((body.Height - foot) / rh));
            var top = (byMemory ? list.OrderByDescending(p => p.Memory) : list.OrderByDescending(p => p.Cpu).ThenByDescending(p => p.Memory)).Take(count).ToList();
            float y = body.Y;
            foreach (ProcRow row in top)
            {
                ProcRow p = row;
                var r = new RectangleF(body.X, y, body.Width, rh - 3 * sc);
                using (var path = Layered.RoundedRect(r, 9 * sc)) using (var b = new SolidBrush(Color.FromArgb(26, 255, 255, 255))) g.FillPath(b, path);
                float right = r.Right - 6 * sc, d = 18 * sc;
                var x = new RectangleF(right - d, r.Y + (r.Height - d) / 2, d, d);
                if (!p.Protected)
                {
                    // xmark.circle
                    using (var pen = new Pen(Color.FromArgb(210, 255, 255, 255), 1.3f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawEllipse(pen, x.X + 1.5f * sc, x.Y + 1.5f * sc, d - 3 * sc, d - 3 * sc);
                        float a = 6.2f * sc;
                        g.DrawLine(pen, x.X + a, x.Y + a, x.Right - a, x.Bottom - a);
                        g.DrawLine(pen, x.Right - a, x.Y + a, x.X + a, x.Bottom - a);
                    }
                    hits.Add(new KeyValuePair<RectangleF, Action>(RectangleF.Inflate(x, 4 * sc, 4 * sc), () => { confirm = p; note = null; }));
                }
                right = x.X - 6 * sc;
                string mem = p.Memory >= 1073741824L ? Gb((ulong)p.Memory) : (p.Memory / 1048576) + " MB";
                string cpu = (p.Cpu * 100).ToString(p.Cpu < 0.1f ? "0.0" : "0", CultureInfo.CurrentCulture) + "%";
                float vw = 58 * sc;
                T(g, byMemory ? mem : cpu, 11, FontStyle.Bold, Color.White, new RectangleF(right - vw, r.Y, vw, r.Height), StringAlignment.Far);
                right -= vw;
                if (!small) { T(g, byMemory ? cpu : mem, 11, FontStyle.Regular, Dim, new RectangleF(right - 70 * sc, r.Y, 70 * sc, r.Height), StringAlignment.Far); right -= 78 * sc; }
                T(g, p.Name, 11.5f, FontStyle.Regular, Color.White, new RectangleF(r.X + 9 * sc, r.Y, right - r.X - 11 * sc, r.Height), StringAlignment.Near);
                y += rh;
            }
            if (note != null) T(g, note, 10, FontStyle.Regular, ActivityWidget.Yellow, new RectangleF(body.X + 4 * sc, body.Bottom - foot, body.Width - 8 * sc, foot), StringAlignment.Center);
        }

        void Confirm(Graphics g, RectangleF body)
        {
            float mid = body.Y + body.Height / 2;
            T(g, "End “" + confirm.Name + "”?", 14, FontStyle.Bold, Color.White, new RectangleF(body.X + 6 * sc, mid - 52 * sc, body.Width - 12 * sc, 22 * sc), StringAlignment.Center);
            T(g, "Process " + confirm.Pid + ". Unsaved work will be lost.", 11, FontStyle.Regular, Dim, new RectangleF(body.X, mid - 28 * sc, body.Width, 18 * sc), StringAlignment.Center);
            float bw = Math.Min(110 * sc, (body.Width - 30 * sc) / 2), bh = 30 * sc;
            var no = new RectangleF(body.X + body.Width / 2 - bw - 5 * sc, mid + 4 * sc, bw, bh);
            var yes = new RectangleF(body.X + body.Width / 2 + 5 * sc, no.Y, bw, bh);
            Pill(g, no, Color.FromArgb(52, 255, 255, 255)); Pill(g, yes, ActivityWidget.SysRed);
            T(g, "Cancel", 12, FontStyle.Bold, Color.White, no, StringAlignment.Center);
            T(g, "End Process", 12, FontStyle.Bold, Color.White, yes, StringAlignment.Center);
            ProcRow p = confirm;
            hits.Add(new KeyValuePair<RectangleF, Action>(no, () => confirm = null));
            hits.Add(new KeyValuePair<RectangleF, Action>(yes, () =>
            {
                confirm = null;
                note = ProcessList.End(p); noteAt = DateTime.UtcNow;
                if (note == null) list = list.Where(r => r.Pid != p.Pid).ToList();
                ReadProcesses();
            }));
        }

        PressFx fx;
        PressFx Fx
        {
            get
            {
                if (fx == null)
                {
                    fx = new PressFx(this, p => { for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Key.Contains(p)) return hits[i].Key; return null; },
                        () => { if (!leaving.IsRunning && !sized.IsRunning) Draw(0); }) { AlwaysHand = true };
                    Disposed += (s, e) => fx.Dispose();
                }
                return fx;
            }
        }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Fx.Up(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Fx.Leave(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) Fx.Down(e.Location);
            if (e.Button != MouseButtons.Left || leaving.IsRunning || sized.IsRunning) return;
            foreach (var h in hits.ToList())
                if (h.Key.Contains(e.Location)) { try { h.Value(); } catch (Exception ex) { Program.Log(ex); } anim.Start(); return; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Fx.Move(e.Location);
            Cursor = hits.Any(h => h.Key.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            second.Stop(); poll.Stop(); second.Dispose(); poll.Dispose(); anim.Dispose();
            if (surface != null) { surface.Dispose(); surface = null; }
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            if (open == this) open = null;
            closedAt = DateTime.UtcNow;
            MemTrim.Soon(400);
            base.OnFormClosed(e);
        }
    }
}
