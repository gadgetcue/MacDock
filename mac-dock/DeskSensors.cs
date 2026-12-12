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

        // The widget's options: every "@" token but the glass background ("@c0=FF0000", "@every=5", "@rings=4", "@low").
        static List<string> SensorTokens(DeskItem i)
        {
            var list = new List<string>();
            if (!string.IsNullOrEmpty(i.Data))
                foreach (string token in i.Data.Split(',')) if (token.StartsWith("@") && token != "@glass") list.Add(token);
            return list;
        }

        // "@name=value" gives value, a bare "@name" gives "", none gives null.
        static string SensorOption(DeskItem i, string name)
        {
            foreach (string token in SensorTokens(i))
            {
                if (token == "@" + name) return "";
                if (token.StartsWith("@" + name + "=")) return token.Substring(name.Length + 2);
            }
            return null;
        }

        // value null removes the option, "" sets a bare flag.
        static void SetSensorOption(DeskItem i, string name, string value)
        {
            List<string> tokens = SensorTokens(i);
            tokens.RemoveAll(t => t == "@" + name || t.StartsWith("@" + name + "="));
            if (value != null) tokens.Add(value.Length == 0 ? "@" + name : "@" + name + "=" + value);
            SaveSensors(i, SensorChoice(i), SensorGlass(i), tokens);
        }

        static int SensorNumber(DeskItem i, string name, int otherwise, int min, int max)
        {
            int n;
            return int.TryParse(SensorOption(i, name), out n) && n >= min && n <= max ? n : otherwise;
        }

        // How often the widget reads its sensors, in seconds; the choices in the large view.
        static readonly int[] SensorIntervals = { 1, 2, 5, 10, 30, 60 };
        static int SensorInterval(DeskItem i) { return SensorNumber(i, "every", Sensors.DefaultInterval / 1000, 1, 3600); }
        static bool SensorLow(DeskItem i) { return SensorOption(i, "low") != null; }
        static int SensorRingCount(DeskItem i) { return SensorNumber(i, "rings", 3, 1, 5); }

        // slot: "0".."5" for a line, "b" for the badge: the next colour of the palette.
        static void StepSensorColor(DeskItem i, string slot, Color now)
        {
            int at = Array.FindIndex(SensorPalette, c => c.ToArgb() == now.ToArgb());
            Color next = SensorPalette[(at + 1) % SensorPalette.Length];
            SetSensorOption(i, "c" + slot, (next.ToArgb() & 0xFFFFFF).ToString("X6"));
        }

        static void ResetSensorColors(DeskItem i)
        {
            List<string> tokens = SensorTokens(i);
            tokens.RemoveAll(t => t.Length == 10 && t.StartsWith("@c") && t[3] == '=');
            SaveSensors(i, SensorChoice(i), SensorGlass(i), tokens);
        }

        static bool HasSensorColors(DeskItem i) { return SensorTokens(i).Exists(t => t.Length == 10 && t.StartsWith("@c") && t[3] == '='); }

        static void SaveSensors(DeskItem i, List<string> ids, bool glass) { SaveSensors(i, ids, glass, SensorTokens(i)); }

        static void SaveSensors(DeskItem i, List<string> ids, bool glass, List<string> tokens)
        {
            if (glass) ids.Add("@glass");
            ids.AddRange(tokens);
            i.Data = string.Join(",", ids.ToArray());
            DeskWidgets.Save();
        }

        static void ToggleSensor(DeskItem i, string id)
        {
            List<string> list = SensorChoice(i);
            if (!list.Remove(id)) list.Add(id);
            SaveSensors(i, list, SensorGlass(i));
        }

        // Asks the sampler for this widget's readings, at its pace and cost.
        static void SensorEnsure(DeskItem i)
        {
            Sensors.Ensure(string.Join(",", SensorChoice(i).ToArray()), SensorInterval(i) * 1000, SensorLow(i));
        }

        static string SensorSignature(DeskItem i)
        {
            SensorEnsure(i);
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
            int rings = SensorRingCount(i);
            bool hint = !Sensors.External && (lines.Exists(x => x.Missing) || badge != null && badge.Missing);
            if (size == 0)
            {
                const float K = 164f / 150; // the skin's 150-unit tile
                SensorRings(g, 45 * K, 45 * K, K, lines, ink, rings);
                if (badge != null) T(g, badge.Text, 16, true, badgeInk, 100 * K, 10 * K, 164 - 100 * K - 4, 20 * K);
                SensorText(g, lines, 15 * K, 80 * K, 164 - 15 * K - 8, 19 * K, 3, 16, ink);
                return;
            }
            if (size == 1)
            {
                SensorRings(g, 82, 82, 2f, lines, ink, rings);
                float y = 18;
                if (badge != null) { T(g, badge.Text, 17, true, badgeInk, 170, y, 160, 24); y += 28; }
                // five lines fit when they are a little tighter
                float step = lines.Count > (int)((150 - y) / 24) ? 20 : 24;
                SensorText(g, lines, 170, y, 160, step, (int)((150 - y) / step), step < 24 ? 15 : 16, ink);
                return;
            }
            SensorRings(g, 100, 100, 2.6f, lines, ink, rings);
            if (badge != null)
            {
                T(g, badge.Text, 34, true, badgeInk, 196, 46, 136, 44);
                T(g, Sensors.Label("systemp", false), 12, true, Dim, 196, 90, 136, 18);
            }
            int shown = Math.Max(4, rings);
            SensorText(g, lines, 20, 194, 304, 26, shown, 18, ink);
            if (hint) { T(g, "For CPU temperature, run HWiNFO or LibreHardwareMonitor", 10.5f, false, Dim, 16, 302, 312, 30, StringAlignment.Center); return; }
            float top = 194 + Math.Min(shown, lines.Count) * 26 + 12; // the graph takes what the lines leave
            if (330 - top >= 24 && !SensorLow(i)) SensorGraph(g, new RectangleF(20, top, 304, 330 - top), lines, ink);
        }

        // Inner and outer radius of each ring, outer to inner: the skin's three, or four or five sharing the same disc.
        static float[][] SensorRadii(int count)
        {
            if (count <= 3) return SensorRingRadii;
            const float Outer = 31.5f, Inner = 4.5f, Gap = 1.5f;
            float width = (Outer - Inner - Gap * (count - 1)) / count;
            var radii = new float[count][];
            for (int k = 0; k < count; k++) { float o = Outer - k * (width + Gap); radii[k] = new[] { o - width, o }; }
            return radii;
        }

        // Track and value arc of each ring, outer to inner, for the first lines (up to count) that are percentages.
        static void SensorRings(Graphics g, float cx, float cy, float scale, List<SensorLine> lines, Color[] ink, int count)
        {
            float[][] radii = SensorRadii(count);
            int ring = 0;
            for (int k = 0; k < lines.Count && ring < Math.Min(count, radii.Length); k++)
            {
                if (lines[k].Percent < 0) continue;
                float inner = radii[ring][0] * scale, outer = radii[ring][1] * scale, mid = (inner + outer) / 2;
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
            for (int k = 0; k < lines.Count && k < 5; k++)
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

        static readonly Dictionary<string, int> sensorPages = new Dictionary<string, int>(); // page of the readings list, by widget

        // Large view: the medium widget, its options (background, rings, colours, refresh, resources), then every
        // reading as a button that shows or hides it, a page at a time.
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

            const float Left = 130, Px = 11;
            T(g, "Background", 12, true, Dim, 28, 226, 100, 28);
            Segment(g, hits, new RectangleF(Left, 226, 66, 28), "Black", !glass, () => SaveSensors(i, SensorChoice(i), false), Px);
            Segment(g, hits, new RectangleF(Left + 72, 226, 66, 28), "Glass", glass, () => SaveSensors(i, SensorChoice(i), true), Px);
            T(g, "Rings", 12, true, Dim, 290, 226, 50, 28);
            int rings = SensorRingCount(i);
            for (int n = 1; n <= 5; n++)
            {
                string value = n.ToString();
                Segment(g, hits, new RectangleF(340 + (n - 1) * 34, 226, 30, 28), value, n == rings, () => SetSensorOption(i, "rings", value == "3" ? null : value), Px);
            }

            // one chip per line on the widget, then the badge: a click steps through the palette
            T(g, "Colours", 12, true, Dim, 28, 260, 100, 28);
            SensorLine badge;
            List<SensorLine> lines = SensorLines(chosen, out badge);
            Color badgeInk;
            Color[] ink = SensorColors(i, out badgeInk);
            float chipX = Left;
            for (int k = 0; k < Math.Min(lines.Count, ink.Length); k++)
            {
                string slot = k.ToString();
                Color c = ink[k];
                SensorChip(g, hits, new RectangleF(chipX, 262, 24, 24), c, () => StepSensorColor(i, slot, c));
                chipX += 32;
            }
            if (badge != null)
            {
                Color c = badgeInk;
                chipX += 8;
                SensorChip(g, hits, new RectangleF(chipX, 262, 24, 24), c, () => StepSensorColor(i, "b", c));
                chipX += 32;
            }
            if (HasSensorColors(i))
                Segment(g, hits, new RectangleF(Math.Max(chipX + 8, 392), 260, 110, 28), "Reset colours", false, () => ResetSensorColors(i), Px);

            T(g, "Refresh", 12, true, Dim, 28, 294, 100, 28);
            int every = SensorInterval(i);
            for (int k = 0; k < SensorIntervals.Length; k++)
            {
                int seconds = SensorIntervals[k];
                Segment(g, hits, new RectangleF(Left + k * 62, 294, 56, 28), seconds + " s", seconds == every,
                    () => SetSensorOption(i, "every", seconds * 1000 == Sensors.DefaultInterval ? null : seconds.ToString()), Px);
            }

            T(g, "Resources", 12, true, Dim, 28, 328, 100, 28);
            bool low = SensorLow(i);
            Segment(g, hits, new RectangleF(Left, 328, 104, 28), "Standard", !low, () => SetSensorOption(i, "low", null), Px);
            Segment(g, hits, new RectangleF(Left + 110, 328, 104, 28), "Minimum", low, () => SetSensorOption(i, "low", ""), Px);
            T(g, low ? "Every 10 s+, no graph" : "Only what is shown",
                9.5f, false, Dim, Left + 222, 326, 520 - Left - 222 - 18, 32);

            T(g, "Click a reading to show or hide it on the widget.", 12, true, Dim, 28, 364, 464, 18);
            List<SensorValue> all = Sensors.Available();
            foreach (string id in chosen) if (!all.Exists(v => v.Id == id)) all.Insert(0, new SensorValue { Id = id, Label = Sensors.Label(id, false), Value = double.NaN });
            const int Columns = 2, PerPage = 8;
            int pages = Math.Max(1, (all.Count + PerPage - 1) / PerPage), page;
            if (!sensorPages.TryGetValue(i.Id ?? "", out page) || page >= pages) page = 0;
            for (int k = page * PerPage; k < Math.Min((page + 1) * PerPage, all.Count); k++)
            {
                SensorValue v = all[k];
                string id = v.Id;
                int n = k - page * PerPage;
                var cell = new RectangleF(24 + (n % Columns) * 238, 386 + (n / Columns) * 34, 232, 29);
                Segment(g, hits, cell, v.Label + "   " + Sensors.Format(double.IsNaN(v.Value) ? null : v), chosen.Contains(id), () => ToggleSensor(i, id), Px);
            }
            string source = Sensors.External
                ? "Source: " + Sensors.Source + " and Windows." + (pages > 1 ? " Page " + (page + 1) + " of " + pages + ", " + all.Count + " readings." : "")
                : "Source: Windows. For CPU and motherboard temperatures, run HWiNFO (with Shared Memory Support) or LibreHardwareMonitor.";
            if (pages > 1)
            {
                string key = i.Id ?? "";
                int at = page;
                Segment(g, hits, new RectangleF(406, 522, 40, 26), "‹", false, () => sensorPages[key] = (at + pages - 1) % pages, 13);
                Segment(g, hits, new RectangleF(452, 522, 40, 26), "›", false, () => sensorPages[key] = (at + 1) % pages, 13);
            }
            T(g, source, 10.5f, false, Dim, 28, 520, pages > 1 ? 370 : 464, 36);
        }

        static void SensorChip(Graphics g, List<KeyValuePair<RectangleF, Action>> hits, RectangleF r, Color c, Action click)
        {
            using (var b = new SolidBrush(c)) g.FillEllipse(b, r);
            using (var ring = new Pen(Color.FromArgb(90, 255, 255, 255), 1f)) g.DrawEllipse(ring, r);
            hits.Add(new KeyValuePair<RectangleF, Action>(r, click));
        }
    }
}
