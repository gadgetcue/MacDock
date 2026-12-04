// The Sensors desktop widget, in the look of the "System" skin of BigSur for Rainmeter: a black rounded tile with
// three thin concentric rings (pink, lime, cyan) for the first three loads, the system temperature in orange at the
// top right, and one bold line per reading in its ring's colour ("CPU 22% - 56° C"). The large view lists every
// reading this PC has, from Windows and, while they run, HWiNFO or LibreHardwareMonitor: click one to show or hide it,
// pick a black or glass background, and recolour each ring and line. The choice is the widget's Data: reading ids in
// the order they were picked, "@glass" for the glass background and "@c0=RRGGBB" (line/ring 0..5) or "@cb=RRGGBB"
// (badge) for a colour of the user's. Readings come from Sensors.cs. Sizes are in 96-dpi units.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MacDock
{
    static partial class DeskArt
    {
        // BigSur's Color1-3, then more for longer lists; orange is the system temperature.
        static readonly Color[] SensorInk =
        {
            Color.FromArgb(240, 34, 106), Color.FromArgb(190, 246, 13), Color.FromArgb(0, 217, 245),
            Color.FromArgb(191, 90, 242), Color.FromArgb(255, 214, 10), Color.FromArgb(235, 235, 245),
        };
        static readonly Color SensorBadge = Color.FromArgb(255, 118, 0);

        // The rings of the skin, outer to inner: inner and outer radius in its 150-unit tile.
        static readonly float[][] SensorRingRadii = { new[] { 23.33f, 30.3f }, new[] { 15f, 21.74f }, new[] { 6.67f, 13.33f } };

        // Readings that share a line with another one: "CPU 22% - 56° C".
        static readonly string[][] SensorPairs =
        {
            new[] { "cpu", "cputemp" }, new[] { "ram", "ramgb" }, new[] { "disk", "disktemp" }, new[] { "gpu", "gputemp", "gpufan" },
        };

        static List<string> SensorChoice(DeskItem i)
        {
            var list = new List<string>();
            foreach (string id in (string.IsNullOrEmpty(i.Data) ? Sensors.Defaults : i.Data).Split(','))
                if (id.Length > 0 && id[0] != '@' && !list.Contains(id)) list.Add(id);
            return list;
        }

        static bool SensorGlass(DeskItem i) { return i.Data != null && ("," + i.Data + ",").Contains(",@glass,"); }

        // What a click on a colour chip steps through: BigSur's colours, then Apple's system colours.
        static readonly Color[] SensorPalette =
        {
            Color.FromArgb(240, 34, 106), Color.FromArgb(190, 246, 13), Color.FromArgb(0, 217, 245), Color.FromArgb(255, 118, 0),
            Color.FromArgb(191, 90, 242), Color.FromArgb(255, 214, 10), Color.FromArgb(10, 132, 255), Color.FromArgb(48, 209, 88),
            Color.FromArgb(255, 69, 58), Color.FromArgb(100, 210, 255), Color.FromArgb(94, 92, 230), Color.FromArgb(235, 235, 245),
        };

        // The colour of each line and ring ("@c0=RRGGBB"...) and of the badge ("@cb=RRGGBB"); the skin's where none is set.
        static Color[] SensorColors(DeskItem i, out Color badge)
        {
            var ink = (Color[])SensorInk.Clone();
            badge = SensorBadge;
            if (string.IsNullOrEmpty(i.Data)) return ink;
            foreach (string token in i.Data.Split(','))
            {
                if (token.Length != 10 || !token.StartsWith("@c") || token[3] != '=') continue;
                int rgb;
                if (!int.TryParse(token.Substring(4), System.Globalization.NumberStyles.HexNumber, null, out rgb)) continue;
                Color c = Color.FromArgb(255, Color.FromArgb(rgb));
                if (token[2] == 'b') badge = c;
                else if (token[2] >= '0' && token[2] < '0' + ink.Length) ink[token[2] - '0'] = c;
            }
            return ink;
        }

        static List<string> SensorColorTokens(DeskItem i)
        {
            var list = new List<string>();
            if (!string.IsNullOrEmpty(i.Data))
                foreach (string token in i.Data.Split(',')) if (token.StartsWith("@c")) list.Add(token);
            return list;
        }

        // slot: "0".."5" for a line, "b" for the badge; the next colour of the palette, or none to go back to the skin's.
        static void StepSensorColor(DeskItem i, string slot, Color now)
        {
            List<string> tokens = SensorColorTokens(i);
            tokens.RemoveAll(t => t.StartsWith("@c" + slot + "="));
            int at = Array.FindIndex(SensorPalette, c => c.ToArgb() == now.ToArgb());
            Color next = SensorPalette[(at + 1) % SensorPalette.Length];
            tokens.Add("@c" + slot + "=" + (next.ToArgb() & 0xFFFFFF).ToString("X6"));
            SaveSensors(i, SensorChoice(i), SensorGlass(i), tokens);
        }

        static void SaveSensors(DeskItem i, List<string> ids, bool glass) { SaveSensors(i, ids, glass, SensorColorTokens(i)); }

        static void SaveSensors(DeskItem i, List<string> ids, bool glass, List<string> colors)
        {
            if (glass) ids.Add("@glass");
            ids.AddRange(colors);
            i.Data = string.Join(",", ids.ToArray());
            DeskWidgets.Save();
        }

        static void ToggleSensor(DeskItem i, string id)
        {
            List<string> list = SensorChoice(i);
            if (!list.Remove(id)) list.Add(id);
            SaveSensors(i, list, SensorGlass(i));
        }

        static string SensorSignature(DeskItem i)
        {
            Sensors.Ensure(string.IsNullOrEmpty(i.Data) ? Sensors.Defaults : i.Data);
            return "sensors" + Sensors.Count + "|" + i.Data;
        }

        sealed class SensorLine { public string Text, Ring; public bool Missing; public double Percent = -1; }

        // The system temperature, when chosen on its own, is the orange badge; the rest are lines, a reading with its partners.
        static List<SensorLine> SensorLines(List<string> chosen, out SensorLine badge)
        {
            badge = null;
            var lines = new List<SensorLine>();
            var done = new HashSet<string>();
            foreach (string id in chosen)
            {
                if (done.Contains(id)) continue;
                string[] pair = Array.Find(SensorPairs, p => Array.IndexOf(p, id) >= 0);
                var ids = new List<string>();
                if (pair != null && chosen.Contains(pair[0])) { foreach (string p in pair) if (chosen.Contains(p)) ids.Add(p); }
                else ids.Add(id);
                var values = new List<string>();
                bool missing = false;
                foreach (string p in ids)
                {
                    done.Add(p);
                    SensorValue v = Sensors.Get(p);
                    if (v == null) missing = true;
                    values.Add(Sensors.Format(v).Replace("°C", "° C").Replace("°F", "° F"));
                }
                SensorValue first = Sensors.Get(ids[0]);
                var line = new SensorLine { Missing = missing };
                if (first != null && first.Unit == "%") { line.Percent = first.Value; line.Ring = ids[0]; }
                if (id == "systemp" && ids.Count == 1 && badge == null) { line.Text = values[0]; badge = line; continue; }
                line.Text = Sensors.Label(ids[0], true) + " " + string.Join(" - ", values.ToArray());
                lines.Add(line);
            }
            return lines;
        }

        static void SensorTile(Graphics g, DeskItem i, RectangleF r, int size)
        {
            if (!SensorGlass(i)) Fill(g, Color.Black, r, Radius);
            SensorLine badge;
            List<SensorLine> lines = SensorLines(SensorChoice(i), out badge);
            Color badgeInk;
            Color[] ink = SensorColors(i, out badgeInk);
            bool hint = !Sensors.External && (lines.Exists(x => x.Missing) || badge != null && badge.Missing);
            if (size == 0)
            {
                const float K = 164f / 150; // the skin's 150-unit tile
                SensorRings(g, 45 * K, 45 * K, K, lines, ink);
                if (badge != null) T(g, badge.Text, 16, true, badgeInk, 100 * K, 10 * K, 164 - 100 * K - 4, 20 * K);
                SensorText(g, lines, 15 * K, 80 * K, 164 - 15 * K - 8, 19 * K, 3, 16, ink);
                return;
            }
            if (size == 1)
            {
                SensorRings(g, 82, 82, 2f, lines, ink);
                float y = 18;
                if (badge != null) { T(g, badge.Text, 17, true, badgeInk, 170, y, 160, 24); y += 28; }
                SensorText(g, lines, 170, y, 160, 24, (int)((150 - y) / 24), 16, ink);
                return;
            }
            SensorRings(g, 100, 100, 2.6f, lines, ink);
            if (badge != null)
            {
                T(g, badge.Text, 34, true, badgeInk, 196, 46, 136, 44);
                T(g, Sensors.Label("systemp", false), 12, true, Dim, 196, 90, 136, 18);
            }
            SensorText(g, lines, 20, 194, 304, 26, 4, 18, ink);
            if (hint) { T(g, "For CPU temperature, run HWiNFO or LibreHardwareMonitor", 10.5f, false, Dim, 16, 302, 312, 30, StringAlignment.Center); return; }
            float top = 194 + Math.Min(4, lines.Count) * 26 + 12; // the graph takes what the lines leave
            if (330 - top >= 24) SensorGraph(g, new RectangleF(20, top, 304, 330 - top), lines, ink);
        }

        // Track and value arc of each ring, outer to inner, for the first three lines that are percentages.
        static void SensorRings(Graphics g, float cx, float cy, float scale, List<SensorLine> lines, Color[] ink)
        {
            int ring = 0;
            for (int k = 0; k < lines.Count && ring < SensorRingRadii.Length; k++)
            {
                if (lines[k].Percent < 0) continue;
                float inner = SensorRingRadii[ring][0] * scale, outer = SensorRingRadii[ring][1] * scale, mid = (inner + outer) / 2;
                var box = new RectangleF(cx - mid, cy - mid, mid * 2, mid * 2);
                Color c = ink[Math.Min(k, ink.Length - 1)];
                using (var track = new Pen(Color.FromArgb(50, c), outer - inner)) g.DrawEllipse(track, box);
                float sweep = (float)(Math.Max(0, Math.Min(100, lines[k].Percent)) * 3.6);
                // the skin starts at 6.4 rad: just below three o'clock, clockwise
                if (sweep > 0.5f) using (var arc = new Pen(c, outer - inner)) g.DrawArc(arc, box, 6.7f, sweep);
                ring++;
            }
        }

        static void SensorText(Graphics g, List<SensorLine> lines, float x, float y, float w, float step, int max, float px, Color[] ink)
        {
            for (int k = 0; k < Math.Min(Math.Max(0, max), lines.Count); k++)
                T(g, lines[k].Text, px, true, ink[Math.Min(k, ink.Length - 1)], x, y + k * step, w, step);
        }

        // The last two minutes of the ringed loads, in their colours.
        static void SensorGraph(Graphics g, RectangleF r, List<SensorLine> lines, Color[] ink)
        {
            for (int k = 0; k < lines.Count && k < 3; k++)
            {
                if (lines[k].Ring == null) continue;
                float[] h = Sensors.History(lines[k].Ring);
                if (h == null) continue;
                var pts = new List<PointF>();
                for (int n = 0; n < h.Length; n++)
                    if (!float.IsNaN(h[n])) pts.Add(new PointF(r.X + n * r.Width / (h.Length - 1), r.Bottom - Math.Max(0, Math.Min(100, h[n])) / 100 * r.Height));
                if (pts.Count < 2) continue;
                using (var pen = new Pen(ink[k], 1.5f) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts.ToArray());
            }
        }

        // Large view: the medium widget, the background choice, then every reading as a button that shows or hides it.
        static void SensorView(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            Sensors.Ensure("*");
            List<string> chosen = SensorChoice(i);
            bool glass = SensorGlass(i);
            var tile = new RectangleF(0, 0, 344, 164);
            GraphicsState state = g.Save();
            g.TranslateTransform((520 - 344) / 2f, 52);
            using (GraphicsPath p = Layered.RoundedRect(tile, Radius)) using (var b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillPath(b, p);
            SensorTile(g, i, tile, 1);
            g.Restore(state);
            T(g, "Background", 12, true, Dim, 28, 226, 120, 28);
            Segment(g, hits, new RectangleF(150, 226, 160, 28), "Black, like BigSur", !glass, () => SaveSensors(i, SensorChoice(i), false), 11);
            Segment(g, hits, new RectangleF(318, 226, 120, 28), "Glass", glass, () => SaveSensors(i, SensorChoice(i), true), 11);
            // one chip per line on the widget, then the badge: a click steps through the palette
            T(g, "Colours", 12, true, Dim, 28, 262, 120, 28);
            SensorLine badge;
            List<SensorLine> lines = SensorLines(chosen, out badge);
            Color badgeInk;
            Color[] ink = SensorColors(i, out badgeInk);
            float chipX = 150;
            for (int k = 0; k < Math.Min(lines.Count, ink.Length); k++)
            {
                string slot = k.ToString();
                Color c = ink[k];
                SensorChip(g, hits, new RectangleF(chipX, 264, 24, 24), c, () => StepSensorColor(i, slot, c));
                chipX += 32;
            }
            if (badge != null)
            {
                Color c = badgeInk;
                chipX += 8;
                SensorChip(g, hits, new RectangleF(chipX, 264, 24, 24), c, () => StepSensorColor(i, "b", c));
                chipX += 32;
            }
            if (SensorColorTokens(i).Count > 0)
                Segment(g, hits, new RectangleF(Math.Max(chipX + 8, 380), 262, 112, 28), "Reset colours", false,
                    () => SaveSensors(i, SensorChoice(i), SensorGlass(i), new List<string>()), 11);
            T(g, "Click a reading to show or hide it on the widget.", 12, true, Dim, 28, 298, 464, 18);
            List<SensorValue> all = Sensors.Available();
            foreach (string id in chosen) if (!all.Exists(v => v.Id == id)) all.Insert(0, new SensorValue { Id = id, Label = Sensors.Label(id, false), Value = double.NaN });
            const int Columns = 2, Visible = 10;
            for (int k = 0; k < Math.Min(Visible, all.Count); k++)
            {
                SensorValue v = all[k];
                string id = v.Id;
                var cell = new RectangleF(24 + (k % Columns) * 238, 320 + (k / Columns) * 34, 232, 29);
                Segment(g, hits, cell, v.Label + "   " + Sensors.Format(double.IsNaN(v.Value) ? null : v), chosen.Contains(id), () => ToggleSensor(i, id), 11);
            }
            string source = Sensors.External
                ? "Source: " + Sensors.Source + " and Windows." + (all.Count > Visible ? " Showing " + Visible + " of " + all.Count + " readings." : "")
                : "Source: Windows. For CPU and motherboard temperatures, run HWiNFO (with Shared Memory Support) or LibreHardwareMonitor.";
            T(g, source, 11, false, Dim, 28, 496, 464, 44);
        }

        static void SensorChip(Graphics g, List<KeyValuePair<RectangleF, Action>> hits, RectangleF r, Color c, Action click)
        {
            using (var b = new SolidBrush(c)) g.FillEllipse(b, r);
            using (var ring = new Pen(Color.FromArgb(90, 255, 255, 255), 1f)) g.DrawEllipse(ring, r);
            hits.Add(new KeyValuePair<RectangleF, Action>(r, click));
        }
    }
}
