// Dock widgets, stage 2 batch 3. No network. Written for C# 5.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    abstract class TextWidget : MoreWidget
    {
        protected static List<string> Wrap(string text, int width)
        {
            var lines = new List<string>(); string cur = "";
            foreach (string word in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (cur.Length > 0 && cur.Length + 1 + word.Length > width) { lines.Add(cur); cur = ""; }
                cur = cur.Length == 0 ? word : cur + " " + word;
            }
            if (cur.Length > 0) lines.Add(cur);
            return lines;
        }

        protected static string Cut(string s, int n) { return s.Length > n ? s.Substring(0, n - 3) + "..." : s; }

        // Lines of a data file, or null when it exists but cannot be read (so it is never overwritten with nothing).
        protected static string[] ReadData(string name)
        {
            try { string f = DataFile(name); return File.Exists(f) ? File.ReadAllLines(f, Encoding.UTF8) : new string[0]; }
            catch (Exception e) { Program.Log(e); return null; }
        }

        protected static void WriteData(string name, string[] lines)
        {
            try { Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteLines(DataFile(name), lines, Encoding.UTF8); }
            catch (Exception e) { Program.Log(e); }
        }
    }

    // ===================================================================== Habit tracker
    sealed class HabitWidget : TextWidget
    {
        public override string Id { get { return "habits"; } }
        public override string Name { get { return "Habit Tracker"; } }
        public override string Desc { get { return "Three daily habits with check-ins and streaks."; } }
        public override string Category { get { return "Productivity"; } }

        sealed class Habit { public string Name; public HashSet<string> Days = new HashSet<string>(); }
        List<Habit> list;
        static string Key(DateTime d) { return d.ToString("yyyyMMdd", CultureInfo.InvariantCulture); }

        List<Habit> Habits
        {
            get
            {
                if (list != null) return list;
                var l = new List<Habit>();
                string[] lines = ReadData("widget-habits.txt");
                foreach (string line in lines ?? new string[0])
                {
                    int bar = line.LastIndexOf('|');
                    if (bar <= 0 || l.Count == 3) continue;
                    var h = new Habit { Name = line.Substring(0, bar) };
                    foreach (string d in line.Substring(bar + 1).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) h.Days.Add(d);
                    l.Add(h);
                }
                foreach (string n in new[] { "Drink water", "Exercise", "Read" }.Skip(l.Count)) l.Add(new Habit { Name = n });
                if (lines != null) list = l;
                return l;
            }
        }

        void Save()
        {
            if (list == null) return;
            WriteData("widget-habits.txt", list.Select(h => h.Name + "|" + string.Join(",", h.Days.OrderBy(d => d).ToArray())).ToArray());
        }

        static int Streak(Habit h)
        {
            DateTime d = DateTime.Today;
            if (!h.Days.Contains(Key(d))) d = d.AddDays(-1);
            int n = 0;
            while (h.Days.Contains(Key(d))) { n++; d = d.AddDays(-1); }
            return n;
        }

        int Done { get { string t = Key(DateTime.Today); return Habits.Count(h => h.Days.Contains(t)); } }
        public override string Sig() { return Key(DateTime.Today) + "|" + Done; }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            var r = new RectangleF(s * 0.17f, s * 0.17f, s * 0.66f, s * 0.66f);
            using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255), s * 0.09f)) g.DrawEllipse(pen, r);
            if (Done > 0) using (var pen = new Pen(Green, s * 0.09f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(pen, r, -90, 360f * Done / 3);
            D(g, Done + "/3", s * 0.22f, FontStyle.Bold, Color.White, new RectangleF(0, 0, s, s), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Habits - " + Done + " of 3 today") };
            string today = Key(DateTime.Today);
            foreach (Habit each in Habits)
            {
                Habit h = each;
                int n = Streak(h);
                var row = WidgetRow.Entry(null, Cut(Clean(h.Name), 22), n + (n == 1 ? " day" : " days"), () => { if (!h.Days.Remove(today)) h.Days.Add(today); Save(); });
                row.Side = h.Days.Contains(today) ? "Done" : "Check";
                l.Add(row);
            }
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Edit 1", () => Dialog(() => Edit(0))), B("Edit 2", () => Dialog(() => Edit(1))), B("Edit 3", () => Dialog(() => Edit(2)))));
            return l;
        }

        void Edit(int i)
        {
            string t = RenameBox.Show(Habits[i].Name, "Habit name");
            if (t == null || t.Trim().Length == 0) return;
            Habits[i].Name = t.Trim(); Save();
        }
    }

    // ===================================================================== Screen time
    sealed class ScreenTimeWidget : TextWidget
    {
        public override string Id { get { return "screentime"; } }
        public override string Name { get { return "Screen Time"; } }
        public override string Desc { get { return "Today's active time and top apps, counted on this PC only."; } }
        public override string Category { get { return "Media and fun"; } }

        // The tracker (ScreenTime.cs) is shared with the island card.
        public override void Tick() { ScreenUse.Start(); }
        public override string Sig() { return ScreenUse.Span(ScreenUse.Read(false).Total); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(94, 92, 230), Color.FromArgb(54, 52, 160));
            int total = ScreenUse.Read(false).Total;
            D(g, total >= 3600 ? (total / 3600.0).ToString("0.0") + "h" : (total / 60) + "m", s * 0.28f, FontStyle.Bold, Color.White, new RectangleF(0, s * 0.14f, s, s * 0.5f), StringAlignment.Center, false);
            D(g, "today", s * 0.15f, FontStyle.Regular, Soft, new RectangleF(0, s * 0.6f, s, s * 0.26f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            ScreenPeriod day = ScreenUse.Read(false);
            var l = new List<WidgetRow> { WidgetRow.Title("Screen time today"), WidgetRow.Big(ScreenUse.Span(day.Total), ScreenUse.Enabled ? "Active time on this PC" : "Off in Settings > Island Widgets") };
            if (day.Apps.Count == 0) return l;
            float max = Math.Max(1, day.Apps[0].Seconds);
            foreach (ScreenApp a in day.Apps.Take(6))
                l.Add(WidgetRow.Bar(Cut(Clean(a.Name), 28), ScreenUse.Span(a.Seconds), a.Seconds / max, Blue));
            return l;
        }
    }

    // ===================================================================== Wallpaper changer
    sealed class WallpaperWidget : TextWidget
    {
        public override string Id { get { return "wallpaper"; } }
        public override string Name { get { return "Wallpaper Changer"; } }
        public override string Desc { get { return "Next or random desktop picture from a folder (Pictures by default)."; } }
        public override string Category { get { return "Media and fun"; } }

        static string Folder
        {
            get { string d = SetCfg.Get("widget-wall-dir"); return string.IsNullOrEmpty(d) ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) : d; }
        }

        volatile Bitmap thumb; volatile string current = "", status = ""; volatile bool busy; DateTime readAt = DateTime.MinValue;

        public override void Tick() { if ((DateTime.UtcNow - readAt).TotalSeconds >= 15) Work(null); }

        // One worker at a time; random == null only refreshes the tile.
        void Work(bool? random)
        {
            if (busy) return;
            busy = true; readAt = DateTime.UtcNow;
            string dir = Folder;
            var t = new Thread(() =>
            {
                try
                {
                    string now = SetSys.GetWallpaper();
                    if (random != null)
                    {
                        var ext = new[] { ".jpg", ".jpeg", ".png", ".bmp" };
                        // cloud-only files are skipped so nothing gets downloaded
                        string[] files = new DirectoryInfo(dir).EnumerateFiles()
                            .Where(f => ext.Contains(f.Extension.ToLowerInvariant()) && ((int)f.Attributes & (0x1000 | 0x400000 | 0x40000)) == 0)
                            .Take(2000).Select(f => f.FullName).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
                        if (files.Length == 0) status = "No pictures in that folder";
                        else
                        {
                            int at = Array.FindIndex(files, f => f.Equals(current.Length > 0 ? current : now, StringComparison.OrdinalIgnoreCase));
                            int next = (at + 1) % files.Length;
                            if (random.Value && files.Length > 1)
                            {
                                var r = new Random();
                                do next = r.Next(files.Length); while (next == at);
                            }
                            if (SetSys.SetWallpaper(files[next])) { now = files[next]; status = (next + 1) + " of " + files.Length; }
                            else status = "Windows refused that picture";
                        }
                    }
                    if (now != current || thumb == null)
                    {
                        Bitmap b = now.Length > 0 && File.Exists(now) ? ShellIcons.LoadThumb(now, 128) : null;
                        thumb = b; current = now; // old thumbnails are left to the collector: a paint may hold them
                    }
                }
                catch (Exception e) { Program.Log(e); status = "Could not read that folder"; }
                busy = false;
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        public override string Sig() { return current + "|" + (thumb != null); }
        public override bool KeepLook { get { return thumb != null; } } // the desktop picture

        public override void DrawTile(Graphics g, int s)
        {
            Bitmap b = thumb;
            Plate(g, s, Color.FromArgb(110, 200, 190), Color.FromArgb(40, 110, 140));
            if (b == null) { D(g, "Wall", s * 0.24f, FontStyle.Bold, Color.White, new RectangleF(0, 0, s, s), StringAlignment.Center, false); return; }
            var state = g.Save();
            using (var p = Face(s)) g.SetClip(p);
            int side = Math.Min(b.Width, b.Height);
            g.DrawImage(b, new Rectangle(0, 0, s, s), (b.Width - side) / 2, (b.Height - side) / 2, side, side, GraphicsUnit.Pixel);
            g.Restore(state);
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            return new List<WidgetRow>
            {
                WidgetRow.Title("Wallpaper"),
                WidgetRow.Entry(thumb, Cut(Clean(Path.GetFileName(current)), 32), "", null),
                WidgetRow.Line(Cut(Clean(Path.GetFileName(Folder.TrimEnd('\\'))), 20), status),
                WidgetRow.Buttons(B("Next", () => Work(false)), B("Random", () => Work(true))),
                WidgetRow.Buttons(B("Choose folder", () => Dialog(Choose)))
            };
        }

        void Choose()
        {
            using (var owner = new Form { TopMost = true, ShowInTaskbar = false })
            using (var d = new MacFolderDialog { Description = "Wallpaper folder", SelectedPath = Folder, ShowNewFolderButton = false })
                if (d.ShowDialog(owner) == DialogResult.OK) { SetCfg.Set("widget-wall-dir", d.SelectedPath, true); status = ""; }
        }
    }

    // ===================================================================== Quote and word of the day
    sealed class QuoteWidget : TextWidget
    {
        public override string Id { get { return "quote"; } }
        public override string Name { get { return "Quote and Word of the Day"; } }
        public override string Desc { get { return "A short line and a new word each day, built in."; } }
        public override string Category { get { return "Media and fun"; } }

        static readonly string[] Quotes =
        {
            "Start small, but start today.", "A short walk clears a long worry.", "Done today beats perfect someday.", "Curiosity is the cheapest fuel there is.",
            "Rest is part of the work.", "Ask the question; the silence costs more.", "One tidy corner can calm a whole room.", "Slow progress is still progress.",
            "Kindness takes seconds and lasts for years.", "The first draft only has to exist.", "Listen twice before you answer once.", "Habits are quiet architects.",
            "A clear no protects a better yes.", "Practice turns effort into ease.", "Fix the cause and the symptoms retire.", "Courage often sounds like asking for help.",
            "Make it work, then make it kind to use.", "Today's patience is tomorrow's peace.", "Small steps cross wide rivers.", "Notice what already goes well.",
            "Good questions open locked doors.", "Energy follows attention.", "You can restart your day at any hour.", "Simple is a finish line, not a shortcut.",
            "Share what you learn while it is fresh.", "Mistakes are tuition, so collect the lesson.", "A plan is a map, not a cage.", "Drink some water and look far away.",
            "Finish one thing before feeding another.", "Gratitude makes ordinary days louder.", "The best time to back up is before.", "Trust grows from kept small promises.",
            "Leave the place a little better.", "Doubt shrinks when you begin.", "Focus is choosing what can wait.", "A good night's sleep solves half of it.",
            "Be early with thanks and slow with blame.", "Write it down and free your head.", "Gentle and steady wins more than loud.", "Try the obvious thing first.",
            "Every expert has a drawer of failures.", "Make room for wonder.", "What you repeat, you become.", "Clarity is a gift to your future self.",
            "Hard days count too.", "Begin where your feet are.", "A calm mind finds the shorter path.", "Progress likes company.",
            "Choose useful over impressive.", "Smile first; it travels well.", "Done is a feeling worth chasing.", "Take the break before you need it.",
            "Learning never asks your age.", "Honest work ages well.", "One page a day fills a shelf.", "Change the angle before changing the goal.",
            "Be the person who follows up.", "Light work shared is lighter still.", "Keep the promise you made to yourself.", "Tomorrow starts with how you close today."
        };

        static readonly string[] Words =
        {
            "Abundant|more than enough", "Adept|very skilled", "Affable|friendly and easy to talk to", "Alacrity|cheerful readiness", "Amiable|pleasant and good-natured",
            "Ardent|full of strong feeling", "Astute|quick to understand", "Benevolent|kind and generous", "Brevity|the quality of being short", "Candid|open and honest",
            "Cogent|clear and convincing", "Concise|saying much in few words", "Diligent|careful and hard-working", "Ebullient|bubbling with energy", "Eloquent|fluent and persuasive",
            "Ephemeral|lasting a very short time", "Equanimity|calmness under pressure", "Exemplary|worth copying", "Fastidious|very attentive to detail", "Felicity|great happiness",
            "Frugal|careful with money or resources", "Gregarious|fond of company", "Halcyon|calm and happy, of past days", "Impetus|a force that gets things moving", "Incisive|sharp and clear in thought",
            "Ineffable|too great for words", "Intrepid|fearless", "Jubilant|full of joy", "Keen|eager, or sharp", "Laconic|using very few words",
            "Limpid|clear and transparent", "Lucid|easy to understand", "Magnanimous|generous, especially to a rival", "Meticulous|precise and thorough", "Mitigate|to make less severe",
            "Nascent|just beginning to grow", "Nimble|quick and light", "Novel|new and unusual", "Obviate|to remove a need or problem", "Opulent|rich and luxurious",
            "Pellucid|very clear", "Persevere|to keep going despite difficulty", "Petrichor|the smell of rain on dry earth", "Placid|calm and peaceful", "Pragmatic|practical and realistic",
            "Prudent|showing care for the future", "Quaint|charmingly old-fashioned", "Resilient|able to recover quickly", "Sagacious|wise and far-sighted", "Salient|most noticeable or important",
            "Serendipity|a lucky chance discovery", "Succinct|brief and clear", "Tacit|understood without being said", "Tenacious|holding firmly to a purpose", "Ubiquitous|found everywhere",
            "Verdant|green with growing plants", "Vivacious|lively and spirited", "Wistful|quietly longing", "Zeal|great energy for a cause", "Zenith|the highest point"
        };

        int step;
        int Index { get { return DateTime.Today.DayOfYear + step; } }
        public override string Sig() { return Index.ToString(); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(255, 150, 90), Color.FromArgb(220, 80, 70));
            D(g, "“”", s * 0.42f, FontStyle.Bold, Color.White, new RectangleF(0, s * 0.08f, s, s * 0.5f), StringAlignment.Center, false);
            D(g, Words[Index % Words.Length].Split('|')[0], s * 0.13f, FontStyle.Bold, Color.White, new RectangleF(s * 0.05f, s * 0.58f, s * 0.9f, s * 0.28f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Quote of the day") };
            foreach (string s in Wrap(Quotes[Index % Quotes.Length], 34)) l.Add(WidgetRow.Line(s, ""));
            string[] w = Words[Index % Words.Length].Split('|');
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Title("Word: " + w[0]));
            foreach (string s in Wrap(w[1], 34)) l.Add(WidgetRow.Line(s, ""));
            l.Add(WidgetRow.Buttons(B("Next", () => step++)));
            return l;
        }
    }

    // ===================================================================== Text snippets
    sealed class SnippetWidget : TextWidget
    {
        public override string Id { get { return "snippets"; } }
        public override string Name { get { return "Text Snippets"; } }
        public override string Desc { get { return "Saved bits of text; click one to copy it. Stored as plain text, so keep passwords out."; } }

        List<string> list;
        List<string> Snippets
        {
            get
            {
                if (list != null) return list;
                string[] lines = ReadData("widget-snippets.txt");
                if (lines == null) return new List<string>();
                return list = lines.Where(x => x.Length > 0).ToList();
            }
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(70, 180, 200), Color.FromArgb(30, 110, 140));
            D(g, "{ }", s * 0.36f, FontStyle.Bold, Color.White, new RectangleF(0, 0, s, s), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Snippets - click to copy") };
            for (int i = 0; i < Math.Min(12, Snippets.Count); i++)
            {
                string t = Snippets[i];
                l.Add(WidgetRow.Entry(null, (i + 1) + ".  " + Cut(Clean(t), 32), "", () => Copy(t)));
            }
            if (Snippets.Count == 0) l.Add(WidgetRow.Line("No snippets yet", ""));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Add", () => Dialog(Add)), B("Remove", () => Dialog(Remove))));
            return l;
        }

        void Add()
        {
            string t = RenameBox.Show("", "New snippet");
            if (t == null || t.Trim().Length == 0) return;
            Snippets.Add(t);
            if (list != null) WriteData("widget-snippets.txt", list.ToArray());
        }

        // The prompt takes the snippet's number.
        void Remove()
        {
            int n;
            string t = RenameBox.Show("", "Number of the snippet to remove");
            if (t == null || !int.TryParse(t.Trim(), out n) || n < 1 || n > Snippets.Count) return;
            Snippets.RemoveAt(n - 1);
            if (list != null) WriteData("widget-snippets.txt", list.ToArray());
        }
    }

    // ===================================================================== Emoji picker
    sealed class EmojiWidget : TextWidget
    {
        public override string Id { get { return "emoji"; } }
        public override string Name { get { return "Emoji Picker"; } }
        public override string Desc { get { return "Forty common emoji; click one to copy it."; } }

        static readonly int[] Codes =
        {
            0x1F600, 0x1F602, 0x1F60A, 0x1F60D, 0x1F618, 0x1F60E, 0x1F914, 0x1F605,
            0x1F62D, 0x1F621, 0x1F631, 0x1F634, 0x1F609, 0x1F643, 0x1F970, 0x1F973,
            0x1F44D, 0x1F44E, 0x1F44F, 0x1F64F, 0x1F4AA, 0x1F44B, 0x1F44C, 0x270C,
            0x2764, 0x1F494, 0x1F525, 0x2728, 0x1F389, 0x2B50, 0x2705, 0x274C,
            0x1F680, 0x1F4A1, 0x1F4CC, 0x1F4C5, 0x2615, 0x1F355, 0x1F382, 0x1F440
        };
        readonly Dictionary<int, Bitmap> images = new Dictionary<int, Bitmap>();

        // Drawn as an outline from the Segoe UI Emoji file (never a by-name or fallback lookup).
        Bitmap Image(int code)
        {
            Bitmap b;
            if (images.TryGetValue(code, out b)) return b;
            b = new Bitmap(48, 48, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            using (var p = new GraphicsPath())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                p.AddString(char.ConvertFromUtf32(code), Typography.SystemFamily("Segoe UI Emoji"), 0, 40f, PointF.Empty, StringFormat.GenericTypographic);
                RectangleF r = p.GetBounds();
                if (r.Width > 0 && r.Height > 0)
                    using (var m = new Matrix())
                    {
                        float k = 42f / Math.Max(r.Width, r.Height);
                        m.Translate(24, 24); m.Scale(k, k); m.Translate(-(r.X + r.Width / 2), -(r.Y + r.Height / 2)); p.Transform(m);
                        g.FillPath(Brushes.White, p);
                    }
            }
            return images[code] = b;
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(255, 204, 50), Color.FromArgb(240, 160, 20));
            g.DrawImage(Image(Codes[0]), s * 0.2f, s * 0.2f, s * 0.6f, s * 0.6f);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Emoji - click to copy") };
            for (int i = 0; i < Codes.Length; i += 8)
            {
                var codes = Codes.Skip(i).Take(8).ToArray();
                var row = WidgetRow.Buttons(codes.Select(c => B("", () => Copy(char.ConvertFromUtf32(c)))).ToArray());
                row.Imgs = codes.Select(c => Image(c)).ToList();
                l.Add(row);
            }
            return l;
        }
    }

    // ===================================================================== Time zone meeting planner
    sealed class PlannerWidget : TextWidget
    {
        public override string Id { get { return "planner"; } }
        public override string Name { get { return "Meeting Planner"; } }
        public override string Desc { get { return "Today's hours in three time zones, showing where working hours (9 to 18) overlap."; } }

        static readonly string[][] Zones =
        {
            new[] { "Local", "" }, new[] { "UTC", "UTC" }, new[] { "New York", "Eastern Standard Time" }, new[] { "Chicago", "Central Standard Time" },
            new[] { "Los Angeles", "Pacific Standard Time" }, new[] { "Sao Paulo", "E. South America Standard Time" }, new[] { "London", "GMT Standard Time" },
            new[] { "Paris", "Romance Standard Time" }, new[] { "Dubai", "Arabian Standard Time" }, new[] { "Mumbai", "India Standard Time" },
            new[] { "Singapore", "Singapore Standard Time" }, new[] { "Tokyo", "Tokyo Standard Time" }, new[] { "Sydney", "AUS Eastern Standard Time" }
        };
        static readonly int[] Defaults = { 0, 2, 6 };

        static int Pick(int slot)
        {
            string name = SetCfg.Get("widget-tz-" + slot);
            int i = Array.FindIndex(Zones, z => z[0] == name);
            return i >= 0 ? i : Defaults[slot];
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            for (int row = 0; row < 3; row++)
                for (int i = 0; i < 6; i++)
                {
                    bool on = i >= 2 - row && i < 5 - row / 2;
                    var r = new RectangleF(s * (0.14f + 0.125f * i), s * (0.26f + 0.18f * row), s * 0.095f, s * 0.12f);
                    using (var b = new SolidBrush(on ? Green : Color.FromArgb(60, 255, 255, 255))) g.FillRectangle(b, r);
                }
        }

        public override List<WidgetRow> Rows()
        {
            var zones = new TimeZoneInfo[3]; var names = new string[3];
            for (int s = 0; s < 3; s++)
            {
                string[] z = Zones[Pick(s)];
                names[s] = z[0];
                try { zones[s] = z[1].Length == 0 ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(z[1]); }
                catch { zones[s] = TimeZoneInfo.Local; }
            }
            // column i is local hour i of today
            var hours = new int[3, 24];
            for (int i = 0; i < 24; i++)
            {
                DateTime local = DateTime.Today.AddHours(i);
                if (TimeZoneInfo.Local.IsInvalidTime(local)) local = local.AddHours(1);
                DateTime utc = TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
                for (int s = 0; s < 3; s++) hours[s, i] = TimeZoneInfo.ConvertTimeFromUtc(utc, zones[s]).Hour;
            }
            Func<int, bool> work = h => h >= 9 && h < 18;
            var all = Enumerable.Range(0, 24).Select(i => work(hours[0, i]) && work(hours[1, i]) && work(hours[2, i])).ToArray();
            int overlap = all.Count(x => x);
            var l = new List<WidgetRow> { WidgetRow.Title(overlap == 0 ? "No shared working hours" : overlap + (overlap == 1 ? " hour" : " hours") + " work for all three") };
            for (int s = 0; s < 3; s++)
            {
                var cells = new List<KeyValuePair<string, Color>>();
                for (int i = 0; i < 24; i++)
                    cells.Add(new KeyValuePair<string, Color>(hours[s, i].ToString(),
                        all[i] ? Green : work(hours[s, i]) ? Color.FromArgb(40, 90, 150) : Color.FromArgb(52, 52, 58)));
                l.Add(WidgetRow.Cells(names[s] + "  " + TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zones[s]).ToString("t", CultureInfo.CurrentCulture), cells));
            }
            l.Add(WidgetRow.Gap());
            for (int s = 0; s < 3; s++)
            {
                int slot = s;
                l.Add(WidgetRow.Buttons(B("Change zone " + (slot + 1) + ": " + names[slot], () => SetCfg.Set("widget-tz-" + slot, Zones[(Pick(slot) + 1) % Zones.Length][0], true))));
            }
            return l;
        }
    }

    // ===================================================================== Display
    sealed class DisplayWidget : TextWidget
    {
        public override string Id { get { return "display"; } }
        public override string Name { get { return "Display"; } }
        public override string Desc { get { return "Brightness slider and Night Light switch."; } }
        public override string Category { get { return "System"; } }

        volatile int bright = -2; volatile bool reading; bool? night; DateTime readAt = DateTime.MinValue, hold = DateTime.MinValue;

        public override void Tick()
        {
            if (DateTime.UtcNow < hold) return;
            night = NightLight.IsOn(); // a registry read
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 10) return;
            reading = true; readAt = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(o =>
            {
                int b = Brightness.Get();
                if (DateTime.UtcNow >= hold) bright = b;
                reading = false;
            });
        }

        public override string Sig() { return (bright / 5) + "|" + night + "|" + string.Join(",", Displays.List().ConvertAll(d => d.Id + (d.Percent / 5)).ToArray()); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(80, 160, 250), Color.FromArgb(40, 90, 200));
            Color sun = night == true ? Color.FromArgb(255, 190, 80) : Color.White;
            float c = s / 2f;
            using (var b = new SolidBrush(sun)) g.FillEllipse(b, c - s * 0.15f, c - s * 0.15f, s * 0.3f, s * 0.3f);
            using (var pen = new Pen(sun, s * 0.05f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                for (int i = 0; i < 8; i++)
                {
                    float dx = (float)Math.Cos(i * Math.PI / 4), dy = (float)Math.Sin(i * Math.PI / 4);
                    g.DrawLine(pen, c + dx * s * 0.23f, c + dy * s * 0.23f, c + dx * s * 0.3f, c + dy * s * 0.3f);
                }
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Display") };
            var screens = Displays.Shown();
            if (screens.Count > 1)
                foreach (DisplayInfo d in screens)
                {
                    if (!d.Supported || d.Percent < 0) { l.Add(WidgetRow.Line(d.Name, "No DDC/CI")); continue; }
                    string id = d.Id;
                    var each = WidgetRow.Bar(d.Name, d.Percent + "%", d.Percent / 100f, Color.White);
                    each.OnFrac = f => { hold = DateTime.UtcNow.AddSeconds(3); Displays.Set(id, (int)Math.Round(f * 100)); };
                    l.Add(each);
                }
            else if (bright >= 0)
            {
                var bar = WidgetRow.Bar("Brightness", bright + "%", bright / 100f, Color.White);
                bar.OnFrac = f => { int v = (int)Math.Round(f * 100); bright = v; hold = DateTime.UtcNow.AddSeconds(3); Brightness.SetLatest(v); };
                l.Add(bar);
            }
            else l.Add(WidgetRow.Line("Brightness", bright == -2 ? "Reading..." : "Not adjustable"));
            if (night == null) l.Add(WidgetRow.Line("Night Light", "Unavailable"));
            else
            {
                var r = WidgetRow.Buttons(B("Night Light", ToggleNight));
                r.BtnOn = new List<bool> { night == true }; r.Col = Color.FromArgb(255, 159, 10);
                l.Add(r);
            }
            return l;
        }

        void ToggleNight()
        {
            bool want = night != true;
            night = want; hold = DateTime.UtcNow.AddSeconds(4);
            ThreadPool.QueueUserWorkItem(o => { NightLight.Set(want); });
        }
    }
}
