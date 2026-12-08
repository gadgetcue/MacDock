// Dock widgets, stage 2 batch 1. Framework: Widgets.cs. Written for C# 5. No network, no hooks, no child processes
// except what the user clicks.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    abstract class MoreWidget : DockWidget
    {
        protected static readonly Color Blue = Color.FromArgb(10, 132, 255), Green = Color.FromArgb(48, 209, 88),
            Red = Color.FromArgb(255, 69, 58), Soft = Color.FromArgb(190, 255, 255, 255);

        protected static KeyValuePair<string, Action> B(string t, Action a) { return WidgetRow.B(t, a); }

        // Text drawn with a file-loaded Segoe UI (never a by-name font lookup).
        protected static void D(Graphics g, string t, float px, FontStyle st, Color c, RectangleF r, StringAlignment h, bool wrap)
        {
            using (var f = Typography.Pixel(px, st, t))
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = h, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                if (!wrap) sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawStringAA(t ?? "", f, b, r, sf);
            }
        }

        // User text: keep to the ranges Segoe UI draws, so GDI+ never starts a slow fallback-font search.
        protected static string Clean(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in Typography.Safe(s ?? ""))
            {
                if (char.IsWhiteSpace(ch)) sb.Append(' ');
                else if ((ch > 0x20 && ch < 0x250) || (ch >= 0x370 && ch < 0x530) || (ch >= 0x2013 && ch <= 0x2026) || ch == 0x20AC) sb.Append(ch);
                else sb.Append('?');
            }
            return sb.ToString();
        }

        protected static void Copy(string text)
        {
            try { if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text); } catch (Exception e) { Program.Log(e); }
        }

        protected static void After(int ms, Action a)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); try { a(); } catch (Exception ex) { Program.Log(ex); } };
            t.Start();
        }

        // Close the panel first, then show a dialog outside the panel's click handler.
        protected static void Dialog(Action a) { Widgets.ClosePopover(); After(30, a); }

        protected static string DataFile(string name) { return Path.Combine(AppPaths.DataDir, name); }
    }

    // ===================================================================== Focus timer
    sealed class FocusWidget : MoreWidget
    {
        public override string Id { get { return "focus"; } }
        public override string Name { get { return "Focus Timer"; } }
        public override string Desc { get { return "Pomodoro: 25 minutes of focus, 5 minute break, with a soft beep at the end."; } }
        public override string Category { get { return "Productivity"; } }

        // The Island's focus session: starting, pausing or resetting here or there shows in both.
        static bool Idle { get { return IslandForm.FocusClock.State == IslandForm.PomoState.Off; } }
        static bool running { get { return !Idle && !IslandForm.FocusClock.Paused; } }
        static bool rest { get { return IslandForm.FocusClock.State == IslandForm.PomoState.Break; } }
        static int Length { get { return Idle ? IslandCfg.FocusMin * 60 : (int)IslandForm.FocusClock.Total; } }
        static int Left { get { return Idle ? Length : (int)Math.Ceiling(IslandForm.FocusClock.Remain); } }

        public override void Tick() { IslandForm.FocusClock.Check(); }

        public override string Sig() { return running + "|" + rest + "|" + (Left / 10) + "|" + ((Left + 59) / 60); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            var r = new RectangleF(s * 0.15f, s * 0.15f, s * 0.7f, s * 0.7f);
            using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255), s * 0.08f)) g.DrawEllipse(pen, r);
            using (var pen = new Pen(rest ? Green : Red, s * 0.08f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(pen, r, -90, Math.Max(1f, 360f * Left / Length));
            D(g, ((Left + 59) / 60).ToString(), s * 0.27f, FontStyle.Bold, running ? Color.White : Soft, new RectangleF(0, 0, s, s), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            int l = Left;
            return new List<WidgetRow>
            {
                WidgetRow.Title("Focus Timer"),
                WidgetRow.Big((l / 60).ToString("00") + ":" + (l % 60).ToString("00"), (rest ? "Break" : "Focus") + (running ? "" : " - paused")),
                WidgetRow.Buttons(B(running ? "Pause" : "Start", Toggle), B("Reset", IslandForm.FocusClock.Stop))
            };
        }

        void Toggle()
        {
            if (Idle) IslandForm.FocusClock.Begin(IslandForm.PomoState.Focus); else IslandForm.FocusClock.TogglePause();
        }
    }

    // ===================================================================== Task list
    sealed class TaskWidget : MoreWidget
    {
        public override string Id { get { return "tasks"; } }
        public override string Name { get { return "Task List"; } }
        public override string Desc { get { return "A small local to-do list. Click a task to mark it done."; } }
        public override string Category { get { return "Productivity"; } }

        sealed class Job { public bool Done; public string Text; }
        List<Job> list;

        List<Job> Items
        {
            get
            {
                if (list != null) return list;
                var l = new List<Job>();
                try
                {
                    string f = DataFile("widget-tasks.txt");
                    if (File.Exists(f))
                        foreach (string line in File.ReadAllLines(f, Encoding.UTF8))
                            if (line.Length > 2 && line[1] == '|') l.Add(new Job { Done = line[0] == '1', Text = line.Substring(2) });
                }
                catch (Exception e) { Program.Log(e); return l; } // not cached, so a failed read is never saved over the file
                list = l; return list;
            }
        }

        void Save()
        {
            if (list == null) return;
            try { Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteLines(DataFile("widget-tasks.txt"), list.Select(j => (j.Done ? "1|" : "0|") + j.Text).ToArray(), Encoding.UTF8); }
            catch (Exception e) { Program.Log(e); }
        }

        int Open { get { return Items.Count(j => !j.Done); } }
        public override string Sig() { return Open.ToString(); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(254, 254, 255), Color.FromArgb(232, 232, 238));
            D(g, Open.ToString(), s * 0.42f, FontStyle.Bold, Blue, new RectangleF(0, s * 0.08f, s, s * 0.58f), StringAlignment.Center, false);
            D(g, Open == 1 ? "task" : "tasks", s * 0.15f, FontStyle.Regular, Color.FromArgb(90, 90, 96), new RectangleF(0, s * 0.64f, s, s * 0.24f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Tasks - " + Open + " open") };
            if (Items.Count == 0) l.Add(WidgetRow.Line("Nothing to do", ""));
            var shown = Items.OrderBy(j => j.Done).Take(10).ToList();
            foreach (Job each in shown)
            {
                Job j = each;
                var r = WidgetRow.Buttons(B((j.Done ? "Done: " : "") + Clean(j.Text), () => { j.Done = !j.Done; Save(); }));
                r.BtnOn = new List<bool> { j.Done }; r.Col = Color.FromArgb(40, 140, 70);
                l.Add(r);
            }
            if (Items.Count > shown.Count) l.Add(WidgetRow.Line("+ " + (Items.Count - shown.Count) + " more", ""));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Add", () => Dialog(Add)), B("Clear done", () => { Items.RemoveAll(j => j.Done); Save(); })));
            return l;
        }

        void Add()
        {
            string t = RenameBox.Show("", "New task");
            if (t == null || t.Trim().Length == 0) return;
            Items.Add(new Job { Text = t.Trim() }); Save();
        }
    }

    // ===================================================================== Quick note
    sealed class NoteWidget : MoreWidget
    {
        public override string Id { get { return "note"; } }
        public override string Name { get { return "Quick Note"; } }
        public override string Desc { get { return "Your latest Quick Note, saved on this PC, with a copy button."; } }
        public override string Category { get { return "Productivity"; } }

        static string Note { get { return QuickNote.Text; } }
        public override string Sig() { return Note; }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(255, 232, 120), Color.FromArgb(250, 206, 60));
            string t = Note.Length == 0 ? "Note" : Clean(Note.Length > 40 ? Note.Substring(0, 40) : Note);
            D(g, t, s * 0.16f, FontStyle.Bold, Color.FromArgb(70, 54, 10), new RectangleF(s * 0.09f, s * 0.1f, s * 0.82f, s * 0.8f), StringAlignment.Near, true);
        }

        public override List<WidgetRow> Rows()
        {
            var l = new List<WidgetRow> { WidgetRow.Title("Quick Note") };
            var lines = new List<string>(); string cur = "";
            foreach (string word in Clean(Note).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = word;
                if (cur.Length > 0 && cur.Length + 1 + w.Length > 34) { lines.Add(cur); cur = ""; }
                while (w.Length > 34) { lines.Add(w.Substring(0, 34)); w = w.Substring(34); }
                cur = cur.Length == 0 ? w : cur + " " + w;
            }
            if (cur.Length > 0) lines.Add(cur);
            if (lines.Count == 0) lines.Add("Empty note");
            foreach (string s in lines.Take(10)) l.Add(WidgetRow.Line(s, ""));
            if (lines.Count > 10) l.Add(WidgetRow.Line("...", ""));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Edit", () => Dialog(Edit)), B("Copy", () => Copy(Note))));
            return l;
        }

        void Edit()
        {
            string t = RenameBox.Show(Note, "Quick note");
            if (t != null) QuickNote.Text = t;
        }
    }

    // ===================================================================== Dice and coin
    sealed class DiceWidget : MoreWidget
    {
        public override string Id { get { return "dice"; } }
        public override string Name { get { return "Dice and Coin"; } }
        public override string Desc { get { return "Roll a d6 or d20, flip a coin or ask the Magic 8-ball."; } }
        public override string Category { get { return "Media and fun"; } }

        static readonly string[] Ball = { "Yes", "No", "Maybe", "For sure", "Ask again", "Not now", "Likely", "Doubtful", "Go for it", "Better not" };
        readonly Random rnd = new Random();
        string result = "?", kind = "Pick one below"; DateTime until = DateTime.MinValue;
        bool Spinning { get { return DateTime.UtcNow < until; } }

        void Roll(string what, Func<string> f) { kind = what; result = f(); until = DateTime.UtcNow.AddSeconds(1.5); }
        string Shown { get { return Spinning ? new[] { "|", "/", "-", "\\" }[(Environment.TickCount / 250 & 0x7fffffff) % 4] : result; } }
        public override string Sig() { return Shown + "|" + kind; }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(175, 82, 222), Color.FromArgb(110, 50, 170));
            string t = Shown;
            D(g, t, s * (t.Length <= 2 ? 0.5f : t.Length <= 5 ? 0.3f : 0.18f), FontStyle.Bold, Color.White, new RectangleF(s * 0.06f, 0, s * 0.88f, s), StringAlignment.Center, t.Length > 5);
        }

        public override List<WidgetRow> Rows()
        {
            return new List<WidgetRow>
            {
                WidgetRow.Title("Dice and Coin"),
                WidgetRow.Big(Spinning ? "..." : result, kind),
                WidgetRow.Buttons(B("Roll d6", () => Roll("d6", () => rnd.Next(1, 7).ToString())), B("Roll d20", () => Roll("d20", () => rnd.Next(1, 21).ToString()))),
                WidgetRow.Buttons(B("Flip coin", () => Roll("Coin", () => rnd.Next(2) == 0 ? "Heads" : "Tails")), B("Magic 8-ball", () => Roll("Magic 8-ball", () => Ball[rnd.Next(Ball.Length)])))
            };
        }
    }

    // ===================================================================== Password generator (memory only)
    sealed class PasswordWidget : MoreWidget
    {
        public override string Id { get { return "password"; } }
        public override string Name { get { return "Password Generator"; } }
        public override string Desc { get { return "Strong random passwords of 12, 16 or 24 characters. Never saved to disk."; } }

        const string Chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_=+?";
        int length = 16; string password = "";

        void Generate()
        {
            var sb = new StringBuilder(); var one = new byte[1]; int limit = 256 - 256 % Chars.Length;
            using (var r = new RNGCryptoServiceProvider())
                while (sb.Length < length) { r.GetBytes(one); if (one[0] < limit) sb.Append(Chars[one[0] % Chars.Length]); }
            password = sb.ToString();
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(52, 160, 120), Color.FromArgb(24, 100, 76));
            D(g, "***", s * 0.34f, FontStyle.Bold, Color.White, new RectangleF(0, s * 0.18f, s, s * 0.5f), StringAlignment.Center, false);
            D(g, "PASS", s * 0.15f, FontStyle.Bold, Soft, new RectangleF(0, s * 0.62f, s, s * 0.24f), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            var lens = WidgetRow.Buttons(B("12", () => { length = 12; Generate(); }), B("16", () => { length = 16; Generate(); }), B("24", () => { length = 24; Generate(); }));
            lens.BtnOn = new List<bool> { length == 12, length == 16, length == 24 };
            return new List<WidgetRow>
            {
                WidgetRow.Title("Password Generator"),
                WidgetRow.Title(password.Length == 0 ? "Press Generate" : password),
                lens,
                WidgetRow.Buttons(B("Generate", Generate), B("Copy", () => Copy(password)))
            };
        }
    }

    // ===================================================================== Color picker
    sealed class ColorWidget : MoreWidget
    {
        public override string Id { get { return "color"; } }
        public override string Name { get { return "Color Picker"; } }
        public override string Desc { get { return "Point at anything: after 3 seconds the color under the cursor is picked, with HEX and RGB."; } }

        Color picked = Color.FromArgb(10, 132, 255); DateTime at = DateTime.MinValue;
        int Wait { get { return at == DateTime.MinValue ? 0 : Math.Max(1, (int)Math.Ceiling((at - DateTime.UtcNow).TotalSeconds)); } }
        string Hex { get { return "#" + picked.R.ToString("X2") + picked.G.ToString("X2") + picked.B.ToString("X2"); } }
        public override string Sig() { return Hex + "|" + Wait; }

        void Pick()
        {
            if (at != DateTime.MinValue) return;
            at = DateTime.UtcNow.AddSeconds(3);
            Widgets.ClosePopover();
            After(3000, () =>
            {
                at = DateTime.MinValue;
                using (var bmp = new Bitmap(1, 1, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(Cursor.Position, Point.Empty, new Size(1, 1));
                    picked = Color.FromArgb(255, bmp.GetPixel(0, 0));
                }
                System.Media.SystemSounds.Asterisk.Play();
            });
        }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(70, 70, 78), Color.FromArgb(40, 40, 46));
            using (var b = new SolidBrush(picked)) g.FillEllipse(b, s * 0.2f, s * 0.2f, s * 0.6f, s * 0.6f);
            using (var pen = new Pen(Color.White, s * 0.035f)) g.DrawEllipse(pen, s * 0.2f, s * 0.2f, s * 0.6f, s * 0.6f);
            if (Wait > 0) D(g, Wait.ToString(), s * 0.34f, FontStyle.Bold, picked.GetBrightness() > 0.6f ? Color.Black : Color.White, new RectangleF(0, 0, s, s), StringAlignment.Center, false);
        }

        public override List<WidgetRow> Rows()
        {
            return new List<WidgetRow>
            {
                WidgetRow.Title("Color Picker"),
                WidgetRow.Big(Hex, "RGB " + picked.R + ", " + picked.G + ", " + picked.B),
                WidgetRow.Bar("Swatch", "", 1f, picked),
                WidgetRow.Buttons(B("Pick in 3 s", Pick), B("Copy HEX", () => Copy(Hex)))
            };
        }
    }

    // ===================================================================== Drives and Recycle Bin
    sealed class DrivesWidget : MoreWidget
    {
        public override string Id { get { return "drives"; } }
        public override string Name { get { return "Drives and Trash"; } }
        public override string Desc { get { return "Free space on each fixed drive, with Open and Empty Recycle Bin buttons."; } }
        public override string Category { get { return "System"; } }

        sealed class Drive { public string Name; public long Total, Free; public float Used { get { return Total > 0 ? 1f - (float)Free / Total : 0; } } }
        volatile Drive[] drives = new Drive[0]; volatile bool reading; DateTime readAt = DateTime.MinValue;

        public override void Tick()
        {
            if (reading || (DateTime.UtcNow - readAt).TotalSeconds < 15) return;
            reading = true; readAt = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(o =>
            {
                var l = new List<Drive>();
                try
                {
                    foreach (DriveInfo d in DriveInfo.GetDrives())
                        try { if (d.DriveType == DriveType.Fixed && d.IsReady) l.Add(new Drive { Name = d.Name.TrimEnd('\\'), Total = d.TotalSize, Free = d.TotalFreeSpace }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                }
                catch (Exception e) { Program.Log(e); }
                drives = l.ToArray(); reading = false;
            });
        }

        public override string Sig() { return string.Join("|", drives.Select(d => d.Name + (int)(d.Used * 50)).ToArray()); }

        public override void DrawTile(Graphics g, int s)
        {
            Plate(g, s, Color.FromArgb(44, 44, 50), Color.FromArgb(24, 24, 28));
            Drive[] all = drives; int n = Math.Min(3, all.Length);
            if (n == 0) { D(g, "Drives", s * 0.18f, FontStyle.Bold, Soft, new RectangleF(0, 0, s, s), StringAlignment.Center, false); return; }
            float h = s * 0.8f / n, top = s * 0.1f;
            for (int i = 0; i < n; i++)
            {
                float y = top + i * h + (h - s * 0.24f) / 2;
                D(g, all[i].Name, s * 0.12f, FontStyle.Bold, Soft, new RectangleF(s * 0.08f, y - 2, s * 0.84f, s * 0.15f), StringAlignment.Near, false);
                var tr = new RectangleF(s * 0.12f, y + s * 0.15f, s * 0.76f, s * 0.08f);
                using (var p = RR(tr, tr.Height / 2)) using (var b = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) g.FillPath(b, p);
                var fr = new RectangleF(tr.X, tr.Y, Math.Max(tr.Height, tr.Width * all[i].Used), tr.Height);
                using (var p = RR(fr, tr.Height / 2)) using (var b = new SolidBrush(Ramp(all[i].Used))) g.FillPath(b, p);
            }
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            var l = new List<WidgetRow> { WidgetRow.Title("Drives") };
            foreach (Drive d in drives.Take(8))
                l.Add(WidgetRow.Bar(d.Name, Size(d.Free) + " free of " + Size(d.Total), d.Used, Ramp(d.Used)));
            l.Add(WidgetRow.Gap());
            l.Add(WidgetRow.Buttons(B("Open Recycle Bin", () => { Widgets.ClosePopover(); RecycleBin.Open(); }), B("Empty", Empty)));
            return l;
        }

        static string Size(long b) { return b < 1073741824 ? (b / 1048576.0).ToString("0") + " MB" : (b / 1073741824.0).ToString("0") + " GB"; }

        // Windows asks for confirmation; its own thread keeps the dock responsive while it empties.
        static void Empty()
        {
            Widgets.ClosePopover();
            var t = new Thread(() => RecycleBin.Empty()) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA); t.Start();
        }
    }

    // ===================================================================== Photo frame
    sealed class PhotoWidget : MoreWidget
    {
        public override string Id { get { return "photo"; } }
        public override string Name { get { return "Photo Frame"; } }
        public override string Desc { get { return "Cycles through the photos in a folder (Pictures by default) every 15 seconds."; } }
        public override string Category { get { return "Media and fun"; } }

        static string Folder
        {
            get { string d = SetCfg.Get("widget-photo-dir"); return string.IsNullOrEmpty(d) ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) : d; }
        }

        // Worker results are only read under the lock; the cache and the shown bitmap belong to the UI thread.
        sealed class Loaded { public string Folder, Path; public string[] Files; public Bitmap Thumb; }
        readonly object gate = new object(); Loaded done;
        readonly Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>();
        string[] files; string folder, shown = ""; Bitmap current; int index; bool loading; DateTime nextAt = DateTime.MinValue, scannedAt = DateTime.MinValue;

        public override void Tick()
        {
            Loaded r;
            lock (gate) { r = done; done = null; }
            if (r != null)
            {
                loading = false;
                if (r.Folder == folder)
                {
                    files = r.Files;
                    if (r.Thumb != null)
                    {
                        if (cache.Count >= 24) // the dock keeps its own rendered tile, so cached thumbnails can go
                        {
                            foreach (Bitmap b in cache.Values) b.Dispose();
                            cache.Clear();
                        }
                        cache[r.Path] = r.Thumb; current = r.Thumb; shown = r.Path;
                    }
                    else if (files.Length == 0) { current = null; shown = ""; }
                }
                else if (r.Thumb != null) r.Thumb.Dispose();
            }
            string f = Folder;
            if (f != folder) { folder = f; files = null; index = 0; current = null; shown = ""; nextAt = DateTime.MinValue; }
            if (loading || DateTime.UtcNow < nextAt) return;
            if (nextAt != DateTime.MinValue) index++;
            nextAt = DateTime.UtcNow.AddSeconds(15);
            Load();
        }

        void Load()
        {
            if (files != null && files.Length > 0 && (DateTime.UtcNow - scannedAt).TotalMinutes < 5)
            {
                index = ((index % files.Length) + files.Length) % files.Length;
                Bitmap hit;
                if (cache.TryGetValue(files[index], out hit)) { current = hit; shown = files[index]; return; }
            }
            else { files = null; scannedAt = DateTime.UtcNow; }
            loading = true;
            string dir = folder; string[] known = files; int at = index;
            ThreadPool.QueueUserWorkItem(o =>
            {
                var r = new Loaded { Folder = dir, Files = known ?? new string[0] };
                try
                {
                    if (known == null) r.Files = Scan(dir);
                    for (int i = 0; i < Math.Min(5, r.Files.Length) && r.Thumb == null; i++) // skip unreadable files
                    {
                        string p = r.Files[(((at + i) % r.Files.Length) + r.Files.Length) % r.Files.Length];
                        try { r.Thumb = Thumb(p); r.Path = p; } catch (Exception e) { Program.Log(e); }
                    }
                }
                catch (Exception e) { Program.Log(e); }
                lock (gate) done = r;
            });
        }

        static string[] Scan(string dir)
        {
            var ext = new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif" };
            // cloud-only files (offline / recall on access) are skipped so nothing gets downloaded
            return new DirectoryInfo(dir).EnumerateFiles()
                .Where(x => ext.Contains(x.Extension.ToLowerInvariant()) && ((int)x.Attributes & (0x1000 | 0x400000 | 0x40000)) == 0)
                .Take(500).Select(x => x.FullName).ToArray();
        }

        static Bitmap Thumb(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (Image img = Image.FromStream(fs, false, false))
            {
                var t = new Bitmap(128, 128, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(t))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    int side = Math.Min(img.Width, img.Height);
                    g.DrawImage(img, new Rectangle(0, 0, 128, 128), (img.Width - side) / 2, (img.Height - side) / 2, side, side, GraphicsUnit.Pixel);
                }
                if (img.PropertyIdList.Contains(0x112))
                {
                    int o = img.GetPropertyItem(0x112).Value[0];
                    if (o == 3) t.RotateFlip(RotateFlipType.Rotate180FlipNone);
                    else if (o == 6) t.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    else if (o == 8) t.RotateFlip(RotateFlipType.Rotate270FlipNone);
                }
                return t;
            }
        }

        public override string Sig() { return shown; }
        public override bool KeepLook { get { return current != null; } } // a photo stays a photo

        public override void DrawTile(Graphics g, int s)
        {
            if (current == null)
            {
                Plate(g, s, Color.FromArgb(90, 170, 250), Color.FromArgb(40, 100, 200));
                D(g, "Photos", s * 0.2f, FontStyle.Bold, Color.White, new RectangleF(0, 0, s, s), StringAlignment.Center, false);
                return;
            }
            using (var b = new TextureBrush(current, WrapMode.Clamp))
            {
                b.ScaleTransform(s / 128f, s / 128f);
                using (var p = Face(s)) g.FillPath(b, p);
            }
        }

        public override List<WidgetRow> Rows()
        {
            Tick();
            string count = files == null ? "Loading..." : files.Length == 0 ? "No photos found" : (index % files.Length + 1) + " of " + files.Length;
            return new List<WidgetRow>
            {
                WidgetRow.Title("Photo Frame"),
                WidgetRow.Line(Clean(Path.GetFileName(Folder.TrimEnd('\\'))), count),
                WidgetRow.Line(Clean(Path.GetFileName(shown)), ""),
                WidgetRow.Buttons(B("Previous", () => Step(-1)), B("Next", () => Step(1))),
                WidgetRow.Buttons(B("Choose folder", () => Dialog(Choose)), B("Open photo", OpenPhoto))
            };
        }

        void Step(int by)
        {
            if (loading || files == null || files.Length == 0) return;
            index += by; nextAt = DateTime.UtcNow.AddSeconds(15); Load();
        }

        void OpenPhoto()
        {
            if (shown.Length == 0) return;
            Widgets.ClosePopover();
            try { Process.Start(new ProcessStartInfo(shown) { UseShellExecute = true }); } catch (Exception e) { Program.Log(e); }
        }

        static void Choose()
        {
            using (var owner = new Form { TopMost = true, ShowInTaskbar = false })
            using (var d = new MacFolderDialog { Description = "Photo Frame folder", SelectedPath = Folder, ShowNewFolderButton = false })
                if (d.ShowDialog(owner) == DialogResult.OK) SetCfg.Set("widget-photo-dir", d.SelectedPath, true);
        }
    }
}
