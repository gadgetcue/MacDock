// Menu bar privacy indicator, as on macOS: orange dot while the microphone is in use, green while the camera is.
// Reads the same consent store as the island (PrivacyScan, IslandPrivacy.cs), on a worker every 1.5 s.
// Hover or click the dots for the app names. Switch: Settings > Menu bar > Icons (@bar-hidden "privacy").

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class TopBar
    {
        volatile List<CapUse> privacyUses = new List<CapUse>();
        int privacyPolling;
        MacTip privacyTip;
        string privacyTipShown;

        void PollPrivacy()
        {
            if (BarLayout.Hidden().Contains("privacy")) { privacyUses = new List<CapUse>(); return; }
            if (System.Threading.Interlocked.Exchange(ref privacyPolling, 1) == 1) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try { privacyUses = PrivacyScan.Run().Where(u => u.Kind < 2).OrderBy(u => u.Kind).ToList(); }
                finally { privacyPolling = 0; }
            });
        }

        static string PrivacyLine(CapUse u) { return (u.Kind == 0 ? "Microphone: " : "Camera: ") + u.App; }

        string PrivacyText() { return string.Join("\n", privacyUses.Select(PrivacyLine).ToArray()); }

        // Takes no room while nothing is in use.
        void DrawPrivacy(Graphics g, ref float right)
        {
            List<CapUse> uses = privacyUses;
            if (uses.Count == 0) return;
            float edge = right;
            foreach (int kind in new[] { 1, 0 }) // laid out from the right: mic ends up left of camera
            {
                if (!uses.Exists(u => u.Kind == kind)) continue;
                right -= 8;
                using (var br = new SolidBrush(kind == 0 ? Color.FromArgb(255, 159, 10) : Color.FromArgb(48, 209, 88)))
                    g.FillEllipse(br, right, 11, 8, 8);
                right -= 4;
            }
            right += 4;
            AddHit("privacy", right - 6, edge - right + 12, OpenPrivacyMenu);
            right -= 12;
        }

        void HoverPrivacy(Point local)
        {
            RectangleF r;
            string text = popup == null && iconRects.TryGetValue("privacy", out r) && r.Contains(local.X, local.Y) ? PrivacyText() : null;
            if (text == privacyTipShown) return;
            privacyTipShown = text;
            if (privacyTip == null) privacyTip = new MacTip();
            privacyTip.Say(text, new Point(PointToScreen(local).X, Bottom + 4));
        }

        void OpenPrivacyMenu()
        {
            ClosePanel();
            RectangleF r;
            if (!iconRects.TryGetValue("privacy", out r)) return;
            if (PopupOpening != null) PopupOpening();
            var m = privacyUses.Select(u => MenuEntry.Item(PrivacyLine(u), null, () => SettingsOpen(u.Kind == 0 ? "ms-settings:privacy-microphone" : "ms-settings:privacy-webcam"))).ToList();
            if (m.Count == 0) return;
            popup = new MenuPopup(m, new Point(Left + Math.Min((int)r.Left, Width - 260), Top + BarHeight + 2), BarHeight, () => { popup = null; lastKey = null; });
            popup.Show();
        }

        static void SettingsOpen(string uri)
        {
            try { System.Diagnostics.Process.Start(uri); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }
}
