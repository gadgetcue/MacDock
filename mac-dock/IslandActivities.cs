// Live activities: timer, stopwatch, Focus (Pomodoro) session, browser downloads, Explorer file copies and charging.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace MacDock
{
    sealed class DownloadInfo
    {
        public string Name;
        public long Bytes;
        public double Speed; // bytes per second
        public int Count;
    }

    // Watches the Downloads folder for partial files that are growing, and Explorer's copy dialogs.
    static class ActivityFeed
    {
        public static volatile DownloadInfo Download;
        public static volatile int CopyPercent = -1;
        public static volatile string Finished; // a download that just completed, until the island picks it up
        public static volatile bool Enabled = true;

        delegate bool EnumProc(IntPtr h, IntPtr p);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);

        sealed class Part { public long Size; public DateTime Grew = DateTime.MinValue, Seen; public double Speed; }
        static readonly Dictionary<string, Part> parts = new Dictionary<string, Part>(StringComparer.OrdinalIgnoreCase);
        static bool started;

        public static void Ensure()
        {
            if (started) return;
            started = true;
            var t = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        static string DownloadsDir()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                {
                    var v = k == null ? null : k.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
                    if (!string.IsNullOrEmpty(v)) return Environment.ExpandEnvironmentVariables(v);
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        static void Loop()
        {
            string dir = DownloadsDir();
            while (true)
            {
                try
                {
                    if (Enabled) { ScanDownloads(dir); ScanCopy(); }
                    else { Download = null; CopyPercent = -1; }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                Thread.Sleep(1000);
            }
        }

        static void ScanDownloads(string dir)
        {
            DateTime now = DateTime.UtcNow;
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(dir))
                foreach (FileInfo f in new DirectoryInfo(dir).EnumerateFiles("*.*"))
                {
                    string x = f.Extension.ToLowerInvariant();
                    if (x != ".crdownload" && x != ".part" && x != ".partial" && x != ".opdownload" && x != ".download") continue;
                    long len;
                    try { f.Refresh(); len = f.Length; } catch { continue; }
                    present.Add(f.FullName);
                    Part p;
                    // A file first seen now only counts once it grows (or was written in the last few seconds): old leftovers stay quiet.
                    if (!parts.TryGetValue(f.FullName, out p))
                        parts[f.FullName] = new Part { Size = len, Seen = now, Grew = (now - f.LastWriteTimeUtc).TotalSeconds < 5 ? now : DateTime.MinValue };
                    else
                    {
                        double dt = Math.Max(0.2, (now - p.Seen).TotalSeconds);
                        if (len > p.Size) { p.Speed = p.Speed * 0.5 + (len - p.Size) / dt * 0.5; p.Grew = now; }
                        else p.Speed *= 0.5;
                        p.Size = len; p.Seen = now;
                    }
                }

            DownloadInfo best = null;
            int count = 0;
            var gone = new List<string>();
            foreach (var kv in parts)
            {
                bool live = (now - kv.Value.Grew).TotalSeconds < 15;
                if (!present.Contains(kv.Key))
                {
                    gone.Add(kv.Key);
                    string done = kv.Key.Substring(0, kv.Key.LastIndexOf('.'));
                    if (live && File.Exists(done)) Finished = Path.GetFileName(done);
                    continue;
                }
                if (!live) continue;
                count++;
                if (best == null || kv.Value.Size > best.Bytes)
                {
                    string name = Path.GetFileNameWithoutExtension(kv.Key);
                    if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase)) name = "Downloading";
                    best = new DownloadInfo { Name = name, Bytes = kv.Value.Size, Speed = kv.Value.Speed };
                }
            }
            foreach (string k in gone) parts.Remove(k);
            if (best != null) best.Count = count;
            Download = best;
        }

        // Explorer's copy / move dialog titles itself "42% complete".
        static void ScanCopy()
        {
            int found = -1;
            var sb = new StringBuilder(128);
            EnumWindows((h, p) =>
            {
                if (!IsWindowVisible(h)) return true;
                sb.Length = 0;
                GetClassName(h, sb, sb.Capacity);
                if (sb.ToString() != "OperationStatusWindow") return true;
                sb.Length = 0;
                GetWindowText(h, sb, sb.Capacity);
                Match m = Regex.Match(sb.ToString(), @"(\d{1,3})\s*%");
                if (!m.Success) return true;
                found = Math.Min(100, int.Parse(m.Groups[1].Value));
                return false;
            }, IntPtr.Zero);
            CopyPercent = IslandCfg.CopyProgressOn ? found : -1;
        }
    }

    sealed partial class IslandForm
    {
        // The timer and stopwatch live in DeskArt, so the desktop widgets and the Island stay in step.
        static DeskArt.TimerState Tm { get { return DeskArt.SharedTimer; } }
        static DeskArt.TimerState Sw { get { return DeskArt.SharedWatch; } }
        bool timerOn { get { return IslandCfg.TimerOn && Tm.Active; } }
        bool timerPaused { get { return !Tm.Running; } }
        bool swOn { get { return IslandCfg.TimerOn && Sw.Active; } }
        bool swRunning { get { return swOn && Sw.Running; } }
        double timerTotal { get { return Tm.Length; } }
        double TimerRemain { get { return Math.Max(0, Tm.Length - Tm.Elapsed); } }
        double SwElapsed { get { return Sw.Elapsed; } }

        void TimerStart(int minutes) { TimerStartSeconds(minutes * 60); }
        void TimerStartSeconds(double secs) { Tm.Reset(); Tm.Length = secs; Tm.Toggle(); }
        void TimerPause() { if (Tm.Active) Tm.Toggle(); }
        void TimerCancel() { Tm.Reset(); }
        void SwToggle() { if (!Sw.Active) Sw.Reset(); Sw.Toggle(); }
        void SwReset() { Sw.Reset(); }

        void TickActivities()
        {
            ActivityFeed.Enabled = ActivitiesOn;
            DeskArt.TimerCheck(); // rings once, whether the widgets or the Island notice first
            if (Tm.Finished)
            {
                Tm.Finished = false;
                if (IslandCfg.TimerOn && ActivitiesOn) ShowToast("Timer done", Elapsed(timerTotal), Color.FromArgb(255, 159, 10), 5, -1, 8, null, null);
            }
            if (!ActivitiesOn) return;
            ActivityFeed.Ensure();
            ActivityFeed.Finished = null; // finished downloads are announced by the download tracker (island-downloads)
        }

        // ---------- panel rows ----------

        int ActRowH { get { return (int)(36 * Ds); } }
        int QuickRowH { get { return (int)(30 * Ds); } }

        int ActivityCount
        {
            get
            {
                int n = 0;
                if (timerOn) n++;
                if (swOn) n++;
                if (PomoActive) n++;
                if (ActivityFeed.CopyPercent >= 0) n++;
                if (IslandCfg.PowerPopOn && SystemInfo.HasBattery && SystemInfo.Charging) n++;
                return Math.Min(3, n);
            }
        }

        int ActivitiesHeight() { return ActivityCount * ActRowH + (IslandCfg.TimerOn ? QuickRowH + 4 : 0); }

        void DrawActivities(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            float top = pill.Top + y, end = top + ActivityCount * ActRowH;
            Color orange = Color.FromArgb(255, 159, 10), blue = Color.FromArgb(10, 132, 255), green = Color.FromArgb(48, 209, 88);
            if (timerOn && top < end)
            {
                float x = ActivityRow(g, pill, top, "timer", orange, "Timer", Clock(TimerRemain), 1 - TimerRemain / Math.Max(1, timerTotal), alpha);
                x = RoundButton(g, x, top + ActRowH / 2f, "xmark", alpha, TimerCancel);
                RoundButton(g, x, top + ActRowH / 2f, timerPaused ? "play" : "pause", alpha, TimerPause);
                top += ActRowH;
            }
            if (swOn && top < end)
            {
                float x = ActivityRow(g, pill, top, "stopwatch", orange, "Stopwatch", Elapsed(SwElapsed), -1, alpha);
                x = RoundButton(g, x, top + ActRowH / 2f, "xmark", alpha, SwReset);
                RoundButton(g, x, top + ActRowH / 2f, swRunning ? "pause" : "play", alpha, SwToggle);
                top += ActRowH;
            }
            if (PomoActive && top < end)
            {
                bool focus = pomo == PomoState.Focus;
                float x = ActivityRow(g, pill, top, focus ? "target" : "cup", focus ? Color.FromArgb(255, 105, 97) : green, focus ? "Focus session" : "Break", Clock(PomoRemain), 1 - PomoRemain / Math.Max(1, pomoTotal), alpha);
                x = RoundButton(g, x, top + ActRowH / 2f, "xmark", alpha, PomoStop);
                RoundButton(g, x, top + ActRowH / 2f, pomoPaused ? "play" : "pause", alpha, PomoTogglePause);
                top += ActRowH;
            }
            int copy = ActivityFeed.CopyPercent;
            if (copy >= 0 && top < end)
            {
                ActivityRow(g, pill, top, "copy", blue, "Copying files", copy + "%", copy / 100.0, alpha);
                top += ActRowH;
            }
            if (IslandCfg.PowerPopOn && SystemInfo.HasBattery && SystemInfo.Charging && top < end)
            {
                ActivityRow(g, pill, top, "bolt", green, "Charging", SystemInfo.BatteryPercent + "%", SystemInfo.BatteryPercent / 100.0, alpha);
                top += ActRowH;
            }

            if (!IslandCfg.TimerOn) return;
            // Quick start: timer presets and the stopwatch.
            float qy = pill.Top + y + ActivityCount * ActRowH + QuickRowH / 2f + 2, qx = pill.Left + 28;
            TimerRulerButton(g, qx - 2, qy, alpha);
            qx += 16 * Ds;
            // Four presets and a stopwatch chip 1.5x as wide, sharing the row.
            float cw = (pill.Right - 10 - qx - 4 * 6) / 5.5f;
            foreach (int min in new[] { 1, 5, 10, 25 })
            {
                int m = min;
                qx = Chip(g, qx, qy, m + " min", cw, alpha, () => TimerStart(m));
            }
            Chip(g, qx, qy, "Stopwatch", cw * 1.5f, alpha, () => { if (swOn) SwReset(); else SwToggle(); });
        }

        // Glyph, title, value and an optional progress line. Returns the x where buttons may start (right to left).
        float ActivityRow(Graphics g, RectangleF pill, float top, string glyph, Color color, string title, string value, double progress, int alpha)
        {
            var card = new RectangleF(pill.Left + 12, top + 2, pill.Width - 24, ActRowH - 4);
            DrawCard(g, card, alpha);
            float cy = card.Top + card.Height / 2f;
            IslandGlyphs.DrawSharp(g, glyph, card.Left + 20, cy, 0.8f * Ds, A(color, alpha), GlyphPose(glyph));
            var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            float tx = card.Left + 38, valueRight = card.Right - 70 * Ds;
            // The value takes only the width it needs (never under 56 units, so the line below keeps still); the title gets the rest.
            float vx = valueRight - Math.Max(56 * Ds, g.MeasureString(value, boldFont).Width + 8);
            using (var wb = new SolidBrush(A(Color.White, alpha)))
            using (var cb = new SolidBrush(A(color, alpha)))
            {
                g.DrawStringAA(title, Typography.FontFor(bodyFont, title), wb, new RectangleF(tx, card.Top, vx - tx, card.Height - (progress >= 0 ? 4 : 0)), fmt);
                g.DrawStringAA(value, boldFont, cb, new RectangleF(vx, card.Top, valueRight - vx, card.Height), new StringFormat(fmt) { Alignment = StringAlignment.Far });
            }
            if (progress >= 0)
            {
                var track = new RectangleF(tx + 3, card.Bottom - 6, Math.Max(20, vx - tx - 10), 2.5f);
                using (var tb = new SolidBrush(A(Color.FromArgb(50, 255, 255, 255), alpha)))
                using (var path = Layered.RoundedRect(track, track.Height / 2f)) g.FillPath(tb, path);
                float done = (float)(track.Width * Math.Max(0, Math.Min(1, progress)));
                if (done > track.Height)
                    using (var fb = new SolidBrush(A(color, alpha)))
                    using (var path = Layered.RoundedRect(new RectangleF(track.Left, track.Top, done, track.Height), track.Height / 2f)) g.FillPath(fb, path);
            }
            return card.Right - 8;
        }

        float RoundButton(Graphics g, float right, float cy, string glyph, int alpha, Action click)
        {
            float d = 24 * Ds;
            var r = new Rectangle((int)(right - d), (int)(cy - d / 2), (int)d, (int)d);
            hits.Add(new Hit { Rect = r, Click = click });
            bool hot = !PressFx.On && r.Contains(PointToClient(System.Windows.Forms.Cursor.Position));
            using (var b = new SolidBrush(A(Color.FromArgb(hot ? 90 : 48, 255, 255, 255), alpha))) g.FillEllipse(b, r);
            IslandGlyphs.DrawSharp(g, glyph, r.Left + r.Width / 2f, cy, 0.52f * Ds, A(Color.White, alpha));
            return right - d - 6;
        }

        float Chip(Graphics g, float x, float cy, string text, float w, int alpha, Action click)
        {
            float h = 22 * Ds;
            var r = new Rectangle((int)x, (int)(cy - h / 2), (int)w, (int)h);
            hits.Add(new Hit { Rect = r, Click = click });
            bool hot = !PressFx.On && r.Contains(PointToClient(System.Windows.Forms.Cursor.Position));
            using (var path = Layered.RoundedRect(r, r.Height / 2f))
            using (var b = new SolidBrush(A(Color.FromArgb(hot ? 80 : 40, 255, 255, 255), alpha))) g.FillPath(b, path);
            using (var wb = new SolidBrush(A(Color.White, alpha)))
                ButtonLabel(g, text, nameFont, wb, r);
            return x + w + 6;
        }
    }
}
