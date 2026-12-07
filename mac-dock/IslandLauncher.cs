// Island "Apps" tab: pinned apps, recent files and device batteries.
// Setting (dock.txt): island-pins, paths separated by '|'. Unset: the first apps in the Dock.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MacDock
{
    sealed class LaunchEntry
    {
        public string Path, Name;
        public Bitmap Icon;
    }

    static class LaunchData
    {
        public const int MaxPins = 7;
        public static volatile LaunchEntry[] Pins = new LaunchEntry[0];
        public static volatile LaunchEntry[] Recent = new LaunchEntry[0];
        static readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        public static List<string> PinPaths()
        {
            var list = new List<string>();
            string v = SetCfg.Get("island-pins");
            if (v != null)
            {
                foreach (string p in v.Split('|')) if (p.Trim().Length > 0) list.Add(p.Trim());
                return list;
            }
            bool apps = false;
            foreach (string raw in File.ReadAllLines(AppPaths.Config))
            {
                string line = raw.Trim();
                if (line == "---") break;
                if (line.StartsWith("[")) { apps = line == "[apps]"; continue; }
                if (!apps || line.Length == 0 || line[0] == '#' || line[0] == '@') continue;
                int bar = line.IndexOf('|');
                string path = Environment.ExpandEnvironmentVariables(bar < 0 ? line : line.Substring(bar + 1).Trim());
                if (File.Exists(path)) list.Add(path);
                if (list.Count == MaxPins) break;
            }
            return list;
        }

        public static void Poll()
        {
            var pins = new List<LaunchEntry>();
            foreach (string p in PinPaths())
            {
                if (pins.Count == MaxPins) break;
                pins.Add(Entry(p, System.IO.Path.GetFileNameWithoutExtension(p)));
            }
            Pins = pins.ToArray();

            var recent = new List<LaunchEntry>();
            var files = new List<FileInfo>(new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.Recent)).GetFiles("*.lnk"));
            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            foreach (FileInfo f in files)
            {
                string name = System.IO.Path.GetFileNameWithoutExtension(f.Name);
                if (System.IO.Path.GetExtension(name).Length < 2) continue; // folders and shell places
                recent.Add(Entry(f.FullName, name));
                if (recent.Count == 3) break;
            }
            Recent = recent.ToArray();
        }

        static LaunchEntry Entry(string path, string name)
        {
            Bitmap bmp;
            if (!icons.TryGetValue(path, out bmp))
            {
                try { bmp = ShellIcons.Load(path, 128); if (ShellIcons.IsBlank(bmp)) bmp = null; } catch { bmp = null; }
                if (bmp == null) try { bmp = ShellIcons.Generic(name, 128); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                icons[path] = bmp;
            }
            return new LaunchEntry { Path = path, Name = Typography.Safe(name), Icon = bmp };
        }

        public static void Open(string path)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
        }
    }

    sealed partial class IslandForm
    {
        bool AppsTabOn { get { return HubCfg.Launcher || HubCfg.Battery; } }
        int PinRowH { get { return (int)(46 * Ds); } }
        int RecentRowH { get { return (int)(26 * Ds); } }

        int AppsHeight()
        {
            int h = 0;
            h += HubCfg.Launcher ? PinRowH + Math.Max(1, LaunchData.Recent.Length) * RecentRowH + 4 : 2 * PinRowH;
            if (BatteriesShown) h += BatteryHeight;
            return h + 8;
        }

        // Device batteries share the Apps tab, only while some device reports one (never as the tab's whole content).
        bool BatteriesShown { get { return HubCfg.Battery && BatteryWatch.Devices.Length > 0; } }

        void DrawApps(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            Point cur = PointToClient(Cursor.Position);
            if (HubCfg.Launcher)
            {
                LaunchEntry[] pins = LaunchData.Pins, recent = LaunchData.Recent;
                float cell = (pill.Width - 24) / LaunchData.MaxPins, x0 = pill.Left + 12 + (LaunchData.MaxPins - pins.Length) * cell / 2f;
                for (int i = 0; i < pins.Length; i++)
                {
                    LaunchEntry e = pins[i];
                    var r = new Rectangle((int)(x0 + i * cell), (int)(pill.Top + y + 2), (int)cell, PinRowH - 4);
                    hits.Add(new Hit { Rect = r, Click = () => { LaunchData.Open(e.Path); mode = Mode.Idle; } });
                    float s = (r.Contains(cur) ? 38 : 32) * Ds; // the hovered icon grows, like the Dock
                    if (e.Icon != null) HubImage(g, e.Icon, new RectangleF(r.Left + (r.Width - s) / 2f, r.Top + (r.Height - s) / 2f, s, s), alpha);
                }
                y += PinRowH;
                if (recent.Length == 0) g.DrawStringAA("No recent files", nameFont, gray, new RectangleF(pill.Left + 22, pill.Top + y, pill.Width - 44, RecentRowH), fmt);
                for (int i = 0; i < recent.Length; i++)
                {
                    LaunchEntry e = recent[i];
                    var r = new Rectangle((int)pill.Left + 10, (int)(pill.Top + y + i * RecentRowH), (int)pill.Width - 20, RecentRowH);
                    hits.Add(new Hit { Rect = r, Click = () => { LaunchData.Open(e.Path); mode = Mode.Idle; } });
                    if (r.Contains(cur))
                        using (var path = Layered.RoundedRect(r, 8))
                        using (var fb = new SolidBrush(A(Color.FromArgb(34, 255, 255, 255), alpha)))
                            g.FillPath(fb, path);
                    float s = 17 * Ds;
                    if (e.Icon != null) HubImage(g, e.Icon, new RectangleF(r.Left + 12, r.Top + (r.Height - s) / 2f, s, s), alpha);
                    g.DrawStringAA(e.Name, Typography.FontFor(nameFont, e.Name), white, new RectangleF(r.Left + 20 + s, r.Top, r.Width - 32 - s, r.Height), fmt);
                }
                y += Math.Max(1, recent.Length) * RecentRowH + 4;
            }
            else
            {
                // The apps list is switched off in Settings: say so, and offer to switch it on.
                var mid = new StringFormat(fmt) { Alignment = StringAlignment.Center };
                g.DrawStringAA("Pinned apps and recent files are off", nameFont, gray, new RectangleF(pill.Left + 22, pill.Top + y, pill.Width - 44, PinRowH), mid);
                var on = new Rectangle((int)(pill.Left + pill.Width / 2 - 55 * Ds), (int)(pill.Top + y + PinRowH + 4), (int)(110 * Ds), (int)(28 * Ds));
                hits.Add(new Hit { Rect = on, Click = () => { SetCfg.SetBool("island-launcher", true); } });
                using (var path = Layered.RoundedRect(on, on.Height / 2f))
                using (var fb = new SolidBrush(A(Color.FromArgb(!PressFx.On && on.Contains(cur) ? 255 : 220, 10, 132, 255), alpha)))
                    g.FillPath(fb, path);
                g.DrawStringAA("Show apps", nameFont, white, on, mid);
                y += 2 * PinRowH;
            }
            if (BatteriesShown) DrawBatteries(g, pill, y, white, gray, alpha);
        }

        static void HubImage(Graphics g, Bitmap bmp, RectangleF r, int alpha)
        {
            using (var ia = new System.Drawing.Imaging.ImageAttributes())
            {
                ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = alpha / 255f });
                g.DrawImage(bmp, Rectangle.Round(r), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
            }
        }
    }
}
