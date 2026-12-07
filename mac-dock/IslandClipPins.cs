// Pinned clipboard items: they stay at the top, survive "Clear all" and the history limit. Pinned text is also kept
// across restarts (%APPDATA% settings folder, island-clip-pins.txt); pictures and files last for this run.
// Only used while clipboard history is on. Switch (dock.txt): island-clippins.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

namespace MacDock
{
    sealed partial class IslandForm
    {
        static bool ClipPinsOn { get { return SetCfg.GetBool("island-clippins", true); } }
        static string ClipPinFile { get { return Path.Combine(AppPaths.DataDir, "island-clip-pins.txt"); } }
        bool clipPinsLoaded;

        void LoadClipPins()
        {
            if (!ClipOn) { clipPinsLoaded = false; return; }
            if (clipPinsLoaded || !ClipPinsOn) return;
            clipPinsLoaded = true;
            try
            {
                if (!File.Exists(ClipPinFile)) return;
                foreach (string line in File.ReadAllLines(ClipPinFile))
                {
                    string text = Encoding.UTF8.GetString(Convert.FromBase64String(line));
                    if (clips.Any(c => c.Text == text)) continue;
                    string label = System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");
                    if (label.Length > 120) label = label.Substring(0, 120);
                    clips.Add(new ClipEntry { Text = text, Label = Typography.Safe(label), Sub = "Text", Key = "t:" + text, Pinned = true });
                }
                ClipSortPins();
            }
            catch (Exception ex) { Program.Log("Clipboard pins: " + ex.Message); }
        }

        void ClipTogglePin(ClipEntry c)
        {
            c.Pinned = !c.Pinned;
            ClipSortPins();
            try
            {
                SettingsStore.WriteLines(ClipPinFile, clips.Where(x => x.Pinned && x.Text != null && x.Text.Length <= 20000)
                    .Select(x => Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Text))).ToArray());
            }
            catch (Exception ex) { Program.Log("Clipboard pins: " + ex.Message); }
        }

        void ClipSortPins()
        {
            List<ClipEntry> sorted = clips.OrderByDescending(c => c.Pinned).ToList();
            clips.Clear();
            clips.AddRange(sorted);
        }

        void ClipClearUnpinned()
        {
            for (int i = clips.Count - 1; i >= 0; i--) if (!clips[i].Pinned) ClipRemove(i);
            clipPressed = null;
            clipScroll = 0;
        }

        // pin.fill, tilted as in iOS.
        void DrawPin(Graphics g, float cx, float cy, float s, Color c)
        {
            var state = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(40);
            g.ScaleTransform(s, s);
            using (var b = new SolidBrush(c))
            using (var p = new Pen(c, 1.5f))
            {
                g.FillPolygon(b, new[] { new PointF(-3, -7), new PointF(3, -7), new PointF(2, -1.5f), new PointF(5, 1.5f), new PointF(-5, 1.5f), new PointF(-2, -1.5f) });
                g.DrawLine(p, 0, 1.5f, 0, 7.5f);
            }
            g.Restore(state);
        }
    }
}
