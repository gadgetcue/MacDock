// Second batch of iOS-style Smart Stack cards, and Smart Rotate. All offline.
// Setting (dock.txt): island-smart-rotate (off by default). Local file: island-countdown.txt ("yyyy-MM-dd Title").

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace MacDock
{
    sealed partial class IslandForm
    {
        void RegisterMoreCards2()
        {
            sheetOwner = this;
            More("yearprogress", 81, () => true, DrawProgressCard);
            More("countdown", 82, () => true, DrawCountdownCard);
            More("converter", 83, () => true, DrawConverterCard);
            More("recentfiles", 84, () => true, DrawRecentFilesCard);
            More("recentplayed", 85, () => PlayHistory.Count > 0, DrawPlayedCard);
            More("memories", 86, () => true, DrawMemoryCard);
            More("quote", 87, () => true, DrawQuoteCard);
            More("word", 88, () => true, DrawWordCard);
            More("tips", 89, () => true, DrawTipCard);
        }

        // Header, one headline and up to two secondary lines: the shape of the text widgets.
        void TextCard(IslandCardContext c, RectangleF r, string symbol, string title, Color tint, string head, string line1, string line2)
        {
            float s = c.Scale;
            CardHeader(c, r, symbol, title, tint);
            CardText(c, head, boldFont, Color.White, r.Left + 18, r.Top + 29 * s, r.Width - 36, 20 * s);
            CardText(c, line1, bodyFont, Color.White, r.Left + 18, r.Top + 50 * s, r.Width - 36, 18 * s);
            if (line2 != null) CardText(c, line2, nameFont, Secondary, r.Left + 18, r.Top + 69 * s, r.Width - 36, 18 * s);
        }

        void DrawProgressCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            DateTime now = DateTime.Now;
            CardHeader(c, r, "hourglass", "Time progress", SysOrange);
            int start = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            double[] v =
            {
                now.TimeOfDay.TotalDays,
                (((int)now.DayOfWeek - start + 7) % 7 + now.TimeOfDay.TotalDays) / 7,
                (now.DayOfYear - 1 + now.TimeOfDay.TotalDays) / (DateTime.IsLeapYear(now.Year) ? 366.0 : 365.0)
            };
            string[] names = { "Today", "Week", now.Year.ToString() };
            Color[] col = { SysOrange, SysGreen, SysBlue };
            float y = r.Top + 29 * s;
            for (int i = 0; i < 3; i++, y += 19 * s)
            {
                CardText(c, names[i], nameFont, Color.White, r.Left + 18, y, 52 * s, 18 * s);
                float bx = r.Left + 22 + 52 * s;
                Bar(c, bx, y + 6 * s, r.Right - 26 - 44 * s - bx, 6 * s, v[i], col[i]);
                CardText(c, (int)(v[i] * 100) + "%", nameFont, Secondary, r.Right - 18 - 44 * s, y, 44 * s, 18 * s, StringAlignment.Far);
            }
        }

        void DrawCountdownCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            DateTime date; string title;
            CountdownFile.Get(out date, out title);
            int days = (date - DateTime.Today).Days;
            CardHeader(c, r, "calendar", "Countdown", SysPink);
            CardButton(c, r.Right - 18, r.Top + 17 * s, 56 * s, 24 * s, "Edit", () => { CountdownFile.Edit(); ClosePanel(); });
            string n = Math.Abs(days).ToString();
            CardText(c, n, bigFont, Color.White, r.Left + 18, r.Top + 30 * s, r.Width - 36, 34 * s);
            string line = (days == 0 ? "Today: " : (Math.Abs(days) == 1 ? "day " : "days ") + (days > 0 ? "until " : "since ")) + Typography.Safe(title);
            CardText(c, line, Typography.FontFor(bodyFont, line), Color.White, r.Left + 18, r.Top + 64 * s, r.Width - 36, 18 * s);
        }

        static int unitKind, unitValue = 1;
        static bool unitBack;

        void DrawConverterCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            string[,] units = { { "km", "mi" }, { "kg", "lb" }, { "°C", "°F" }, { "L", "gal" } };
            double[] factor = { 0.621371, 2.2046226, 0, 0.2641720 };
            int k = unitKind;
            double v = unitValue, o = k == 2 ? (unitBack ? (v - 32) * 5 / 9 : v * 9 / 5 + 32) : unitBack ? v / factor[k] : v * factor[k];
            CardHeader(c, r, "converter", "Unit converter", SysGreen);
            CardText(c, v + " " + units[k, unitBack ? 1 : 0] + "  =  " + o.ToString("0.##") + " " + units[k, unitBack ? 0 : 1], bigFont, Color.White, r.Left + 18, r.Top + 27 * s, r.Width - 36, 32 * s);
            string[] label = { "−10", "−1", "+1", "+10", "Swap", "Unit" };
            Action[] act =
            {
                () => unitValue -= 10, () => unitValue--, () => unitValue++, () => unitValue += 10,
                () => unitBack = !unitBack, () => { unitKind = (unitKind + 1) % 4; unitBack = false; }
            };
            float gap = 6 * s, w = (r.Width - 36 - gap * 5) / 6f;
            for (int i = 0; i < 6; i++)
            {
                Action a = act[i];
                CardButton(c, r.Left + 18 + i * (w + gap) + w, r.Top + 74 * s, w, 24 * s, label[i], () => { a(); DropSlides(); Wake(); });
            }
        }

        void DrawRecentFilesCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            RecentFiles.Want();
            CardHeader(c, r, "note", "Recent files", SysBlue);
            string[] files = RecentFiles.Links;
            if (files.Length == 0) { CardText(c, "No recent files", bodyFont, Secondary, r.Left + 18, r.Top + 36 * s, r.Width - 36, 20 * s); return; }
            float y = r.Top + 27 * s;
            for (int i = 0; i < files.Length; i++, y += 21 * s)
            {
                string link = files[i], name = Typography.Safe(Path.GetFileNameWithoutExtension(link));
                var hit = new Rectangle((int)r.Left + 14, (int)y, (int)r.Width - 28, (int)(21 * s));
                c.AddHit(hit, () => { try { Process.Start(link); ClosePanel(); } catch (Exception ex) { Program.Log("Island recent file: " + ex.Message); } });
                CardText(c, name, Typography.FontFor(bodyFont, name), hit.Contains(c.Cursor) ? SysBlue : Color.White, r.Left + 18, y, r.Width - 36, 21 * s);
            }
        }

        void DrawPlayedCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            CardHeader(c, r, "music", "Recently played", SysPink);
            float y = r.Top + 29 * s;
            foreach (string track in PlayHistory.Tracks)
            {
                string t = Typography.Safe(track);
                CardText(c, t, Typography.FontFor(bodyFont, t), Color.White, r.Left + 18, y, r.Width - 36, 18 * s);
                y += 19 * s;
            }
        }

        void DrawMemoryCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            MemoryPhoto.Want();
            MemoryPhoto.Shot shot = MemoryPhoto.Current;
            if (shot == null) { CardHeader(c, r, "photo", "Memories", SysOrange); CardText(c, "No photos in your Pictures folder", bodyFont, Secondary, r.Left + 18, r.Top + 36 * s, r.Width - 36, 20 * s); return; }
            var box = new RectangleF(r.Left + 12, r.Top + 2 * s, r.Width - 24, r.Height - 4 * s);
            var state = c.G.Save();
            using (GraphicsPath p = Continuous(box, 14f)) c.G.SetClip(p, CombineMode.Intersect);
            float want = box.Width / box.Height, have = (float)shot.Image.Width / shot.Image.Height;
            float sw = have > want ? shot.Image.Height * want : shot.Image.Width, sh = have > want ? shot.Image.Height : shot.Image.Width / want;
            using (var ia = new ImageAttributes())
            {
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = c.Alpha / 255f });
                c.G.DrawImage(shot.Image, Rectangle.Round(box), (shot.Image.Width - sw) / 2f, (shot.Image.Height - sh) / 2f, sw, sh, GraphicsUnit.Pixel, ia);
            }
            var shade = new RectangleF(box.Left, box.Bottom - 40 * s, box.Width, 40 * s);
            using (var g = new LinearGradientBrush(RectangleF.Inflate(shade, 0, 1), Color.Transparent, c.Fade(Color.FromArgb(170, 0, 0, 0)), LinearGradientMode.Vertical))
                c.G.FillRectangle(g, shade);
            c.G.Restore(state);
            string path = shot.Path;
            c.AddHit(Rectangle.Round(box), () => { try { ClosePanel(); if (!CaptureOpen.FromDock(path)) Process.Start(path); } catch (Exception ex) { Program.Log("Island memory: " + ex.Message); } });
            IslandSharp.Stack(c.G, "photo", box.Left + 16 * s, box.Bottom - 14 * s, 0.62f * s, c.Fade(Color.White));
            CardText(c, "Memory from " + shot.Taken.ToString("d MMMM yyyy"), boldFont, Color.White, box.Left + 28 * s, box.Bottom - 24 * s, box.Width - 36 * s, 20 * s);
        }

        void DrawQuoteCard(IslandCardContext c, RectangleF r)
        {
            string[] q = OfflineLists.Quotes[DateTime.Now.DayOfYear % OfflineLists.Quotes.Length].Split('|');
            float s = c.Scale;
            CardHeader(c, r, "quote", "Daily quote", SysIndigo);
            using (var b = new SolidBrush(c.Fade(Color.White)))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord })
                c.G.DrawStringAA(q[0], boldFont, b, new RectangleF(r.Left + 18, r.Top + 26 * s, r.Width - 36, 45 * s), sf);
            CardText(c, q[1], nameFont, Secondary, r.Left + 18, r.Top + 73 * s, r.Width - 36, 17 * s);
        }

        void DrawWordCard(IslandCardContext c, RectangleF r)
        {
            string[] w = OfflineLists.Words[DateTime.Now.DayOfYear % OfflineLists.Words.Length].Split('|');
            TextCard(c, r, "book", "Word of the day", SysTeal, w[0], w[1], w[2]);
        }

        static int tipSkip;
        double tipFadeT = -1; // when Next was pressed
        const double TipFade = 0.22;

        void DrawTipCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            int n = OfflineLists.Tips.Length, at = (DateTime.Now.DayOfYear + tipSkip) % n, alpha = c.Alpha;
            double k = Math.Max(0, Math.Min(1, (IslandTime.Now - tipFadeT) / TipFade));
            CardHeader(c, r, "bulb", "Tips", SysYellow);
            if (k < 1)
            {
                c.Alpha = (int)(alpha * (1 - k));
                TipText(c, r, OfflineLists.Tips[(at + n - 1) % n]);
                loopDrawn = true; // keep the frames coming until the fade ends
            }
            c.Alpha = (int)(alpha * k);
            TipText(c, r, OfflineLists.Tips[at]);
            c.Alpha = alpha;
            CardButton(c, r.Right - 18, r.Top + 17 * s, 56 * s, 24 * s, "Next", () => { tipSkip++; tipFadeT = IslandTime.Now; DropSlides(); Wake(); });
        }

        // Title, then the body wrapped over the rest of the card.
        void TipText(IslandCardContext c, RectangleF r, string tip)
        {
            float s = c.Scale;
            string[] t = tip.Split('|');
            CardText(c, t[0], boldFont, Color.White, r.Left + 18, r.Top + 29 * s, r.Width - 36, 20 * s);
            using (var b = new SolidBrush(c.Fade(Color.White)))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord })
                c.G.DrawStringAA(t[1], bodyFont, b, new RectangleF(r.Left + 18, r.Top + 50 * s, r.Width - 36, r.Height - 50 * s), sf);
        }

        // ---------- Smart Rotate ----------

        string rotatePick;
        DateTime panelSeen = DateTime.MinValue;

        // Once a second: while the panel is closed, turn the stack to the most relevant card. A card the user
        // swiped to stays for a minute after closing, unless something new becomes relevant.
        void SmartRotate()
        {
            PlayHistory.Note();
            string now_ = null; // what is happening right now (the time-of-day picks are not suggestions)
            if (Feed.Media != null && Feed.Media.Playing) now_ = "media";
            else if (ActivitiesOn && ActivityCount > 0) now_ = "activities";
            else if (CalendarOn && MeetingSoon) now_ = "calendar";
            else if (SystemInfo.HasBattery && !SystemInfo.OnAc && SystemInfo.BatteryPercent <= 20) now_ = "battery";
            if (mode != Mode.Panel) IslandStack.Suggested = now_;
            if (!IslandStack.On || !SetCfg.GetBool("island-smart-rotate", false)) { rotatePick = null; return; }
            if (mode == Mode.Panel) { panelSeen = DateTime.Now; return; }
            List<IIslandCard> shown = IslandStack.Shown();
            int at = -1;
            string pick = null;
            foreach (string id in Relevant(DateTime.Now))
            {
                at = shown.FindIndex(x => x.Id == id);
                if (at >= 0) { pick = id; break; }
            }
            if (pick == null || stackId == pick) { rotatePick = pick; return; }
            if (pick == rotatePick && (DateTime.Now - panelSeen).TotalSeconds < 60) return;
            rotatePick = pick;
            stackId = stackAtId = pick; stackAt = at; stackPos.Snap(at);
        }

        // Card ids, most relevant first: what is happening now, then what suits the time of day.
        IEnumerable<string> Relevant(DateTime now)
        {
            if (Feed.Media != null && Feed.Media.Playing) yield return "media";
            if (ActivitiesOn && ActivityCount > 0) yield return "activities";
            if (CalendarOn && MeetingSoon) yield return "calendar";
            if (SystemInfo.HasBattery && !SystemInfo.OnAc && SystemInfo.BatteryPercent <= 20) yield return "battery";
            if (IslandNotes.On && IslandNotes.Items.Exists(n => n.Due > now && n.Due < now.AddHours(1))) yield return "reminders";
            string place = IslandPlaces.CardFor(IslandPlaces.Network());
            if (place != null) yield return place;
            int h = now.Hour;
            string[] byTime =
                h >= 5 && h < 10 ? new[] { "weather", "calendar", "quote", "word" } :
                h >= 10 && h < 17 ? new[] { "calendar", "reminders", "screentime", "yearprogress" } :
                h >= 17 && h < 22 ? new[] { "sun", "memories", "photo", "rings" } :
                new[] { "moonphase", "rings", "countdown" };
            foreach (string id in byTime) yield return id;
        }
    }

    // The last three tracks seen since MacDock started, newest first.
    static class PlayHistory
    {
        public static readonly List<string> Tracks = new List<string>();
        public static int Count { get { return Tracks.Count; } }

        public static void Note()
        {
            MediaInfo m = Feed.Media;
            if (m == null || !m.Playing || string.IsNullOrEmpty(m.Title)) return;
            string t = string.IsNullOrEmpty(m.Artist) ? m.Title : m.Title + "  ·  " + m.Artist;
            if (Tracks.Count > 0 && Tracks[0] == t) return;
            Tracks.Remove(t);
            Tracks.Insert(0, t);
            if (Tracks.Count > 3) Tracks.RemoveAt(3);
        }
    }

    static class CountdownFile
    {
        static string FilePath { get { return Path.Combine(AppPaths.DataDir, "island-countdown.txt"); } }
        static DateTime date;
        static string title;
        static int checkedAt;

        // Every dated line of the file, in order (the first is the one on the card).
        public static List<string> Lines()
        {
            var l = new List<string>();
            try
            {
                if (File.Exists(FilePath))
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        string t = line.Trim();
                        DateTime x;
                        if (t.Length >= 10 && DateTime.TryParseExact(t.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out x)) l.Add(t);
                    }
            }
            catch (Exception ex) { Program.Log("Island countdown: " + ex.Message); }
            return l;
        }

        public static void Save(List<string> lines)
        {
            try { SettingsStore.WriteLines(FilePath, lines.ToArray(), Encoding.UTF8); checkedAt = 0; }
            catch (Exception ex) { Program.Log("Island countdown: " + ex.Message); }
        }

        // The saved date, or New Year when there is none.
        public static void Get(out DateTime d, out string t)
        {
            if (checkedAt == 0 || Environment.TickCount - checkedAt > 1000)
            {
                checkedAt = Environment.TickCount;
                date = new DateTime(DateTime.Today.Year + 1, 1, 1); title = "New Year";
                try
                {
                    if (File.Exists(FilePath))
                        foreach (string line in File.ReadLines(FilePath, Encoding.UTF8))
                        {
                            string l = line.Trim();
                            DateTime x;
                            if (l.Length < 10 || !DateTime.TryParseExact(l.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out x)) continue;
                            date = x; title = l.Substring(10).Trim();
                            break;
                        }
                }
                catch (Exception ex) { Program.Log("Island countdown: " + ex.Message); }
            }
            d = date; t = title;
        }

        public static void Edit()
        {
            try
            {
                if (!File.Exists(FilePath)) File.WriteAllText(FilePath, (DateTime.Today.Year + 1) + "-01-01 New Year\r\n", Encoding.UTF8);
                Process.Start("notepad.exe", "\"" + FilePath + "\"");
            }
            catch (Exception ex) { Program.Log("Island countdown: " + ex.Message); }
        }
    }

    // Newest shortcuts in the Windows Recent folder; read on a worker at most every 30 s.
    static class RecentFiles
    {
        public static volatile string[] Links = new string[0];
        static long next;
        static int busy;

        public static void Want()
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref next) || Interlocked.Exchange(ref busy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var files = new List<FileInfo>(new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.Recent)).GetFiles("*.lnk"));
                    files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                    var l = new List<string>();
                    for (int i = 0; i < Math.Min(3, files.Count); i++) l.Add(files[i].FullName);
                    Links = l.ToArray();
                }
                catch (Exception ex) { Program.Log("Island recent files: " + ex.Message); }
                finally { Interlocked.Exchange(ref next, DateTime.UtcNow.AddSeconds(30).Ticks); Interlocked.Exchange(ref busy, 0); }
            });
        }
    }

    // A random picture from the Pictures folder, changed hourly. Online-only cloud files are skipped (opening one would download it).
    static class MemoryPhoto
    {
        public sealed class Shot
        {
            public Bitmap Image;
            public string Path;
            public DateTime Taken;
        }

        public static volatile Shot Current;
        static long next;
        static int busy;

        public static void Want()
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref next) || Interlocked.Exchange(ref busy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var found = List();
                    if (found.Count == 0) { Current = null; return; }
                    FileInfo f = found[new Random().Next(found.Count)];
                    Bitmap small = Thumbs.Load(f.FullName, 900, int.MaxValue);
                    // The old bitmap is left to the collector: the UI thread may be drawing it.
                    Current = new Shot { Image = small, Path = f.FullName, Taken = f.LastWriteTime };
                }
                catch (Exception ex) { Program.Log("Island memory: " + ex.Message); }
                finally { Interlocked.Exchange(ref next, DateTime.UtcNow.AddHours(Current == null ? 0.1 : 1).Ticks); Interlocked.Exchange(ref busy, 0); }
            });
        }

        // Pictures in the Pictures folder and one level below it (not Screenshots), at most 500.
        public static List<FileInfo> List()
        {
            var found = new List<FileInfo>();
            try
            {
                var root = new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
                Scan(root, found);
                foreach (DirectoryInfo d in root.GetDirectories())
                    if (!d.Name.Equals("Screenshots", StringComparison.OrdinalIgnoreCase) && (d.Attributes & FileAttributes.ReparsePoint) == 0) Scan(d, found);
            }
            catch (Exception ex) { Program.Log("Island memory: " + ex.Message); }
            return found;
        }

        static void Scan(DirectoryInfo dir, List<FileInfo> found)
        {
            const FileAttributes Online = (FileAttributes)(0x1000 | 0x40000 | 0x400000); // offline / recall on open / recall on data access
            try
            {
                foreach (FileInfo f in dir.EnumerateFiles())
                {
                    if (found.Count >= 500) return;
                    string x = f.Extension.ToLowerInvariant();
                    if ((x == ".jpg" || x == ".jpeg" || x == ".png") && f.Length > 50000 && (f.Attributes & Online) == 0) found.Add(f);
                }
            }
            catch (UnauthorizedAccessException) { }
        }
    }

    static class OfflineLists
    {
        public static readonly string[] Quotes =
        {
            "Well begun is half done.|Aristotle", "The only true wisdom is in knowing you know nothing.|Socrates",
            "A journey of a thousand miles begins with a single step.|Lao Tzu", "It does not matter how slowly you go as long as you do not stop.|Confucius",
            "Luck is what happens when preparation meets opportunity.|Seneca", "You have power over your mind, not outside events.|Marcus Aurelius",
            "No man was ever wise by chance.|Seneca", "Simplicity is the ultimate sophistication.|Leonardo da Vinci",
            "Energy and persistence conquer all things.|Benjamin Franklin", "What we think, we become.|Buddhist saying",
            "Fortune favours the bold.|Latin proverb", "Little strokes fell great oaks.|Benjamin Franklin",
        };

        public static readonly string[] Words =
        {
            "Serendipity|A happy discovery made by chance.|noun", "Ephemeral|Lasting a very short time.|adjective",
            "Sonder|Realising each passer-by has a life as vivid as yours.|noun", "Lucid|Clear and easy to understand.|adjective",
            "Tenacious|Holding firmly; not giving up.|adjective", "Petrichor|The smell of rain on dry ground.|noun",
            "Ameliorate|To make something better.|verb", "Sanguine|Optimistic, especially in difficulty.|adjective",
            "Quintessential|The most typical example of a quality.|adjective", "Eloquent|Fluent and persuasive in speech.|adjective",
            "Candour|Honesty and openness.|noun", "Diligent|Careful and hard-working.|adjective", "Zenith|The highest point.|noun",
        };

        public static readonly string[] Tips =
        {
            "Swipe the Smart Stack|Use the wheel, a two-finger swipe, a drag or the dots.",
            "Reorder your cards|Settings > Island Widgets > Smart Stack card order.",
            "Smart Rotate|Turn it on below the card order to show the most relevant card first.",
            "Quick note|Ctrl+Alt+N opens a note unless you changed the shortcut.",
            "Quick calculator|Ctrl+Alt+C opens the calculator unless you changed the shortcut.",
            "Hide what you don't use|Each card has its own switch in the card order list.",
        };
    }
}
