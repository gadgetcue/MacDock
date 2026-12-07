// Widgets standing in for macOS ones that rest on Apple services. The lists (Contacts, Maps, TV, Home) are typed in
// and kept on this PC (desktop-lists.json); Books reads a folder; Find My shows this PC only; Mail, Phone and Games
// only open other apps. Nothing here goes online by itself.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    static partial class DeskArt
    {
        static Dictionary<string, List<string>> lists;
        static int listVersion;
        static string ListFile { get { return Path.Combine(AppPaths.DataDir, "desktop-lists.json"); } }

        static List<string> Saved(string key)
        {
            if (lists == null)
            {
                lists = new Dictionary<string, List<string>>();
                try { if (File.Exists(ListFile)) lists = new JavaScriptSerializer().Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(ListFile, Encoding.UTF8)) ?? lists; }
                catch (Exception e)
                {
                    Program.Log("Widget lists: " + e.Message);
                    try { File.Copy(ListFile, ListFile + ".damaged", true); } catch (Exception x) { Program.Log(x.Message); }
                }
            }
            List<string> l;
            if (!lists.TryGetValue(key, out l)) lists[key] = l = new List<string>();
            return l;
        }

        static void Store()
        {
            listVersion++;
            try { Directory.CreateDirectory(AppPaths.DataDir); SettingsStore.WriteText(ListFile, new JavaScriptSerializer().Serialize(lists), Encoding.UTF8); }
            catch (Exception e) { Program.Log("Widget lists save: " + e.Message); }
        }

        static string Part(string line, int n) { string[] p = line.Split('|'); return n < p.Length ? p[n] : ""; }
        static string Clean1(string s) { return (s ?? "").Replace("|", " ").Replace("\r", " ").Replace("\n", " ").Trim(); }

        static void AskLine(string title, Action<string> done)
        {
            After(() => { string s = RenameBox.Show("", title); if (!string.IsNullOrWhiteSpace(s)) { done(Clean1(s)); Store(); } });
        }

        static void Avatar(Graphics g, string name, float cx, float cy, float rad, Color c)
        {
            Dot(g, c, cx, cy, rad);
            string letter = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?";
            T(g, letter, rad * 0.95f, true, Color.White, cx - rad, cy - rad, rad * 2, rad * 2, StringAlignment.Center);
        }

        // One saved list as a tile: a title and rows with a round initial.
        static void ListTile(Graphics g, DeskItem i, RectangleF r, string title, Color accent, List<string> l, string empty, Func<string, string> sub)
        {
            Header(g, title, accent, r.Width);
            if (l.Count == 0) { if (r.Width < 200) Para(g, empty, 12.5f, Dim, new RectangleF(16, r.Height / 2 - 12, r.Width - 30, 50)); else Empty(g, r, empty); return; }
            float row = i.Size == 2 ? 44 : 31, y = 36;
            foreach (string line in l.Take(i.Size == 2 ? 7 : 4))
            {
                Avatar(g, Part(line, 0), 29, y + row / 2 - 1, row / 2 - 4, accent);
                float x = 29 + row / 2 + 6;
                T(g, Part(line, 0), 12.5f, true, Ink, x, y + (i.Size == 2 ? 3 : 6), r.Width - x - 12, 18);
                if (i.Size == 2) T(g, sub(line), 11, false, Dim, x, y + 22, r.Width - x - 12, 16);
                y += row;
            }
        }

        // The large view: rows with buttons on the right and a cross.
        static void ListView(Graphics g, string key, Color accent, string empty, Func<string, string> sub, string[] buttons, Action<int, string> press, List<KeyValuePair<RectangleF, Action>> hits)
        {
            List<string> l = Saved(key);
            if (l.Count == 0) T(g, empty, 15, false, Dim, 28, 250, 464, 24, StringAlignment.Center);
            float y = 58;
            foreach (string item in l.Take(9))
            {
                string line = item;
                Avatar(g, Part(line, 0), 46, y + 21, 17, accent);
                float right = 462;
                for (int k = buttons.Length - 1; k >= 0; k--)
                {
                    int n = k; right -= 66;
                    Pill(g, hits, new RectangleF(right, y + 8, 60, 27), buttons[k], false, () => press(n, line), 11.5f);
                }
                T(g, Part(line, 0), 14, true, Ink, 74, y + 3, right - 80, 20);
                T(g, sub(line), 11.5f, false, Dim, 74, y + 23, right - 80, 16);
                Cross(g, hits, 478, y + 21, () => { int at = l.IndexOf(line); if (at < 0) return; l.RemoveAt(at); Store(); Offer(() => { l.Insert(Math.Min(at, l.Count), line); Store(); }); });
                y += 48;
            }
            Toast(g, hits);
        }

        // ---------- contacts ----------

        static string ContactSub(string l) { return string.Join("  ·  ", new[] { Part(l, 1), Part(l, 2) }.Where(s => s.Length > 0).ToArray()); }

        static void ImportCards()
        {
            After(() =>
            {
                using (var d = new MacOpenDialog { Title = "Import contacts", Filter = "vCard files|*.vcf", Multiselect = true })
                {
                    if (d.ShowDialog() != DialogResult.OK) return;
                    List<string> l = Saved("contacts");
                    foreach (string file in d.FileNames)
                    {
                        if (new FileInfo(file).Length > 4 * 1024 * 1024) continue;
                        string name = "", phone = "", mail = "";
                        foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                        {
                            int colon = line.IndexOf(':'); if (colon < 0) continue;
                            string key = line.Substring(0, colon).Split(';')[0].ToUpperInvariant(), value = Clean1(line.Substring(colon + 1));
                            if (key == "FN") name = value; else if (key == "TEL" && phone.Length == 0) phone = value; else if (key == "EMAIL" && mail.Length == 0) mail = value;
                            else if (key == "END") { if (name.Length > 0 && l.Count < 200) l.Add(name + "|" + phone + "|" + mail); name = phone = mail = ""; }
                        }
                    }
                    Store();
                }
            });
        }

        static void ContactsView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            ListView(g, "contacts", Blue, "No contacts yet", ContactSub, new[] { "Call", "Mail" }, (n, line) =>
            {
                string v = Part(line, n == 0 ? 1 : 2);
                if (v.Length == 0) return;
                Run(n == 0 ? "tel:" + Uri.EscapeDataString(v) : "mailto:" + Uri.EscapeDataString(v).Replace("%40", "@"));
                DeskExpand.Shut();
            }, hits);
            Pill(g, hits, new RectangleF(130, 508, 120, 34), "Add", true, () => AskLine("Name, phone, email", s => { string[] p = s.Split(',').Select(x => x.Trim()).ToArray(); Saved("contacts").Add(p[0] + "|" + (p.Length > 1 ? p[1] : "") + "|" + (p.Length > 2 ? p[2] : "")); }), 12);
            Pill(g, hits, new RectangleF(270, 508, 130, 34), "Import vCard", false, ImportCards, 12);
        }

        // ---------- maps ----------

        static void Place(string query)
        {
            List<string> l = Saved("maps");
            l.Remove(query); l.Insert(0, query);
            if (l.Count > 20) l.RemoveAt(l.Count - 1);
            Store();
            OpenWeb("https://www.openstreetmap.org/search?query=" + Uri.EscapeDataString(query));
        }

        static void MapsView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            ListView(g, "maps", Green, "No places yet", l => "Opens the map in your browser", new[] { "Open" }, (n, line) => Place(line), hits);
            Pill(g, hits, new RectangleF(180, 508, 160, 34), "Search a place", true, () => AskLine("Place or address", s => Place(s)), 12);
        }

        // ---------- tv ----------

        static void TvView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            ListView(g, "tv", Purple, "Your watchlist is empty", l => Part(l, 1) == "done" ? "Watched" : "To watch", new[] { "Watched" }, (n, line) =>
            {
                List<string> l = Saved("tv"); int at = l.IndexOf(line);
                if (at >= 0) { l[at] = Part(line, 0) + (Part(line, 1) == "done" ? "" : "|done"); Store(); }
            }, hits);
            Pill(g, hits, new RectangleF(180, 508, 160, 34), "Add a title", true, () => AskLine("Film or show", s => Saved("tv").Add(s)), 12);
        }

        // ---------- home ----------

        static string Link1(string s) { return s.Contains("://") ? s : "http://" + s; }

        static void HomeView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            ListView(g, "home", Orange, "Add the web pages of your smart-home devices", l => Part(l, 1), new[] { "Open" }, (n, line) => OpenWeb(Part(line, 1)), hits);
            Pill(g, hits, new RectangleF(180, 508, 160, 34), "Add a link", true, () => AskLine("Name, address", s =>
            {
                int comma = s.IndexOf(',');
                if (comma > 0) Saved("home").Add(s.Substring(0, comma).Trim() + "|" + Link1(s.Substring(comma + 1).Trim()));
            }), 12);
        }

        // ---------- books ----------

        static volatile string[] books;
        static DateTime booksRead;
        static string BookFolder
        {
            get { List<string> l = Saved("bookfolder"); return l.Count > 0 ? l[0] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Books"); }
        }

        static void ReadBooks()
        {
            if ((DateTime.UtcNow - booksRead).TotalMinutes < 5) return;
            booksRead = DateTime.UtcNow;
            string folder = BookFolder;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    books = !Directory.Exists(folder) ? new string[0] : new DirectoryInfo(folder).EnumerateFiles().Where(f => f.Extension.Equals(".epub", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(f => f.LastAccessTimeUtc).Take(60).Select(f => f.FullName).ToArray();
                }
                catch (Exception e) { Program.Log("Widget books: " + e.Message); books = new string[0]; }
                iconVersion++;
            });
        }

        // Progress is what was set here by hand ("path|percent").
        static int Read1(string path) { string line = Saved("books").Find(l => Part(l, 0) == path); int v; return line != null && int.TryParse(Part(line, 1), out v) ? v : 0; }
        static void SetRead(string path, int v) { List<string> l = Saved("books"); l.RemoveAll(x => Part(x, 0) == path); l.Add(path + "|" + v); Store(); }

        static void BookRows(Graphics g, float x, float y, float w, int most, float row, List<KeyValuePair<RectangleF, Action>> hits)
        {
            foreach (string item in (books ?? new string[0]).Take(most))
            {
                string path = item; int done = Read1(path);
                Fill(g, Orange, new RectangleF(x, y + 3, 22, row - 12), 4);
                T(g, Path.GetFileNameWithoutExtension(path), 13, true, Ink, x + 32, y, w - (hits == null ? 36 : 160), 18);
                Fill(g, Faint, new RectangleF(x + 32, y + 24, w - (hits == null ? 70 : 190), 5), 2.5f);
                if (done > 0) Fill(g, Orange, new RectangleF(x + 32, y + 24, Math.Max(5, (w - (hits == null ? 70 : 190)) * done / 100f), 5), 2.5f);
                T(g, done + "%", 10.5f, false, Dim, x + w - (hits == null ? 34 : 154), y + 18, 36, 16);
                if (hits != null)
                {
                    Pill(g, hits, new RectangleF(x + w - 112, y + 6, 48, 26), "+10%", false, () => SetRead(path, done >= 100 ? 0 : Math.Min(100, done + 10)), 10.5f);
                    Pill(g, hits, new RectangleF(x + w - 58, y + 6, 56, 26), "Open", true, () => { Run(path); DeskExpand.Shut(); }, 11);
                }
                y += row;
            }
        }

        static void BooksView(Graphics g, List<KeyValuePair<RectangleF, Action>> hits)
        {
            ReadBooks();
            if (books != null && books.Length == 0) T(g, "No epub or pdf files in " + Path.GetFileName(BookFolder), 14, false, Dim, 28, 250, 464, 24, StringAlignment.Center);
            BookRows(g, 32, 60, 456, 9, 48, hits);
            Pill(g, hits, new RectangleF(180, 508, 160, 34), "Choose folder", true, () => After(() =>
            {
                using (var d = new MacFolderDialog { Description = "Folder with your books", SelectedPath = BookFolder })
                    if (d.ShowDialog() == DialogResult.OK) { List<string> l = Saved("bookfolder"); l.Clear(); l.Add(d.SelectedPath); Store(); booksRead = DateTime.MinValue; books = null; }
            }), 12);
        }

        // ---------- find my (this PC), launchers ----------

        static void ThisPc(Graphics g, RectangleF r, float rad, float cy)
        {
            var c = new Cell1 { Kind = "laptop", Level = SystemInfo.HasBattery ? SystemInfo.BatteryPercent : 100, Charging = SystemInfo.OnAc && SystemInfo.HasBattery };
            Gauge(g, c, r.Width / 2, cy, rad);
            T(g, Environment.MachineName, 14, true, Ink, 8, cy + rad + 10, r.Width - 16, 20, StringAlignment.Center);
            T(g, "This PC  ·  here now" + (SystemInfo.HasBattery ? "  ·  " + SystemInfo.BatteryPercent + "%" : ""), 11, false, Dim, 8, cy + rad + 31, r.Width - 16, 17, StringAlignment.Center);
        }

        // name, address to open, colour
        static string[][] Launches(string type)
        {
            if (type == "mail") return new[] { new[] { "Mail", "mailto:", "10,132,255" } };
            if (type == "phone") return new[] { new[] { "Phone Link", "ms-phone:", "48,209,88" } };
            return new[] { new[] { "Xbox", "xbox:", "16,124,16" }, new[] { "Steam", "steam://open/main", "27,40,56" } };
        }

        static void LaunchTiles(Graphics g, string type, RectangleF a, List<KeyValuePair<RectangleF, Action>> hits)
        {
            string[][] l = Launches(type);
            float w = a.Width / l.Length, s = Math.Min(96, Math.Min(w - 16, a.Height - 28));
            for (int k = 0; k < l.Length; k++)
            {
                string[] c = l[k][2].Split(',');
                var box = new RectangleF(a.X + k * w + (w - s) / 2, a.Y + (a.Height - s - 22) / 2, s, s);
                Fill(g, Color.FromArgb(int.Parse(c[0]), int.Parse(c[1]), int.Parse(c[2])), box, s * 0.23f);
                T(g, l[k][0].Substring(0, 1), s * 0.5f, true, Color.White, box.X, box.Y, s, s, StringAlignment.Center);
                T(g, l[k][0], 12.5f, true, Ink, box.X - 20, box.Bottom + 4, s + 40, 18, StringAlignment.Center);
                string target = l[k][1];
                Hit(hits, box, () => { Run(target); DeskExpand.Shut(); });
            }
        }

        static bool DrawMine(Graphics g, DeskItem i, RectangleF r, List<KeyValuePair<RectangleF, Action>> hits)
        {
            switch (i.Type)
            {
                case "contacts": ListTile(g, i, r, "Contacts", Blue, Saved("contacts"), "Click to add or import contacts", ContactSub); return true;
                case "maps": ListTile(g, i, r, "Places", Green, Saved("maps"), "Click to search a place", l => "Saved place"); return true;
                case "tv": ListTile(g, i, r, "Watchlist", Purple, Saved("tv"), "Click to add a film or show", l => Part(l, 1) == "done" ? "Watched" : "To watch"); return true;
                case "home": ListTile(g, i, r, "Home", Orange, Saved("home"), "Click to add smart-home links", l => Part(l, 1)); return true;
                case "books":
                    ReadBooks(); Header(g, "Books", Orange, r.Width);
                    if (books != null && books.Length == 0) { if (r.Width < 200) Para(g, "Put books in your Books folder", 12.5f, Dim, new RectangleF(16, r.Height / 2 - 12, r.Width - 30, 50)); else Empty(g, r, "Put epub or pdf files in your Books folder"); }
                    else BookRows(g, 16, 36, r.Width - 28, i.Size == 2 ? 6 : 2, i.Size == 2 ? 48 : 56, null);
                    return true;
                case "findmy": Header(g, "Find My", Green, r.Width); ThisPc(g, r, i.Size == 2 ? 80 : 32, i.Size == 2 ? 160 : 68); return true;
                case "mail": case "phone": case "games": LaunchTiles(g, i.Type, new RectangleF(8, 8, r.Width - 16, r.Height - 12), hits); return true;
                default: return false;
            }
        }

        static bool DetailMine(Graphics g, DeskItem i, List<KeyValuePair<RectangleF, Action>> hits)
        {
            switch (i.Type)
            {
                case "contacts": ContactsView(g, hits); return true;
                case "maps": MapsView(g, hits); return true;
                case "tv": TvView(g, hits); return true;
                case "home": HomeView(g, hits); return true;
                case "books": BooksView(g, hits); return true;
                case "findmy": ThisPc(g, new RectangleF(0, 0, 520, 560), 120, 220); return true;
                case "mail": case "phone": case "games": LaunchTiles(g, i.Type, new RectangleF(60, 140, 400, 260), hits);
                    T(g, "Opens the app on this PC; nothing is read from it", 12.5f, false, Dim, 28, 480, 464, 20, StringAlignment.Center); return true;
                default: return false;
            }
        }

        public static string Reach(string type)
        {
            if (type == "mail" || type == "phone" || type == "games") return "Opens another app.";
            if (type == "weather" || DeskNet.Of(type) != null && type != "funds") return "Uses the internet when switched on.";
            if (type == "funds") return "Typed in here; live prices use the internet when switched on.";
            if (type == "maps") return "Saved here; the map opens in your browser.";
            return "Stays on this PC.";
        }
    }
}
