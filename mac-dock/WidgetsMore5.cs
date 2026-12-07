// Dock widgets, batch 5: Do Not Disturb, Mic and Camera, Keep Awake, Show Desktop, Sound Output, Bluetooth Battery,
// Power Menu, Year Progress. Native calls only; no network, no hooks, no child processes. Written for C# 5.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    // A widget drawn on a 64-unit canvas: gradient plate, then simple vector glyphs.
    abstract class GlyphWidget : TextWidget
    {
        protected static void Canvas(Graphics g, int s, Color top, Color bottom)
        {
            Plate(g, s, top, bottom);
            g.ScaleTransform(s / 64f, s / 64f);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        }
        protected static Color Rgb(int v) { return Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255); }
        protected static Pen Round(Color c, float w) { return new Pen(c, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }; }
        protected static void Stroke(Graphics g, Color c, float w, params PointF[] p) { using (var pen = Round(c, w)) g.DrawLines(pen, p); }
        protected static void Box(Graphics g, Color c, float x, float y, float w, float h, float r)
        {
            using (var p = RR(new RectangleF(x, y, w, h), r)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }
        protected static void Dot(Graphics g, Color c, float x, float y, float r) { using (var b = new SolidBrush(c)) g.FillEllipse(b, x - r, y - r, r * 2, r * 2); }
        protected static void Ring(Graphics g, Color c, float w, float radius, float frac, Color track)
        {
            var r = new RectangleF(32 - radius, 32 - radius, radius * 2, radius * 2);
            using (var pen = new Pen(track, w)) g.DrawEllipse(pen, r);
            if (frac > 0.002f) using (var pen = Round(c, w)) g.DrawArc(pen, r, -90, 360f * Math.Min(1, frac));
        }
        // Centred text on one line; y is the middle of the line.
        protected static void Label(Graphics g, string t, float px, Color c, float y)
        {
            Txt(g, Clean(t), px, FontStyle.Bold, c, new RectangleF(0, y - px, 64, px * 2), StringAlignment.Center, StringAlignment.Center, null);
        }
        protected static PointF P(float x, float y) { return new PointF(x, y); }

        protected static void OpenUri(string uri)
        {
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch (Exception e) { Program.Log(e); }
        }
        protected static WidgetRow Lit(WidgetRow r, params bool[] on) { r.BtnOn = on.ToList(); return r; }
    }

    // ===================================================================== Do Not Disturb
    sealed class DndWidget : GlyphWidget, IWidgetMenu
    {
        public override string Id { get { return "dnd"; } }
        public override string Name { get { return "Do Not Disturb"; } }
        public override string Desc { get { return "One click mutes Windows notification banners. Right-click for 30 minutes, 1 hour or until tomorrow."; } }
        public override string Category { get { return "System"; } }

        bool on;
        public override void Tick() { FocusTimer.Poll(); on = DoNotDisturb.IsOn(); }
        public override string Sig() { return on.ToString(); }

        public override void DrawTile(Graphics g, int s)
        {
            if (!Tiled) { on = DoNotDisturb.IsOn(); Tiled = true; }
            Canvas(g, s, on ? Rgb(0x7D6BFF) : Rgb(0x4A4C56), on ? Rgb(0x4A34C9) : Rgb(0x25262C));
            using (var moon = new GraphicsPath(FillMode.Alternate))
            {
                moon.AddArc(12, 13, 38, 38, 285, -255);
                moon.AddBezier(moon.GetLastPoint(), P(34, 52), P(20, 30), P(36.9f, 14.6f));
                moon.CloseFigure();
                using (var b = new SolidBrush(Color.White)) g.FillPath(b, moon);
            }
            if (on) { Label(g, "z", 10, Color.White, 23); g.TranslateTransform(7, -7); Label(g, "z", 8, Color.White, 22); }
        }
        bool Tiled;

        public override bool Click() { Set(!DoNotDisturb.IsOn(), 0); return true; }

        void Set(bool want, int minutes) { FocusTimer.Start(want, minutes); on = want; Widgets.Refresh(); }
        static int UntilTomorrow() { return (int)Math.Ceiling((DateTime.Today.AddDays(1).AddHours(7) - DateTime.Now).TotalMinutes); }

        public void Menu(List<MenuEntry> list)
        {
            list.Add(MenuEntry.Item("On for 30 Minutes", null, () => Set(true, 30)));
            list.Add(MenuEntry.Item("On for 1 Hour", null, () => Set(true, 60)));
            list.Add(MenuEntry.Item("On until Tomorrow", null, () => Set(true, UntilTomorrow())));
            list.Add(MenuEntry.Item("Turn Off", null, DoNotDisturb.IsOn() ? (Action)(() => Set(false, 0)) : null));
            list.Add(MenuEntry.Sep());
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            DateTime? end = FocusTimer.Until;
            string sub = !on ? "Off" : end == null ? "On" : "On until " + end.Value.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
            return new List<WidgetRow>
            {
                WidgetRow.Title("Do Not Disturb"), WidgetRow.Line("Status", sub),
                WidgetRow.Buttons(B("30 min", () => Set(true, 30)), B("1 hour", () => Set(true, 60)), B("Tomorrow", () => Set(true, UntilTomorrow()))),
                Lit(WidgetRow.Buttons(B(on ? "Turn off" : "Turn on", () => Set(!on, 0))), on),
                WidgetRow.Buttons(B("Notification settings", () => OpenUri("ms-settings:notifications")))
            };
        }
    }

    // ===================================================================== Mic and camera in use (detection: PrivacyScan)
    sealed class PrivacyWidget : GlyphWidget
    {
        public override string Id { get { return "privacy"; } }
        public override string Name { get { return "Mic and Camera"; } }
        public override string Desc { get { return "Green and orange dots while an app uses the camera or microphone, with the app's name."; } }
        public override string Category { get { return "System"; } }

        volatile List<CapUse> uses = new List<CapUse>(); volatile bool reading; DateTime readAt = DateTime.MinValue;

        public override void Tick()
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 2) return;
            reading = true;
            Task.Run(() =>
            {
                try { uses = PrivacyScan.Run().Where(u => u.Kind < 2).ToList(); } catch (Exception e) { Program.Log(e); }
                readAt = DateTime.UtcNow; reading = false;
            });
        }

        bool Mic { get { return uses.Any(u => u.Kind == 0); } }
        bool Cam { get { return uses.Any(u => u.Kind == 1); } }
        int Apps { get { return uses.Select(u => u.App).Distinct().Count(); } }
        public override string Sig() { return Mic + "|" + Cam + "|" + Apps; }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x3A3D46), Rgb(0x1F2127));
            Color body = Rgb(0xCFD3DC);
            Box(g, body, 12, 24, 26, 18, 5);
            using (var b = new SolidBrush(body)) g.FillPolygon(b, new[] { P(40, 30), P(52, 24), P(52, 40), P(40, 34) });
            if (Cam) Dot(g, Rgb(0x30D158), 50, 15, 5);
            if (Mic) Dot(g, Rgb(0xFF9F0A), Cam ? 38 : 50, 15, 5);
            Label(g, Apps == 0 ? "Idle" : Apps + " in use", 8, body, 52);
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Mic and Camera") };
            if (uses.Count == 0) l.Add(WidgetRow.Line("No app is using them", ""));
            foreach (CapUse u in uses.Take(8)) l.Add(WidgetRow.Line(Cut(Clean(u.App), 26), u.Kind == 0 ? "Microphone" : "Camera"));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Microphone settings", () => OpenUri("ms-settings:privacy-microphone")), B("Camera settings", () => OpenUri("ms-settings:privacy-webcam"))));
            return l;
        }
    }

    // ===================================================================== Keep awake
    sealed class AwakeWidget : GlyphWidget
    {
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        const uint Continuous = 0x80000000, SystemRequired = 1, DisplayRequired = 2;

        public override string Id { get { return "awake"; } }
        public override string Name { get { return "Keep Awake"; } }
        public override string Desc { get { return "Stops the PC sleeping and the screen dimming for 30 minutes, 1 hour or until switched off."; } }
        public override string Category { get { return "System"; } }

        bool on; DateTime? until; // set and cleared on the UI thread only: the state belongs to that thread

        void Start(int minutes) { on = true; until = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes) : (DateTime?)null; SetThreadExecutionState(Continuous | SystemRequired | DisplayRequired); Widgets.Refresh(); }
        void Stop() { if (!on) return; on = false; until = null; SetThreadExecutionState(Continuous); Widgets.Refresh(); }
        public override void Removed() { if (on) { on = false; until = null; SetThreadExecutionState(Continuous); } }
        public override void Tick() { if (on && until != null && DateTime.UtcNow >= until.Value) Stop(); }

        string Left { get { return !on ? "Off" : until == null ? "On" : Math.Max(1, (int)Math.Ceiling((until.Value - DateTime.UtcNow).TotalMinutes)) + " min"; } }
        public override string Sig() { return Left; }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, on ? Rgb(0xFFB340) : Rgb(0x5A5C66), on ? Rgb(0xFF8A00) : Rgb(0x30313A));
            using (var cup = new GraphicsPath())
            {
                cup.AddLine(16, 24, 42, 24); cup.AddLine(42, 24, 42, 34); cup.AddArc(22, 24, 20, 20, 0, 90); cup.AddArc(16, 24, 20, 20, 90, 90); cup.CloseFigure();
                using (var b = new SolidBrush(Color.White)) g.FillPath(b, cup);
            }
            using (var pen = Round(Color.White, 3)) { g.DrawArc(pen, 37, 27, 12, 10, -90, 180); }
            if (on) using (var pen = Round(Color.White, 2.4f)) { g.DrawBezier(pen, 24, 10, 20, 14, 28, 16, 23, 20); g.DrawBezier(pen, 33, 10, 29, 14, 37, 16, 32, 20); }
            Label(g, Left, 8, Color.White, 53);
        }

        public override List<WidgetRow> Rows()
        {
            return new List<WidgetRow>
            {
                WidgetRow.Title("Keep Awake"),
                WidgetRow.Line("Status", !on ? "Off" : until == null ? "On until switched off" : Left + " left"),
                WidgetRow.Buttons(B("30 min", () => Start(30)), B("1 hour", () => Start(60))),
                Lit(WidgetRow.Buttons(B("Until switched off", () => Start(0))), on && until == null),
                WidgetRow.Buttons(B("Turn off", Stop))
            };
        }
    }

    // ===================================================================== Show desktop
    sealed class DesktopWidget : GlyphWidget
    {
        public override string Id { get { return "showdesktop"; } }
        public override string Name { get { return "Show Desktop"; } }
        public override string Desc { get { return "Minimizes every window; click again to bring them back."; } }
        public override string Category { get { return "System"; } }
        public override bool HasPanel { get { return false; } }

        public override bool Click()
        {
            try
            {
                Type t = Type.GetTypeFromProgID("Shell.Application");
                object shell = Activator.CreateInstance(t);
                try { t.InvokeMember("ToggleDesktop", System.Reflection.BindingFlags.InvokeMethod, null, shell, null); }
                finally { Marshal.ReleaseComObject(shell); }
            }
            catch (Exception e) { Program.Log(e); }
            return true;
        }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x4FB7FF), Rgb(0x0A6CFF));
            using (var p = RR(new RectangleF(10, 14, 44, 30), 4)) using (var pen = Round(Color.White, 3)) g.DrawPath(pen, p);
            Stroke(g, Color.White, 3, P(24, 52), P(40, 52)); Stroke(g, Color.White, 3, P(32, 44), P(32, 52));
            Box(g, Color.FromArgb(150, 255, 255, 255), 16, 20, 14, 10, 2);
        }
    }

    // ===================================================================== Sound output
    sealed class SoundOutWidget : GlyphWidget, IWidgetMenu
    {
        public override string Id { get { return "soundout"; } }
        public override string Name { get { return "Sound Output"; } }
        public override string Desc { get { return "Switch speakers, headphones or a Bluetooth device in one click, with a volume slider."; } }
        public override string Category { get { return "System"; } }

        volatile List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>(); volatile string current; volatile bool reading;
        DateTime readAt = DateTime.MinValue; float vol;

        public override void Tick()
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 3) return;
            reading = true;
            Task.Run(() => { try { Read(); } catch (Exception e) { Program.Log(e); } readAt = DateTime.UtcNow; reading = false; });
        }
        void Read() { string d; var l = Audio.Outputs(out d); list = l; current = d; vol = Audio.Volume; }

        string CurrentName { get { return list.Where(x => x.Key == current).Select(x => x.Value).FirstOrDefault() ?? ""; } }
        static string Short(string name) { int cut = name.IndexOf(" ("); return cut > 0 ? name.Substring(0, cut) : name; }
        public override string Sig() { return CurrentName; }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0xFF5E8A), Rgb(0xD6285A));
            using (var b = new SolidBrush(Color.White)) g.FillPolygon(b, new[] { P(13, 23), P(22, 23), P(33, 14), P(33, 44), P(22, 35), P(13, 35) });
            using (var pen = Round(Color.White, 3)) { g.DrawArc(pen, 27, 18, 22, 22, -45, 90); g.DrawArc(pen, 19, 10, 38, 38, -45, 90); }
            if (CurrentName.Length > 0) Label(g, Cut(Short(CurrentName), 11), 8, Color.White, 53);
        }

        void Use(string id) { Audio.SetDefault(id); current = id; vol = Audio.Volume; Widgets.Refresh(); }

        public void Menu(List<MenuEntry> m)
        {
            foreach (var each in list)
            {
                var d = each;
                m.Add(MenuEntry.Item((d.Key == current ? "✓ " : "") + Cut(Clean(d.Value), 40), null, () => Use(d.Key)));
            }
            if (list.Count > 0) m.Add(MenuEntry.Sep());
        }

        public override List<WidgetRow> Rows()
        {
            try { Read(); } catch (Exception e) { Program.Log(e); }
            var l = new List<WidgetRow> { WidgetRow.Title("Sound Output") };
            if (list.Count == 0) l.Add(WidgetRow.Line("No output device", ""));
            foreach (var each in list.Take(8))
            {
                var d = each;
                var r = WidgetRow.Buttons(B(Cut(Clean(d.Value), 36), () => Use(d.Key)));
                r.BtnOn = new List<bool> { d.Key == current };
                l.Add(r);
            }
            if (vol >= 0)
            {
                var v = WidgetRow.Bar("Volume", (int)Math.Round(vol * 100) + "%", vol, Color.White);
                v.OnFrac = f => { Audio.SetLatest(f); vol = f; };
                l.Add(v);
            }
            return l;
        }
    }

    // ===================================================================== Bluetooth battery
    sealed class BtBatteryWidget : GlyphWidget
    {
        public override string Id { get { return "btbattery"; } }
        public override string Name { get { return "Bluetooth Battery"; } }
        public override string Desc { get { return "Charge of connected earbuds, mouse, keyboard or controller; red when one is low."; } }
        public override string Category { get { return "System"; } }

        volatile List<BtBattery> list = new List<BtBattery>(); volatile bool reading, loaded; DateTime readAt = DateTime.MinValue;

        public override void Tick() { Read(30); }
        void Read(int every)
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < every) return;
            reading = true;
            Task.Run(() =>
            {
                try { list = BtBatteries.Read().OrderBy(d => d.Percent).ToList(); loaded = true; } catch (Exception e) { Program.Log(e); }
                readAt = DateTime.UtcNow; reading = false;
            });
        }

        static Color Level(int p) { return p <= 20 ? Rgb(0xFF453A) : Rgb(0x30D158); }
        public override string Sig() { return string.Join("|", list.Select(d => d.Name + d.Percent).ToArray()); }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x3B82F6), Rgb(0x1D4ED8));
            var l = list;
            Stroke(g, Color.White, 3, P(19, 18), P(35, 31), P(27, 39), P(27, 9), P(35, 17), P(19, 30));
            if (l.Count == 0) { Label(g, "None", 8, Color.White, 52); return; }
            BtBattery low = l[0];
            using (var p = RR(new RectangleF(39, 14, 18, 10), 2.5f)) using (var pen = new Pen(Color.White, 1.6f)) g.DrawPath(pen, p);
            Box(g, Level(low.Percent), 41, 16, Math.Max(2.5f, 14 * low.Percent / 100f), 6, 1);
            Label(g, low.Percent + "%", 11, low.Percent <= 20 ? Rgb(0xFFD0CC) : Color.White, 52);
        }

        public override List<WidgetRow> Rows()
        {
            Read(5);
            var l = new List<WidgetRow> { WidgetRow.Title("Bluetooth Battery") };
            if (list.Count == 0) l.Add(WidgetRow.Line(loaded ? "No connected device reports it" : "Reading...", ""));
            foreach (BtBattery d in list.Take(8)) l.Add(WidgetRow.Bar(Cut(Clean(d.Name), 30), d.Percent + "%", d.Percent / 100f, Level(d.Percent)));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Bluetooth settings", () => OpenUri("ms-settings:bluetooth"))));
            return l;
        }
    }

    // ===================================================================== Power menu
    sealed class PowerWidget : GlyphWidget
    {
        [DllImport("user32.dll")] static extern bool LockWorkStation();
        [DllImport("user32.dll", SetLastError = true)] static extern bool ExitWindowsEx(uint flags, uint reason);
        [StructLayout(LayoutKind.Sequential, Pack = 4)] struct Privilege { public uint Count; public long Luid; public uint Attributes; }
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref Privilege state, int len, IntPtr prev, IntPtr need);

        public override string Id { get { return "power"; } }
        public override string Name { get { return "Power Menu"; } }
        public override string Desc { get { return "Lock, sleep, restart and shut down. Restart, shut down and sleep ask first."; } }
        public override string Category { get { return "System"; } }

        string ask; Action run; DateTime askedAt;

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x6B7280), Rgb(0x374151));
            Stroke(g, Color.White, 5, P(32, 13), P(32, 30));
            using (var pen = Round(Color.White, 5)) g.DrawArc(pen, 15, 17, 34, 34, -50, 280);
        }

        void Ask(string question, Action a) { ask = question; run = a; askedAt = DateTime.UtcNow; }

        static void Exit(uint flags)
        {
            IntPtr token;
            if (OpenProcessToken(Process.GetCurrentProcess().Handle, 0x20 | 0x8, out token))
                try
                {
                    var p = new Privilege { Count = 1, Attributes = 2 };
                    if (LookupPrivilegeValue(null, "SeShutdownPrivilege", out p.Luid)) AdjustTokenPrivileges(token, false, ref p, 0, IntPtr.Zero, IntPtr.Zero);
                }
                finally { Native.CloseHandle(token); }
            if (!ExitWindowsEx(flags, 0x80000000)) Program.Log("power: ExitWindowsEx failed " + Marshal.GetLastWin32Error()); // never forced: apps may ask to save
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Power") };
            if (ask != null && (DateTime.UtcNow - askedAt).TotalSeconds < 15)
            {
                l.Add(WidgetRow.Line(ask, ""));
                var yes = WidgetRow.Buttons(B("Cancel", () => ask = null), B("Confirm", () => { Action a = run; ask = null; Widgets.ClosePopover(); After(200, a); }));
                yes.Col = Rgb(0xFF453A); yes.BtnOn = new List<bool> { false, true };
                l.Add(yes);
                return l;
            }
            ask = null;
            l.Add(WidgetRow.Buttons(B("Lock", () => { Widgets.ClosePopover(); Saver.Lock(); }), B("Sleep", () => Ask("Put this PC to sleep?", () => Application.SetSuspendState(PowerState.Suspend, false, false)))));
            l.Add(WidgetRow.Buttons(B("Restart", () => Ask("Restart this PC now?", () => Exit(0x02))), B("Shut Down", () => Ask("Shut down this PC now?", () => Exit(0x08)))));
            return l;
        }
    }

    // ===================================================================== Year progress
    sealed class YearWidget : GlyphWidget
    {
        public override string Id { get { return "yearprogress"; } }
        public override string Name { get { return "Year Progress"; } }
        public override string Desc { get { return "How much of the year, month and week has gone, as three rings."; } }
        public override string Category { get { return "Information"; } }

        static float Span(DateTime from, DateTime to) { return (float)((DateTime.Now - from).TotalSeconds / (to - from).TotalSeconds); }
        static float Year { get { var a = new DateTime(DateTime.Now.Year, 1, 1); return Span(a, a.AddYears(1)); } }
        static float Month { get { var a = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1); return Span(a, a.AddMonths(1)); } }
        static float Week
        {
            get
            {
                int first = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
                DateTime a = DateTime.Today.AddDays(-(((int)DateTime.Today.DayOfWeek - first + 7) % 7));
                return Span(a, a.AddDays(7));
            }
        }
        static int Pct(float f) { return (int)(f * 100); }
        public override string Sig() { return Pct(Year) + "|" + Pct(Month) + "|" + Pct(Week); }

        public override void DrawTile(Graphics g, int s)
        {
            Canvas(g, s, Rgb(0x2B2D36), Rgb(0x15161B));
            Color track = Color.FromArgb(34, 255, 255, 255);
            Ring(g, Rgb(0xFF375F), 5, 24, Year, track); Ring(g, Rgb(0x30D158), 5, 17.5f, Month, track); Ring(g, Rgb(0x0A84FF), 5, 11, Week, track);
            Label(g, Pct(Year) + "%", 6.5f, Color.White, 32);
        }

        public override List<WidgetRow> Rows()
        {
            DateTime n = DateTime.Now;
            int left = (new DateTime(n.Year + 1, 1, 1) - n.Date).Days;
            return new List<WidgetRow>
            {
                WidgetRow.Title("Year Progress"),
                WidgetRow.Bar(n.Year.ToString(), (Year * 100).ToString("0.0") + "%", Year, Rgb(0xFF375F)),
                WidgetRow.Bar(n.ToString("MMMM", CultureInfo.CurrentCulture), Pct(Month) + "%", Month, Rgb(0x30D158)),
                WidgetRow.Bar("This week", Pct(Week) + "%", Week, Rgb(0x0A84FF)),
                WidgetRow.Line("Day " + n.DayOfYear, left + (left == 1 ? " day left" : " days left"))
            };
        }
    }
}
