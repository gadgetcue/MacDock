// Spotlight inside Siri: while something is typed in "Search or Ask", grouped results appear under the pill. Apps (with
// their Launchpad names), settings, system actions, open windows, reminders, events, notes, clipboard history, sums and
// conversions, and files from the Windows Search index (asked on demand, answers cached while Siri is open). Everything
// is local; the web is only reached when "Search the Web" is chosen, which opens the default browser.

using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class SiriHit
    {
        public string Section, Name, Sub = "", Glyph, IconPath;
        public Color Tint = Color.FromArgb(110, 110, 125);
        public Bitmap Icon;           // ready made (clipboard pictures); otherwise IconPath is loaded, else Glyph
        public Action Open, Reveal;
        public int Score;
    }

    static class SiriIndex
    {
        // 0 exact, 1 starts with it, 2 a word starts with it, 3 initials, 4 contains it, 5 its letters in order; 9 no match.
        public static int Rank(string name, string q)
        {
            if (string.IsNullOrEmpty(name)) return 9;
            string n = name.ToLowerInvariant();
            if (n == q) return 0;
            if (n.StartsWith(q)) return 1;
            if (n.Contains(" " + q)) return 2;
            string[] words = n.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
            if (q.Length > 1 && words.Length >= q.Length && new string(words.Select(w => w[0]).ToArray()).StartsWith(q)) return 3;
            if (n.Contains(q)) return 4;
            if (q.Length < 4 || n[0] != q[0]) return 9;
            int at = 0, end = 0;
            for (int i = 0; i < n.Length && at < q.Length; i++) if (n[i] == q[at]) { at++; end = i + 1; }
            return at == q.Length && end <= q.Length + 3 ? 5 : 9;
        }

        // name|ms-settings address|other words
        public static readonly string[] Windows =
        {
            "System|system|", "Display|display|screen resolution scale monitor", "Sound|sound|audio volume speaker microphone", "Notifications|notifications|", "Power & battery|powersleep|sleep energy",
            "Storage|storagesense|disk space", "Multitasking|multitasking|snap", "About this PC|about|version specs", "Bluetooth & devices|bluetooth|pair", "Printers & scanners|printers|",
            "Mouse|mousetouchpad|pointer", "Touchpad|devices-touchpad|gestures", "Typing|typing|keyboard", "Network & internet|network|", "Wi-Fi|network-wifi|wireless", "VPN|network-vpn|",
            "Personalisation|personalization|theme", "Background|personalization-background|wallpaper", "Colours|colors|accent dark light", "Lock screen settings|lockscreen|", "Taskbar|taskbar|",
            "Installed apps|appsfeatures|uninstall programs", "Default apps|defaultapps|browser", "Startup apps|startupapps|", "Accounts|yourinfo|user", "Sign-in options|signinoptions|password pin",
            "Date & time|dateandtime|clock zone", "Language & region|regionlanguage|", "Accessibility|easeofaccess|", "Privacy & security|privacy|", "Camera privacy|privacy-webcam|webcam",
            "Microphone privacy|privacy-microphone|", "Windows Update|windowsupdate|", "Night light|nightlight|blue",
        };

        // MacDock Settings page|title|other words
        public static readonly string[] Dock =
        {
            "general|General|", "appearance|Appearance|theme dark light accent", "icons|Icons|", "dock|Dock|size magnification hide", "windows|Windows & Previews|", "launchpad|Launchpad|", "widgets|Widgets|",
            "capture|Screenshots & Recording|", "screensaver|Screensaver|", "menubar|Menu Bar|clock status", "controlcenter|Control Center|", "island|Dynamic Island|", "island-widgets|Island Widgets|",
            "island-nowplaying|Now Playing|music", "island-alerts|Island Alerts|", "island-popups|Island Pop-ups|", "island-gestures|Island Gestures|", "island-siri|Siri|model assistant",
            "island-internet|Island Internet|online weather", "island-advanced|Island Advanced|", "touchpad|Touchpad Gestures|", "shortcuts|Shortcuts & Gestures|hotkey keyboard", "advanced|Advanced|", "about|About MacDock|version",
        };

        static readonly string[] Pictures = { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic", ".svg", ".tif", ".tiff" };
        static readonly string[] Docs = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf", ".csv", ".odt" };
        static readonly string[] Media = { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".mp3", ".wav", ".flac", ".m4a", ".aac" };

        public static string Group(string path, bool folder)
        {
            if (folder) return "Folders";
            string x = Path.GetExtension(path).ToLowerInvariant();
            return Pictures.Contains(x) ? "Images" : Docs.Contains(x) ? "Documents" : Media.Contains(x) ? "Music & Movies" : "Other Files";
        }

        // program data and system folders, which nobody searches for by name
        static readonly string[] Hidden = { "\\AppData\\", ":\\Windows\\", ":\\Program Files", ":\\ProgramData\\", "\\node_modules\\", "\\$Recycle.Bin\\" };

        // Names from the Windows Search index (whatever Windows indexes), newest first; hidden program data is left out.
        public static List<KeyValuePair<string, string>> Files(string query)
        {
            var found = new List<KeyValuePair<string, string>>();
            try
            {
                string safe = new string(query.Where(c => "%_[]*\"".IndexOf(c) < 0).ToArray()).Replace("'", "''");
                if (safe.Trim().Length < 2) return found;
                const string Select = "SELECT TOP 60 System.ItemNameDisplay, System.ItemPathDisplay FROM SystemIndex WHERE SCOPE='file:' AND ";
                const string Order = " ORDER BY System.DateModified DESC";
                using (var connection = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';"))
                {
                    connection.Open();
                    // words that begin with what is typed come back at once; "anywhere in the name" is slower and only fills up
                    foreach (string where in new[] { "CONTAINS(System.FileName, '\"" + safe.Trim() + "*\"')", "System.FileName LIKE '%" + safe + "%'" })
                    {
                        if (found.Count >= 12) break;
                        using (var command = new OleDbCommand(Select + where + Order, connection) { CommandTimeout = 8 })
                        using (OleDbDataReader reader = command.ExecuteReader())
                            while (reader.Read())
                            {
                                string name = reader[0] as string, path = reader[1] as string;
                                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(path) || Hidden.Any(h => path.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                                if (!found.Any(x => string.Equals(x.Value, path, StringComparison.OrdinalIgnoreCase))) found.Add(new KeyValuePair<string, string>(name, path));
                            }
                    }
                }
            }
            catch (Exception e) { Program.Log("Siri file search: " + e.Message); }
            return found;
        }
    }

    sealed partial class IslandForm
    {
        internal sealed partial class SiriView
        {
            delegate bool WindowSeen(IntPtr h, IntPtr state);
            [DllImport("user32.dll")] static extern bool EnumWindows(WindowSeen callback, IntPtr state);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
            [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
            [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out int value, int size);

            readonly List<SiriHit> hits = new List<SiriHit>();
            readonly HashSet<string> folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // found by the search thread: a slow drive must not stall typing
            readonly Dictionary<string, List<KeyValuePair<string, string>>> fileCache = new Dictionary<string, List<KeyValuePair<string, string>>>();
            readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
            readonly List<KeyValuePair<string, IntPtr>> windows = new List<KeyValuePair<string, IntPtr>>();
            System.Windows.Forms.Timer typing;
            string searched = "";
            int selected;
            bool follow;          // scroll so the selection shows
            Point lastPointer;
            volatile bool fetching, loading;

            bool Searching { get { return !listening && !thinking && answer.Length == 0 && input.Text.Trim().Length > 0; } }
            // an answer is up and follow-ups are on: typing writes the next question instead of searching
            bool Talking { get { return SiriTalk.On && (answer.Length > 0 || thinking && SiriTalk.Turns.Count > 0); } }

            void SearchOpened()
            {
                var t = new Thread(() => { try { AppDirectory.Build(); Post(Rebuild); } catch (Exception ex) { Program.Log(ex); } }) { IsBackground = true };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                EnumWindows((h, p) =>
                {
                    int cloaked;
                    if (!Native.IsWindowVisible(h) || (GetWindowLong(h, -20) & (0x80 | 0x08000000)) != 0 || DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                    var title = new StringBuilder(200);
                    if (GetWindowText(h, title, 200) > 0 && !title.ToString().StartsWith("MacDock island")) windows.Add(new KeyValuePair<string, IntPtr>(title.ToString(), h));
                    return true;
                }, IntPtr.Zero);
            }

            void SearchClosed()
            {
                if (typing != null) { typing.Dispose(); typing = null; }
                lock (iconCache) { foreach (Bitmap b in iconCache.Values) if (b != null) b.Dispose(); iconCache.Clear(); }
                hits.Clear();
            }

            // Called after every edit of the field.
            void QueryChanged()
            {
                string q = input.Text.Trim();
                if (q == searched) return;
                if (Talking)
                {
                    // typing interrupts: what has been written of the answer stays
                    if (streaming) { turn++; streaming = false; Finished(); }
                    StopVoice(); spoken = false; S.Changed();
                    return;
                }
                searched = q; selected = 0; follow = true; lastPointer = S.Pointer; // a resting pointer does not move the selection
                StopVoice(); spoken = false;
                if (answer.Length > 0) { answer = ""; asked = ""; turn++; } // typing again leaves the last answer
                thinking = false; pending = null; S.ScrollTop();
                Rebuild();
                if (typing == null)
                {
                    typing = new System.Windows.Forms.Timer { Interval = 140 }; // the index is asked once typing pauses
                    typing.Tick += (s, e) => { typing.Stop(); FindFiles(); };
                }
                typing.Stop(); typing.Start();
            }

            void FindFiles()
            {
                string q = searched;
                if (fetching || q.Length < 2 || fileCache.ContainsKey(q)) return;
                fetching = true;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var found = SiriIndex.Files(q);
                    var dirs = found.Select(x => x.Value).Where(Directory.Exists).ToList();
                    Post(() => { fetching = false; folders.UnionWith(dirs); fileCache[q] = found; Rebuild(); if (searched != q) FindFiles(); });
                    if (closed) fetching = false;
                });
            }

            static void Start(string target, string arguments = null)
            {
                ThreadPool.QueueUserWorkItem(_ => { try { Process.Start(new ProcessStartInfo(target, arguments ?? "") { UseShellExecute = true }); } catch (Exception ex) { Program.Log(ex); } });
            }

            Action Later(Action action) { return () => S.CloseThen(action); }
            Action Command(string words) { return () => { input.Clear(); searched = ""; Submit(words); }; }

            void Rebuild()
            {
                string typed = searched, q = typed.ToLowerInvariant();
                hits.Clear();
                if (q.Length == 0) return;
                IslandForm f = sheetOwner;
                string what = Regex.Replace(q, @"^(open|launch|find|search( for)?)\s+", "");
                if (what.Length == 0) what = q;
                var groups = new List<List<SiriHit>>();
                Action<string, IEnumerable<SiriHit>, int> add = (section, found, most) =>
                {
                    var list = found.Where(h => h.Score < 9).OrderBy(h => h.Score).ThenBy(h => h.Name.Length).Take(most).ToList();
                    foreach (var h in list) h.Section = section;
                    if (list.Count > 0) groups.Add(list);
                };

                string note, sum;
                bool was = IslandCalc.NoNetwork;
                IslandCalc.NoNetwork = true;
                try { sum = IslandCalc.Evaluate(typed, out note); }
                finally { IslandCalc.NoNetwork = was; }
                if (sum != null && sum != typed && Regex.IsMatch(typed, @"\d"))
                    add("Calculator", new[] { new SiriHit { Name = sum, Sub = typed + "  ·  Enter copies", Glyph = "", Tint = Color.FromArgb(255, 149, 10), Open = Later(() => { try { Clipboard.SetText(sum); } catch (Exception ex) { Program.Log(ex); } }) } }, 1);

                List<KeyValuePair<string, string>> apps;
                lock (AppDirectory.Names) apps = AppDirectory.Apps.ToList();
                add("Applications", apps.Select(a =>
                {
                    string target = ShellIcons.AppsFolderPrefix + a.Value, name = ItemNames.Display(target, a.Key);
                    string exe = a.Value.Length > 3 && a.Value[1] == ':' ? a.Value : null; // a program path, else a Store app id
                    return new SiriHit { Name = name, Sub = "Application", IconPath = target, Score = Math.Min(SiriIndex.Rank(name, what), SiriIndex.Rank(a.Key, what)), Open = Later(() => Pwa.Launch(target)), Reveal = exe == null ? null : Reveal(exe) };
                }), 5);

                Func<string, string, int> keyword = (name, words) => Math.Min(SiriIndex.Rank(name, what), what.Length > 2 && (" " + words).Contains(" " + what) ? 4 : 9);
                add("System Settings", SiriIndex.Windows.Select(r => r.Split('|')).Select(r => new SiriHit { Name = r[0], Sub = "Windows Settings", Glyph = "", Score = keyword(r[0], r[2]), Open = Later(() => Start("ms-settings:" + r[1])) })
                    .Concat(SiriIndex.Dock.Select(r => r.Split('|')).Select(r => new SiriHit { Name = r[1], Sub = "MacDock Settings", Glyph = "", Tint = Color.FromArgb(56, 142, 255), Score = keyword(r[1], r[2]), Open = Later(() => SettingsForm.ShowSettings(r[0])) })), 4);

                Func<string, string, string, Action, SiriHit> act = (name, words, glyph, open) => new SiriHit { Name = name, Sub = "System", Glyph = glyph, Tint = Color.FromArgb(150, 90, 255), Score = keyword(name, words), Open = open };
                add("Actions", new[]
                {
                    act("Toggle Dark Mode", "dark light appearance", "", Command("toggle dark mode")),
                    act("Toggle Do Not Disturb", "dnd focus notifications", "", Command("toggle do not disturb")),
                    act("Mute", "sound volume", "", Command("mute")), act("Unmute", "sound volume", "", Command("unmute")),
                    act("Volume Up", "sound louder", "", Command("volume up")), act("Volume Down", "sound quieter", "", Command("volume down")),
                    act("Brightness Up", "screen brighter", "", Command("brightness up")), act("Brightness Down", "screen dimmer", "", Command("brightness down")),
                    act("Take Screenshot", "capture screen", "", Later(ScreenCapture.Screenshot)),
                    act(ScreenCapture.Recording ? "Stop Recording" : "Record Screen", "screen recording video", "", Later(ScreenCapture.ToggleRecord)),
                    act("Lock Screen", "lock pc", "", Later(Saver.Lock)),
                    act("Sleep", "suspend standby", "", Later(() => Application.SetSuspendState(PowerState.Suspend, false, false))),
                }, 3);

                add("Open Windows", windows.Select(w => new SiriHit { Name = w.Key, Sub = "Switch to window", Glyph = "", Score = SiriIndex.Rank(w.Key, what), Open = Later(() => WinUtil.Focus(w.Value)) }), 3);

                add("Reminders", IslandNotes.Items.Select(n => new SiriHit { Name = n.Text, Sub = n.When.Length > 0 ? n.When : "Reminder", Glyph = "", Tint = Color.FromArgb(255, 159, 10), Score = SiriIndex.Rank(n.Text, what), Open = () => S.Show(new RemindersView()) }), 3);
                if (what.Length > 1)
                    add("Calendar", LocalEvents.Range(DateTime.Today, DateTime.Today.AddDays(366), true).GroupBy(e => e.Title).Select(e => e.First()).Select(e => new SiriHit { Name = e.Title, Sub = e.Start.ToString(e.AllDay ? "ddd d MMM" : "ddd d MMM, h:mm tt"), Glyph = "", Tint = Color.FromArgb(255, 69, 58), Score = SiriIndex.Rank(e.Title, what), Open = () => S.Show(new CalendarView()) }), 3);
                add("Notes", QuickNotes.All.Where(n => n.Text.Trim().Length > 0).Select(n =>
                {
                    string first = n.Text.Trim().Split('\n')[0].Trim();
                    return new SiriHit { Name = first, Sub = "Note", Glyph = "", Tint = Color.FromArgb(255, 204, 0), Score = what.Length > 1 && n.Text.ToLowerInvariant().Contains(what) ? Math.Min(4, SiriIndex.Rank(first, what)) : 9, Open = () => { QuickNotes.Select(n); S.Show(new QuickNoteView()); } };
                }), 3);

                if (f != null && what.Length > 1)
                    add("Clipboard", f.clips.Where(c => c.Label != null).Select(c => new SiriHit { Name = c.Label, Sub = "Enter copies it again", Glyph = "", Score = ((c.Text ?? c.Label).ToLowerInvariant().Contains(what)) ? 4 : 9, Open = Later(() => CopyClip(c)) }), 3);

                // files: the newest answer that belongs to what is typed (or to its beginning, while the next one is on the way)
                string key = fileCache.Keys.Where(k => typed.StartsWith(k, StringComparison.OrdinalIgnoreCase)).OrderByDescending(k => k.Length).FirstOrDefault();
                if (key != null)
                {
                    string want = typed.ToLowerInvariant();
                    var files = fileCache[key].Where(x => x.Key.ToLowerInvariant().Contains(want) || Path.GetFileName(x.Value).ToLowerInvariant().Contains(want))
                        .Select(x => new { x.Key, x.Value, Folder = folders.Contains(x.Value) }).ToList();
                    foreach (string section in new[] { "Documents", "Folders", "Images", "Music & Movies", "Other Files" })
                        add(section, files.Where(x => SiriIndex.Group(x.Value, x.Folder) == section).Select(x => new SiriHit { Name = x.Key, Sub = Path.GetDirectoryName(x.Value) ?? x.Value, IconPath = x.Value, Score = Math.Min(8, SiriIndex.Rank(x.Key, want)), Open = Later(() => Start(x.Value)), Reveal = Reveal(x.Value) }), section == "Documents" ? 4 : 3);
                }

                // the best match of all goes first, on its own
                SiriHit top = groups.Count > 0 && groups[0][0].Section == "Calculator" ? groups[0][0]
                    : groups.Select(g => g[0]).Where(h => h.Score <= 3).OrderBy(h => h.Score).FirstOrDefault();
                bool asks = typed.EndsWith("?") || Regex.IsMatch(q, @"^(set|start|remind|turn|take|what|who|how|why|when|where|cancel|stop|show my|add|create|can|is|are|tell|write)\b.+");
                var siri = new SiriHit { Section = "Siri", Name = "Ask Siri “" + typed + "”", Sub = "Commands and questions, on this PC", Glyph = "", Tint = Color.FromArgb(160, 90, 255), Open = Command(typed) };
                if (asks && (top == null || top.Section != "Calculator")) top = siri;
                if (top != null)
                {
                    foreach (var g in groups) g.Remove(top);
                    hits.Add(new SiriHit { Section = "Top Hit", Name = top.Name, Sub = top.Sub, Glyph = top.Glyph, IconPath = top.IconPath, Tint = top.Tint, Icon = top.Icon, Open = top.Open, Reveal = top.Reveal });
                }
                foreach (var g in groups) hits.AddRange(g);
                if (top != siri) hits.Add(siri);
                hits.Add(new SiriHit { Section = "More", Name = "Add Reminder", Sub = typed, Glyph = "", Tint = Color.FromArgb(255, 159, 10), Open = Command("remind me to " + typed) });
                hits.Add(new SiriHit { Section = "More", Name = "New Note", Sub = typed, Glyph = "", Tint = Color.FromArgb(255, 204, 0), Open = () => { QuickNotes.Write(QuickNotes.Create(), typed); S.Show(new QuickNoteView()); } });
                hits.Add(new SiriHit { Section = "More", Name = "Search the Web", Sub = "Opens your browser", Glyph = "", Tint = Color.FromArgb(10, 132, 255), Open = Later(() => Start("https://www.google.com/search?q=" + Uri.EscapeDataString(typed))) });
                selected = Math.Max(0, Math.Min(selected, hits.Count - 1));
                S.Changed();
            }

            Action Reveal(string path) { return Later(() => Start("explorer.exe", "/select,\"" + path + "\"")); }

            static void CopyClip(ClipEntry c)
            {
                try
                {
                    if (c.Text != null) Clipboard.SetText(c.Text);
                    else if (c.Files != null) { var l = new System.Collections.Specialized.StringCollection(); l.AddRange(c.Files); Clipboard.SetFileDropList(l); }
                    else if (c.ImagePath != null) using (var image = new Bitmap(c.ImagePath)) Clipboard.SetImage(image);
                    else if (c.Image != null) Clipboard.SetImage(c.Image);
                }
                catch (Exception ex) { Program.Log("Siri clipboard: " + ex.Message); }
            }

            // True when the key moved through or opened the results.
            bool ResultKey(Keys key)
            {
                if (!Searching || hits.Count == 0) return false;
                Keys k = key & Keys.KeyCode;
                if (k == Keys.Down || k == Keys.Up || k == Keys.Tab)
                {
                    int step = k == Keys.Up || (key & Keys.Shift) != 0 ? -1 : 1;
                    selected = (selected + step + hits.Count) % hits.Count; follow = true; S.Changed();
                    return true;
                }
                if (k != Keys.Enter) return false;
                SiriHit hit = hits[Math.Max(0, Math.Min(selected, hits.Count - 1))];
                Action run = (key & Keys.Control) != 0 ? hit.Reveal : hit.Open;
                if (run != null) run();
                return true;
            }

            Bitmap Icon(string path)
            {
                lock (iconCache)
                {
                    Bitmap b;
                    if (iconCache.TryGetValue(path, out b)) return b;
                    if (loading) return null;
                    loading = true;
                }
                // one at a time, off the UI thread: a slow drive must not stall the island
                var t = new Thread(() =>
                {
                    Bitmap made = null;
                    try { made = ShellIcons.Load(path, 64); }
                    catch (Exception ex) { Program.Log(ex); }
                    lock (iconCache) { if (closed) { if (made != null) made.Dispose(); } else iconCache[path] = made; loading = false; }
                    Post(() => { });
                }) { IsBackground = true };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                return null;
            }

            const float RowH = 42, HeadH = 22, TopH = 54;

            float ResultsHeight(float s)
            {
                float h = 16 * s; string last = null;
                foreach (SiriHit x in hits) { if (x.Section != last) { h += HeadH * s; last = x.Section; } h += (x.Section == "Top Hit" ? TopH : RowH) * s; }
                return h;
            }

            void Results(Graphics g, RectangleF panel, int a)
            {
                float s = S.Ds, y = panel.Top + 8 * s - S.Scroll, left = panel.Left + 12 * s, w = panel.Width - 24 * s;
                S.ScrollLimit(ResultsHeight(s) - panel.Height);
                bool moved = S.Pointer != lastPointer;
                lastPointer = S.Pointer;
                var state = g.Save();
                g.SetClip(new RectangleF(panel.Left, panel.Top + 6 * s, panel.Width, panel.Height - 12 * s), CombineMode.Intersect);
                string last = null;
                float chosenTop = 0, chosenBottom = 0;
                for (int i = 0; i < hits.Count; i++)
                {
                    SiriHit x = hits[i];
                    bool head = x.Section != last, top = x.Section == "Top Hit";
                    float rh = (top ? TopH : RowH) * s, begin = y;
                    if (head) { last = x.Section; if (y + HeadH * s > panel.Top && y < panel.Bottom) S.Say(g, x.Section, S.Small, S.Gray(a), new RectangleF(left + 8 * s, y + 3 * s, w, 16 * s)); y += HeadH * s; }
                    var r = new RectangleF(left, y, w, rh - 2 * s);
                    if (i == selected) { chosenTop = begin - panel.Top + S.Scroll - 8 * s; chosenBottom = r.Bottom - panel.Top + S.Scroll + 8 * s; }
                    if (r.Bottom > panel.Top && r.Top < panel.Bottom)
                    {
                        if (moved && r.Contains(S.Pointer) && panel.Contains(S.Pointer)) selected = i;
                        if (i == selected) S.Round(g, r, 13 * s, IslandSheet.A(Color.FromArgb(215, 10, 110, 235), a));
                        else if (top) S.Round(g, r, 13 * s, IslandSheet.A(Color.FromArgb(22, 255, 255, 255), a));
                        float side = (top ? 38 : 28) * s;
                        var tile = new RectangleF(r.Left + 8 * s, r.Top + (r.Height - side) / 2, side, side);
                        Bitmap icon = x.Icon ?? (x.IconPath != null ? Icon(x.IconPath) : null);
                        if (icon != null) g.DrawImage(x.Icon != null ? icon : IconGlass.Of(icon), tile); // clipboard pictures stay as they are
                        else
                        {
                            S.Round(g, tile, side * 0.26f, IslandSheet.A(x.Tint, a));
                            if (x.Glyph != null) Glyph(g, x.Glyph, tile, S.White(a));
                        }
                        float tx = r.Left + 56 * s, tw = r.Right - tx - 10 * s;
                        string name = Typography.Safe(x.Name.Replace('\r', ' ').Replace('\n', ' '));
                        S.Say(g, name, Typography.FontFor(S.Row, name), S.White(a), new RectangleF(tx, r.Top + r.Height / 2 - 17 * s, tw, 18 * s));
                        string sub = x.Sub.Replace('\r', ' ').Replace('\n', ' ');
                        if (i == selected && x.Reveal != null) sub = "Ctrl+Enter shows it in Explorer  ·  " + sub;
                        S.Say(g, sub, S.Caption, i == selected ? S.White(a * 4 / 5) : S.Gray(a), new RectangleF(tx, r.Top + r.Height / 2 + 1 * s, tw, 16 * s));
                        int at = i;
                        var area = RectangleF.Intersect(r, panel);
                        if (a > 40) S.AddHit(Rectangle.Round(area), () => { selected = at; if (hits[at].Open != null) hits[at].Open(); });
                    }
                    y += rh;
                }
                g.Restore(state);
                if (follow)
                {
                    follow = false;
                    float view = panel.Height;
                    if (selected == 0) S.ScrollTo(0);
                    else if (chosenBottom - S.Scroll > view) S.ScrollTo(chosenBottom - view);
                    else if (chosenTop < S.Scroll) S.ScrollTo(Math.Max(0, chosenTop));
                }
            }

            static void Glyph(Graphics g, string glyph, RectangleF tile, Color color)
            {
                try
                {
                    using (var path = new GraphicsPath())
                    {
                        path.AddString(glyph, Typography.SystemFamily("Segoe MDL2 Assets"), 0, tile.Height * 0.56f, PointF.Empty, StringFormat.GenericTypographic);
                        RectangleF b = path.GetBounds();
                        using (var m = new Matrix()) { m.Translate(tile.Left + tile.Width / 2 - b.Left - b.Width / 2, tile.Top + tile.Height / 2 - b.Top - b.Height / 2); path.Transform(m); }
                        using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
            }
        }
    }
}
