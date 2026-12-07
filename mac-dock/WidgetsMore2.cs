// Dock widgets, stage 2 batch 2: front ends for data MacDock already collects (Island weather, media, clipboard,
// calculator, calendar, Wi-Fi). Written for C# 5. Anything that opens or closes something runs only on a click.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // What the widgets borrow from the Island (same UI thread as the dock).
    sealed partial class IslandForm
    {
        internal static string WidgetCondition(int code) { return Condition(code); }
        internal static void WidgetWeatherIcon(Graphics g, int code, bool day, float cx, float cy, float scale)
        {
            DrawWeatherIcon(g, code, day, cx, cy, scale, 255);
        }
        internal static bool WidgetClipOn { get { return ClipOn; } }
        // Newest first: label, kind, thumbnail and an action that copies the entry again.
        internal static List<WidgetRow> WidgetClips(int max, Func<string, string> clean)
        {
            var rows = new List<WidgetRow>();
            IslandForm f = live;
            if (f == null) return rows;
            foreach (ClipEntry each in f.clips.Where(c => !c.Removing).Take(max))
            {
                ClipEntry c = each;
                rows.Add(WidgetRow.Entry(c.Thumb, clean(c.Label), c.Sub == null ? "" : clean(c.Sub), () =>
                {
                    if (!f.clips.Contains(c)) return;
                    f.CopyBack(c);
                    if (Enabled) f.Wake();
                }));
            }
            return rows;
        }
    }

    // ===================================================================== Now Playing
    sealed class MediaWidget : MoreWidget
    {
        public override string Id { get { return "nowplaying"; } }
        public override string Name { get { return "Now Playing"; } }
        public override string Desc { get { return "What is playing, with album art and play, pause and skip buttons."; } }
        public override string Category { get { return "Media and fun"; } }

        public override string Sig()
        {
            MediaInfo m = Feed.Media;
            return m == null ? "" : m.Title + "|" + m.Playing + "|" + (m.Art == null ? 0 : m.Art.GetHashCode());
        }

        public override bool KeepLook { get { MediaInfo i = Feed.Media; return i != null && i.Art != null; } } // album art

        public override void DrawTile(Graphics g, int s)
        {
            MediaInfo m = Feed.Media;
            Plate(g, s, Color.FromArgb(252, 80, 110), Color.FromArgb(190, 30, 80));
            if (m != null && m.Art != null)
            {
                var state = g.Save();
                using (var p = Face(s)) g.SetClip(p);
                int side = Math.Min(m.Art.Width, m.Art.Height);
                g.DrawImage(m.Art, new Rectangle(0, 0, s, s), (m.Art.Width - side) / 2, (m.Art.Height - side) / 2, side, side, GraphicsUnit.Pixel);
                g.Restore(state);
                return;
            }
            // a play triangle, or two pause bars while something plays
            using (var b = new SolidBrush(Color.White))
                if (m != null && m.Playing) { g.FillRectangle(b, s * 0.34f, s * 0.3f, s * 0.11f, s * 0.4f); g.FillRectangle(b, s * 0.55f, s * 0.3f, s * 0.11f, s * 0.4f); }
                else g.FillPolygon(b, new[] { new PointF(s * 0.37f, s * 0.28f), new PointF(s * 0.74f, s * 0.5f), new PointF(s * 0.37f, s * 0.72f) });
        }

        public override List<WidgetRow> Rows()
        {
            MediaInfo m = Feed.Media;
            var l = new List<WidgetRow> { WidgetRow.Title("Now Playing") };
            if (m == null) { l.Add(WidgetRow.Line("Nothing is playing", "")); return l; }
            l.Add(WidgetRow.Entry(m.Art, Clean(m.Title), "", MediaFeed.OpenPlaying));
            if (!string.IsNullOrEmpty(m.Artist)) l.Add(WidgetRow.Line(Clean(m.Artist), ""));
            l.Add(WidgetRow.Buttons(B("Previous", MediaFeed.Previous), B(m.Playing ? "Pause" : "Play", MediaFeed.TogglePlayPause), B("Next", MediaFeed.Next)));
            return l;
        }
    }

    // ===================================================================== Clipboard history
    sealed class ClipboardWidget : MoreWidget
    {
        public override string Id { get { return "clipboard"; } }
        public override string Name { get { return "Clipboard History"; } }
        public override string Desc { get { return "Recent copies from the Island clipboard. Click one to copy it again."; } }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(190, 140, 90), Color.FromArgb(140, 94, 54));
            var sheet = new RectangleF(s * 0.22f, s * 0.2f, s * 0.56f, s * 0.64f);
            using (var p = RR(sheet, s * 0.06f)) g.FillPath(Brushes.White, p);
            using (var p = RR(new RectangleF(s * 0.37f, s * 0.13f, s * 0.26f, s * 0.13f), s * 0.04f)) using (var b = new SolidBrush(Color.FromArgb(90, 90, 96))) g.FillPath(b, p);
            using (var pen = new Pen(Color.FromArgb(170, 170, 178), s * 0.04f))
                for (int i = 0; i < 3; i++) g.DrawLine(pen, s * 0.31f, s * (0.4f + 0.13f * i), s * 0.69f, s * (0.4f + 0.13f * i));
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Clipboard History") };
            if (!IslandForm.WidgetClipOn)
            {
                l.Add(WidgetRow.Line("History is off", ""));
                l.Add(WidgetRow.Buttons(B("Turn on history", () => SetCfg.SetBool("island-clipboard", true))));
                return l;
            }
            var clips = IslandForm.WidgetClips(8, s => Clean(s.Length > 34 ? s.Substring(0, 34) + "..." : s));
            if (clips.Count == 0) l.Add(WidgetRow.Line("Nothing copied yet", ""));
            l.AddRange(clips);
            return l;
        }
    }

    // ===================================================================== Calculator and converter
    sealed class CalcWidget : MoreWidget
    {
        public override string Id { get { return "calculator"; } }
        public override string Name { get { return "Calculator and Converter"; } }
        public override string Desc { get { return "Sums, percentages, units and currencies, using the Island calculator."; } }

        string input = "";

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(70, 70, 78), Color.FromArgb(34, 34, 40));
            string[] k = { "+", "-", "x", "=" };
            float d = s * 0.32f, gap = s * 0.06f, x0 = (s - 2 * d - gap) / 2;
            for (int i = 0; i < 4; i++)
            {
                var r = new RectangleF(x0 + (i % 2) * (d + gap), x0 + (i / 2) * (d + gap), d, d);
                using (var b = new SolidBrush(i == 3 ? Color.FromArgb(255, 159, 10) : Color.FromArgb(60, 255, 255, 255))) g.FillEllipse(b, r);
                D(g, k[i], d * 0.56f, FontStyle.Bold, Color.White, r, StringAlignment.Center, false);
            }
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Calculator") };
            string note = "", result = input.Length == 0 ? null : IslandCalc.Evaluate(input, out note);
            if (input.Length == 0) l.Add(WidgetRow.Line("e.g. 18% of 2400, 5 km in miles", ""));
            else
            {
                l.Add(WidgetRow.Line(Clean(input), ""));
                l.Add(WidgetRow.Title(result != null ? Clean(result) : "No answer"));
                if (!string.IsNullOrEmpty(note) && !IslandCalc.IsTranslation(input)) l.Add(WidgetRow.Line(Clean(note), ""));
            }
            l.Add(WidgetRow.Buttons(B("Enter", Enter), B("Copy", () => Copy(result))));
            return l;
        }

        // The prompt closes the panel; it opens again in the same place to show the answer.
        void Enter()
        {
            Form open = Application.OpenForms.OfType<WidgetPopover>().FirstOrDefault();
            Point anchor = open == null ? Cursor.Position : new Point(open.Left + open.Width / 2, open.Bottom + 12);
            Dialog(() =>
            {
                string t = RenameBox.Show(input, "Calculate");
                if (t == null) return;
                input = t.Trim();
                Widgets.OpenPanel(this, anchor);
            });
        }
    }

    // ===================================================================== Folder stack
    sealed class FolderStackWidget : MoreWidget
    {
        public override string Id { get { return "folderstack"; } }
        public override string Name { get { return "Folder Stack"; } }
        public override string Desc { get { return "The newest files in Downloads or Desktop. Click one to open it."; } }

        sealed class Recent { public string Path, Name; public DateTime When; public Bitmap Img; }
        volatile Recent[] files = new Recent[0]; volatile bool reading; volatile bool desktop;
        DateTime readAt = DateTime.MinValue;
        Dictionary<string, Bitmap> thumbs = new Dictionary<string, Bitmap>(); // worker only

        static string Downloads
        {
            get
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                {
                    var v = k == null ? null : k.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
                    return v != null ? Environment.ExpandEnvironmentVariables(v) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                }
            }
        }
        string Folder { get { return desktop ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : Downloads; } }

        public override void Tick() { if ((DateTime.UtcNow - readAt).TotalSeconds >= 15) Read(); }

        void Read()
        {
            if (reading) return;
            reading = true; readAt = DateTime.UtcNow;
            bool which = desktop; string dir = Folder;
            var t = new Thread(() =>
            {
                try
                {
                    var next = new Dictionary<string, Bitmap>();
                    var list = new DirectoryInfo(dir).EnumerateFileSystemInfos()
                        .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                        .OrderByDescending(f => f.LastWriteTimeUtc).Take(7)
                        .Select(f => new Recent { Path = f.FullName, Name = f.Name, When = f.LastWriteTime }).ToArray();
                    foreach (Recent r in list)
                    {
                        Bitmap b;
                        string key = r.Path + "|" + r.When.Ticks;
                        if (!thumbs.TryGetValue(key, out b))
                        {
                            try { b = ShellIcons.LoadThumb(r.Path, 64); if (ShellIcons.IsBlank(b)) b = ShellIcons.Load(r.Path, 64); }
                            catch (Exception e) { Program.Log(e); }
                        }
                        r.Img = next[key] = b;
                    }
                    thumbs = next; // dropped bitmaps are left to the collector: the panel may still be drawing them
                    if (which == desktop) files = list;
                }
                catch (Exception e) { Program.Log(e); }
                reading = false;
                if (which != desktop) readAt = DateTime.MinValue;
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(110, 196, 250), Color.FromArgb(50, 140, 220));
            using (var p = RR(new RectangleF(s * 0.18f, s * 0.24f, s * 0.3f, s * 0.18f), s * 0.05f)) g.FillPath(Brushes.White, p);
            using (var p = RR(new RectangleF(s * 0.18f, s * 0.33f, s * 0.64f, s * 0.43f), s * 0.07f)) g.FillPath(Brushes.White, p);
        }

        void Show(bool d)
        {
            if (desktop == d) return;
            desktop = d; files = new Recent[0]; readAt = DateTime.MinValue; Read();
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var tabs = WidgetRow.Buttons(B("Downloads", () => Show(false)), B("Desktop", () => Show(true)));
            tabs.BtnOn = new List<bool> { !desktop, desktop };
            var l = new List<WidgetRow> { tabs };
            Recent[] now = files;
            if (now.Length == 0) l.Add(WidgetRow.Line(reading ? "Loading..." : "No files", ""));
            foreach (Recent each in now)
            {
                Recent r = each;
                l.Add(WidgetRow.Entry(r.Img, Clean(r.Name.Length > 36 ? r.Name.Substring(0, 33) + "..." : r.Name), "", () => Open(r.Path)));
            }
            l.Add(WidgetRow.Buttons(B("Open folder", () => Open(Folder))));
            return l;
        }

        static void Open(string path)
        {
            Widgets.ClosePopover();
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception e) { Program.Log(e); }
        }
    }

    // ===================================================================== Next meeting
    sealed class MeetingWidget : MoreWidget
    {
        public override string Id { get { return "meeting"; } }
        public override string Name { get { return "Next Meeting"; } }
        public override string Desc { get { return "Your next calendar event (Island calendar sources or an open Outlook), with a Join button."; } }
        public override string Category { get { return "Productivity"; } }

        public override void Tick() { CalendarFeed.Ensure(); }
        public override string Sig() { CalEvent e = CalendarFeed.Next; return e == null ? "" : e.Title + "|" + e.Start.Ticks + "|" + (e.Start <= DateTime.Now) + "|" + DateTime.Today.Day; }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(254, 254, 255), Color.FromArgb(232, 232, 238));
            CalEvent e = CalendarFeed.Next;
            string top = e == null ? "NEXT" : e.Start <= DateTime.Now ? "NOW" : e.Start.Date == DateTime.Today ? "TODAY" : e.Start.ToString("ddd").ToUpperInvariant();
            D(g, top, s * 0.16f, FontStyle.Bold, Red, new RectangleF(0, s * 0.14f, s, s * 0.26f), StringAlignment.Center, false);
            D(g, e == null ? "--" : e.Start.ToString("HH:mm"), s * 0.3f, FontStyle.Bold, Color.FromArgb(30, 30, 34), new RectangleF(0, s * 0.42f, s, s * 0.42f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            CalEvent e = CalendarFeed.Next;
            var l = new List<WidgetRow> { WidgetRow.Title("Next Meeting") };
            if (e == null)
            {
                l.Add(WidgetRow.Line(CalendarFeed.HasSource ? "Nothing in the next 48 hours" : "No calendar found yet", ""));
                l.Add(WidgetRow.Buttons(B("Calendar settings", () => { Widgets.ClosePopover(); SettingsForm.ShowSettings("island-widgets"); })));
                return l;
            }
            string title = Clean(e.Title);
            l.Add(WidgetRow.Line(title.Length > 36 ? title.Substring(0, 33) + "..." : title, ""));
            l.Add(WidgetRow.Big(e.Start.ToString("t", CultureInfo.CurrentCulture), e.Start.ToString("dddd, d MMMM", CultureInfo.CurrentCulture) + " until " + e.End.ToString("t", CultureInfo.CurrentCulture)));
            string url = e.JoinUrl;
            if (!string.IsNullOrEmpty(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                l.Add(WidgetRow.Buttons(B("Join", () => { Widgets.ClosePopover(); try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception ex) { Program.Log(ex); } })));
            return l;
        }
    }

    // ===================================================================== Top apps by memory
    sealed class TopAppsWidget : MoreWidget
    {
        public override string Id { get { return "topapps"; } }
        public override string Name { get { return "Top Apps"; } }
        public override string Desc { get { return "The six apps using the most memory. Close asks an app to close its window; nothing is force-quit."; } }
        public override string Category { get { return "System"; } }

        sealed class Use { public string Name; public long Bytes; public bool Window; }
        volatile Use[] apps = new Use[0]; volatile bool reading; DateTime readAt = DateTime.MinValue;

        static bool Protected(string n)
        {
            return n.StartsWith("MacDock", StringComparison.OrdinalIgnoreCase)
                || new[] { "explorer", "dwm", "ApplicationFrameHost", "TextInputHost", "SystemSettings" }.Contains(n, StringComparer.OrdinalIgnoreCase);
        }

        public override void Tick()
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 5) return;
            reading = true; readAt = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(o =>
            {
                try
                {
                    int self = Process.GetCurrentProcess().Id;
                    var by = new Dictionary<string, Use>(StringComparer.OrdinalIgnoreCase);
                    Process[] all = Process.GetProcesses();
                    foreach (Process p in all)
                        try
                        {
                            if (p.Id == 0 || p.Id == self) continue;
                            Use u;
                            if (!by.TryGetValue(p.ProcessName, out u)) by[p.ProcessName] = u = new Use { Name = p.ProcessName };
                            u.Bytes += p.WorkingSet64;
                        }
                        catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    var top = by.Values.OrderByDescending(u => u.Bytes).Take(6).ToArray();
                    foreach (Use u in top) // window lookup only for the six shown
                        u.Window = !Protected(u.Name) && all.Any(p => { try { return p.Id != self && string.Equals(p.ProcessName, u.Name, StringComparison.OrdinalIgnoreCase) && p.MainWindowHandle != IntPtr.Zero; } catch { return false; } });
                    foreach (Process p in all) p.Dispose();
                    apps = top;
                }
                catch (Exception e) { Program.Log(e); }
                reading = false;
            });
        }

        static string Size(long b) { return b >= 1073741824 ? (b / 1073741824.0).ToString("0.0") + " GB" : (b / 1048576) + " MB"; }
        public override string Sig() { Use[] a = apps; return a.Length == 0 ? "" : a[0].Name + "|" + Size(a[0].Bytes); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            Use[] a = apps;
            for (int i = 0; i < 3; i++)
            {
                float frac = a.Length > i && a[0].Bytes > 0 ? (float)a[i].Bytes / a[0].Bytes : 0.2f;
                var r = new RectangleF(s * 0.17f, s * (0.24f + 0.2f * i), s * 0.66f * Math.Max(0.15f, frac), s * 0.12f);
                using (var p = RR(r, r.Height / 2)) using (var b = new SolidBrush(i == 0 ? Color.FromArgb(255, 159, 10) : Blue)) g.FillPath(b, p);
            }
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Top apps by memory") };
            Use[] a = apps;
            if (a.Length == 0) l.Add(WidgetRow.Line("Measuring...", ""));
            foreach (Use each in a)
            {
                Use u = each;
                var row = WidgetRow.Entry(null, Clean(u.Name.Length > 22 ? u.Name.Substring(0, 20) + "..." : u.Name), Size(u.Bytes), null);
                if (u.Window) { row.Side = "Close"; row.OnClick = () => Close(u.Name); }
                l.Add(row);
            }
            return l;
        }

        // A polite close, the same as the window's X button. Never Kill, never MacDock.
        void Close(string name)
        {
            if (Protected(name)) return;
            ThreadPool.QueueUserWorkItem(o =>
            {
                int self = Process.GetCurrentProcess().Id;
                foreach (Process p in Process.GetProcessesByName(name))
                    using (p)
                        try { if (p.Id != self && p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); }
                        catch (Exception e) { Program.Log(e); }
                readAt = DateTime.MinValue;
            });
        }
    }

    // ===================================================================== Wi-Fi
    sealed class WifiWidget : MoreWidget
    {
        public override string Id { get { return "wifi"; } }
        public override string Name { get { return "Wi-Fi"; } }
        public override string Desc { get { return "Network name, signal strength and link speed."; } }
        public override string Category { get { return "System"; } }

        sealed class Link { public string Name; public int Signal; public long Speed; public bool Blocked; }
        volatile Link link; volatile bool reading; DateTime readAt = DateTime.MinValue;

        public override void Tick()
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 20) return;
            reading = true; readAt = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(o =>
            {
                try
                {
                    WifiNetwork n = Wifi.Scan().FirstOrDefault(x => x.Connected);
                    var k = new Link { Blocked = Wifi.LocationBlocked };
                    if (n != null)
                    {
                        k.Name = n.Name; k.Signal = Math.Max(0, Math.Min(100, n.Signal));
                        NetworkInterface a = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => string.Equals(x.Id.Trim('{', '}'), n.Adapter.ToString(), StringComparison.OrdinalIgnoreCase));
                        if (a != null) k.Speed = a.Speed;
                    }
                    link = k;
                }
                catch (Exception e) { Program.Log(e); }
                reading = false;
            });
        }

        public override string Sig() { Link k = link; return k == null || k.Name == null ? "" : k.Name + "|" + (k.Signal / 10); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(52, 150, 255), Color.FromArgb(10, 100, 220));
            Link k = link;
            int bars = k == null || k.Name == null ? 0 : k.Signal > 66 ? 3 : k.Signal > 33 ? 2 : 1;
            float cx = s / 2f, cy = s * 0.7f;
            Color on = Color.White, off = Color.FromArgb(90, 255, 255, 255);
            using (var b = new SolidBrush(bars > 0 ? on : off)) g.FillEllipse(b, cx - s * 0.055f, cy - s * 0.055f, s * 0.11f, s * 0.11f);
            for (int i = 1; i <= 3; i++)
            {
                float r = s * 0.15f * i;
                using (var pen = new Pen(bars >= i ? on : off, s * 0.07f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pen, cx - r, cy - r, 2 * r, 2 * r, 225, 90);
            }
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            Link k = link;
            var l = new List<WidgetRow> { WidgetRow.Title("Wi-Fi") };
            if (k == null) l.Add(WidgetRow.Line("Checking...", ""));
            else if (k.Name == null) l.Add(WidgetRow.Line(k.Blocked ? "Turn on location access to see Wi-Fi" : "Not connected", ""));
            else
            {
                l.Add(WidgetRow.Line("Network", Clean(k.Name)));
                l.Add(WidgetRow.Bar("Signal", k.Signal + "%", k.Signal / 100f, k.Signal > 40 ? Green : Color.FromArgb(255, 159, 10)));
                if (k.Speed > 0) l.Add(WidgetRow.Line("Link speed", (k.Speed / 1000000) + " Mbps"));
            }
            l.Add(WidgetRow.Buttons(B("Wi-Fi settings", () => { Widgets.ClosePopover(); try { Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true }); } catch (Exception e) { Program.Log(e); } })));
            return l;
        }
    }
}
