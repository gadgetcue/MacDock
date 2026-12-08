// Island hub: ties the meeting, download, focus, launcher, battery, sound and app-style features into the island.
// The island calls: CheckHub, HubLive, DrawHubGlow, HubHomeHeight/DrawHubHome, AppsHeight/DrawApps.
// Settings keys (dock.txt): island-meeting, island-downloads, island-dnd, island-launcher, island-battery,
// island-sounds (off by default), island-styles.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class HubCfg
    {
        public static bool Meeting { get { return SetCfg.GetBool("island-meeting", true); } }
        public static bool Downloads { get { return SetCfg.GetBool("island-downloads", true); } }
        public static bool Dnd { get { return SetCfg.GetBool("island-dnd", true); } }
        public static bool DemoLauncher; // the test tour shows the apps list without saving any setting
        public static bool Launcher { get { return DemoLauncher || SetCfg.GetBool("island-launcher", true); } }
        public static bool Battery { get { return SetCfg.GetBool("island-battery", true); } }
        public static bool Sounds { get { return SetCfg.GetBool("island-sounds", false); } }
        public static bool Styles { get { return SetCfg.GetBool("island-styles", true); } }
    }

    sealed partial class IslandForm
    {
        bool hubStarted, appsTab;
        Mode hubMode = Mode.Idle;
        int hubVersion, hubSeen;
        const int HubRow = 38;
        static int HubRowH { get { return (int)(HubRow * Ds); } }

        void StartHub()
        {
            hubStarted = true;
            var t = new Thread(delegate ()
            {
                int tick = 0;
                while (!closing)
                {
                    if (Enabled)
                    {
                        // Each watcher is isolated: one failing never stops the others.
                        try { if (DownloadWatch.Poll(HubCfg.Downloads)) Interlocked.Increment(ref hubVersion); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        try { if (tick % 2 == 0 && MeetingWatch.Poll(HubCfg.Meeting)) Interlocked.Increment(ref hubVersion); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        try { AppStyles.Poll(HubCfg.Styles); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        try { if (HubCfg.Battery) BatteryWatch.Poll(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        try { if (tick % 5 == 0 && HubCfg.Launcher) LaunchData.Poll(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        try { FocusTimer.Poll(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        try { DevicePopPoll(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    }
                    tick++;
                    Thread.Sleep(1000);
                }
            });
            t.IsBackground = true;
            t.Priority = System.Threading.ThreadPriority.BelowNormal;
            t.SetApartmentState(ApartmentState.STA); // shell icons
            t.Start();
        }

        void CheckHub()
        {
            if (!hubStarted) StartHub();
            if (hubMode != mode)
            {
                bool opened = hubMode == Mode.Idle;
                if (opened && HubCfg.Sounds) IslandSounds.Expand();
                if (mode == Mode.Panel)
                {
                    BatteryWatch.Wanted = true;
                    // Hovering a quiet island shows the launcher first.
                    // Only while the island opens on Alerts or the last tab, and the bar offers Apps.
                    string first = IslandTabCfg.Default;
                    if (IslandTabCfg.BarOn && (first == null || first == "alerts") && ListedTabs().Contains("apps"))
                    {
                        appsTab = HubCfg.Launcher && !shelfTab && (!MediaCardOn || Feed.Media == null) && Feed.History.Count == 0 && HubHomeHeight() == 0;
                        if (appsTab) { clipTab = focusTab = false; cardTab = null; }
                    }
                }
                hubMode = mode;
            }
            DownloadItem done = DownloadWatch.TakeFinished();
            if (done != null && HubCfg.Downloads)
                ShowToast("Downloaded", Typography.Safe(done.Name), Color.FromArgb(10, 132, 255), 8, -1, 5, null, delegate { DownloadWatch.Open(done); });
            int v = hubVersion;
            if (v != hubSeen) { hubSeen = v; Wake(); }
        }

        // Something on the island is changing by itself, so it needs repainting while at rest.
        bool HubLive { get { return DownloadWatch.Active || (MeetingWatch.Current != null && mode == Mode.Panel); } }

        // Per-app style: a soft coloured glow around the pill.
        void DrawHubGlow(Graphics g, RectangleF pill, float radius)
        {
            if (!HubCfg.Styles) return;
            Color? c = AppStyles.Current;
            if (c == null) return;
            for (int i = 3; i >= 0; i--)
            {
                float d = i * 1.8f;
                RectangleF r = pill;
                r.Inflate(d, d);
                using (GraphicsPath p = Continuous(r, radius + d))
                using (var pen = new Pen(Color.FromArgb(i == 0 ? 220 : 80 - i * 20, c.Value), i == 0 ? 1.4f : 2.2f))
                    g.DrawPath(pen, p);
            }
        }

        // ---------- home tab sections (meeting, downloads) ----------

        int HubDownloadRows() { return HubCfg.Downloads ? Math.Min(2, DownloadWatch.Items.Length) : 0; }
        bool HubMeetingShown { get { return HubCfg.Meeting && MeetingWatch.Current != null; } }

        int HubHomeHeight() { return (HubMeetingShown ? HubRowH + 6 : 0) + HubDownloadRows() * HubRowH; }

        float DrawHubHome(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            if (HubMeetingShown) { DrawMeeting(g, pill, y, white, gray, alpha, fmt); y += HubRowH + 6; }
            DownloadItem[] items = DownloadWatch.Items;
            for (int i = 0, n = HubDownloadRows(); i < n && i < items.Length; i++) { DrawDownload(g, pill, y, items[i], white, gray, alpha, fmt); y += HubRowH; }
            return y;
        }

        // Round SF-symbol button used by the meeting controls.
        void HubButton(Graphics g, float cx, float cy, string glyph, Color fill, int alpha, Action click)
        {
            float d = 30 * Ds;
            var r = new Rectangle((int)(cx - d / 2), (int)(cy - d / 2), (int)d, (int)d);
            hits.Add(new Hit { Rect = r, Click = click });
            if (!PressFx.On && r.Contains(PointToClient(Cursor.Position))) fill = Color.FromArgb(Math.Min(255, fill.A + 40), fill);
            using (var b = new SolidBrush(A(fill, alpha))) g.FillEllipse(b, r);
            IslandSharp.Hub(g, glyph, cx, cy, 0.8f * Ds, A(Color.White, alpha));
        }
    }
}
