// The macOS open / save / choose-folder panel, and stand-ins with the same members as the Windows dialogs it replaces.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class MacOpenDialog : IDisposable
    {
        public string Title, Filter, InitialDirectory;
        public string FileName = "";
        public string[] FileNames = new string[0];
        public bool Multiselect, DereferenceLinks = true, CheckFileExists = true;

        public DialogResult ShowDialog(IWin32Window owner = null)
        {
            using (var p = new MacFilePanel(owner, MacFilePanel.Kind.Open, Title ?? "Open", InitialDirectory, Filter, "", Multiselect, true))
            {
                p.ShowDialog(owner);
                if (p.Result.Length == 0) return DialogResult.Cancel;
                FileNames = DereferenceLinks ? p.Result.Select(MacFilePanel.Follow).ToArray() : p.Result;
                FileName = FileNames[0];
                return DialogResult.OK;
            }
        }

        public void Dispose() { }
    }

    sealed class MacSaveDialog : IDisposable
    {
        public string Title, Filter, InitialDirectory;
        public string FileName = "";

        public DialogResult ShowDialog(IWin32Window owner = null)
        {
            string folder = InitialDirectory, name = FileName ?? "";
            if (Path.IsPathRooted(name)) { folder = Path.GetDirectoryName(name); name = Path.GetFileName(name); }
            using (var p = new MacFilePanel(owner, MacFilePanel.Kind.Save, Title ?? "Save", folder, Filter, name, false, true))
            {
                p.ShowDialog(owner);
                if (p.Result.Length == 0) return DialogResult.Cancel;
                FileName = p.Result[0];
                return DialogResult.OK;
            }
        }

        public void Dispose() { }
    }

    sealed class MacFolderDialog : IDisposable
    {
        public string Description;
        public string SelectedPath = "";
        public bool ShowNewFolderButton = true;

        public DialogResult ShowDialog(IWin32Window owner = null)
        {
            using (var p = new MacFilePanel(owner, MacFilePanel.Kind.Folder, Description ?? "Choose a folder", SelectedPath, null, "", false, ShowNewFolderButton))
            {
                p.ShowDialog(owner);
                if (p.Result.Length == 0) return DialogResult.Cancel;
                SelectedPath = p.Result[0];
                return DialogResult.OK;
            }
        }

        public void Dispose() { }
    }

    sealed class MacFilePanel : MacPanelBase
    {
        public enum Kind { Open, Save, Folder }

        const int Wide = 720, Tall = 480, Side = 164, ListTop = 84, RowH = 26;
        const int BackId = 1, ForwardId = 2, UpId = 3, SearchId = 4, NameId = 5, FilterId = 6, NewId = 7, CancelId = 8, OkId = 9, BarId = 10, PlaceId = 100, RowId = 1000;

        sealed class Entry { public string Name, Path; public bool Folder; public long Size; public DateTime Date; }
        sealed class Place { public string Label, Path, Glyph; }

        static string lastFolder;

        readonly Kind kind;
        readonly bool multi, canMake;
        readonly string heading;
        readonly List<KeyValuePair<string, string>> filters = new List<KeyValuePair<string, string>>(); // name, patterns
        readonly List<Place> places = new List<Place>();
        readonly List<Entry> all = new List<Entry>(), shown = new List<Entry>();
        readonly HashSet<int> chosen = new HashSet<int>();
        readonly Stack<string> back = new Stack<string>(), forward = new Stack<string>();
        string folder, search = "", name, status = "";
        int filter, anchor = -1, generation;
        float scroll, grabScroll, grabY;
        SmoothScroll smooth;
        bool nameFocus, fresh;

        public string[] Result = new string[0];

        public MacFilePanel(IWin32Window owner, Kind kind, string title, string start, string filterText, string fileName, bool multiselect, bool newFolder)
            : base(owner, Wide, Tall, title)
        {
            this.kind = kind; heading = title; multi = multiselect; canMake = newFolder && kind != Kind.Open; name = fileName;
            nameFocus = kind == Kind.Save; fresh = nameFocus;
            string[] parts = (filterText ?? "").Split('|');
            for (int i = 0; i + 1 < parts.Length; i += 2) filters.Add(new KeyValuePair<string, string>(Regex.Replace(parts[i], @"\s*\(.*\)", ""), parts[i + 1]));

            Func<Environment.SpecialFolder, string> sf = Environment.GetFolderPath;
            string home = sf(Environment.SpecialFolder.UserProfile);
            Action<string, string, string> add = (label, path, glyph) => places.Add(new Place { Label = label, Path = path, Glyph = glyph });
            add("Home", home, "house");
            add("Desktop", sf(Environment.SpecialFolder.DesktopDirectory), "desktop");
            add("Documents", sf(Environment.SpecialFolder.MyDocuments), "doc");
            add("Downloads", Path.Combine(home, "Downloads"), "down");
            add("Pictures", sf(Environment.SpecialFolder.MyPictures), "photo");
            add("Music", sf(Environment.SpecialFolder.MyMusic), "music");
            add("Videos", sf(Environment.SpecialFolder.MyVideos), "film");
            foreach (string drive in Environment.GetLogicalDrives()) if (places.Count < 14) add("Drive " + drive.TrimEnd('\\'), drive, "drive");

            folder = !string.IsNullOrEmpty(start) && SafeExists(start) ? start : lastFolder != null && SafeExists(lastFolder) ? lastFolder : sf(Environment.SpecialFolder.MyDocuments);
        }

        static bool SafeExists(string path) { try { return Directory.Exists(path); } catch { return false; } }

        // The target of a shortcut, as the Windows dialog hands it back.
        public static string Follow(string path)
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                string target = shell.CreateShortcut(path).TargetPath;
                return string.IsNullOrEmpty(target) ? path : target;
            }
            catch { return path; }
        }

        // ---------- the folder's contents (read off the UI thread: slow and sleeping drives) ----------

        protected override void OnShown(EventArgs e) { base.OnShown(e); Load0(); }

        void Load0()
        {
            all.Clear(); shown.Clear(); chosen.Clear(); anchor = -1; scroll = 0; status = "Loading...";
            int mine = ++generation;
            string from = folder;
            string patterns = filters.Count > 0 ? filters[filter].Value : "*.*";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var found = new List<Entry>();
                string problem = "";
                try
                {
                    var match = patterns.Split(';').Select(p => p.Trim()).Where(p => p.Length > 0).Select(p => p == "*.*" || p == "*" ? null
                        : new Regex("^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase)).ToArray();
                    foreach (FileSystemInfo f in new DirectoryInfo(from).EnumerateFileSystemInfos())
                    {
                        if ((f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        bool dir = (f.Attributes & FileAttributes.Directory) != 0;
                        if (!dir && (kind == Kind.Folder || !match.Any(m => m == null || m.IsMatch(f.Name)))) continue;
                        found.Add(new Entry { Name = f.Name, Path = f.FullName, Folder = dir, Size = dir ? 0 : ((FileInfo)f).Length, Date = f.LastWriteTime });
                    }
                    found = found.OrderByDescending(x => x.Folder).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                    if (found.Count == 0) problem = "Empty folder";
                }
                catch (UnauthorizedAccessException) { problem = "You don't have permission to see this folder"; }
                catch (Exception ex) { problem = ex.Message; }
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (mine != generation || IsDisposed) return;
                        all.AddRange(found); status = problem; Filter0(); Redraw();
                    }));
                }
                catch (InvalidOperationException) { } // closed meanwhile
            });
        }

        void Filter0()
        {
            shown.Clear(); chosen.Clear(); anchor = -1; scroll = 0;
            shown.AddRange(all.Where(x => search.Length == 0 || x.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0));
        }

        void Go(string to, bool remember = true)
        {
            if (string.IsNullOrEmpty(to) || !SafeExists(to)) return;
            if (remember && to != folder) { back.Push(folder); forward.Clear(); }
            folder = to; search = "";
            Load0(); Redraw();
        }

        string Parent { get { try { var p = Directory.GetParent(folder.TrimEnd('\\')); return p == null ? null : p.FullName; } catch { return null; } } }

        // ---------- layout ----------

        RectangleF ListRect { get { return new RectangleF(Side + 8, ListTop, Wide - Side - 16, Tall - ListTop - (kind == Kind.Save ? 98 : 60)); } }
        static RectangleF NavBox(int i) { return new RectangleF(Side + 10 + i * 30, 36, 28, 28); }
        static RectangleF SearchBox { get { return new RectangleF(Wide - 206, 36, 194, 28); } }
        static RectangleF NameBox { get { return new RectangleF(Side + 76, Tall - 90, Wide - Side - 88, 30); } }
        static RectangleF FilterBox { get { return new RectangleF(Side + 10, Tall - 44, 170, 30); } }
        RectangleF NewBox { get { return new RectangleF(filters.Count > 1 ? Side + 188 : Side + 10, Tall - 44, 100, 30); } }
        static RectangleF CancelBox { get { return new RectangleF(Wide - 226, Tall - 44, 104, 30); } }
        static RectangleF OkBox { get { return new RectangleF(Wide - 116, Tall - 44, 104, 30); } }
        static RectangleF PlaceBox(int i) { return new RectangleF(8, 40 + i * 28 + (i >= 7 ? 26 : 0), Side - 16, 26); }
        float MaxScroll { get { return Math.Max(0, shown.Count * RowH - ListRect.Height); } }

        RectangleF Thumb
        {
            get
            {
                RectangleF list = ListRect;
                float max = MaxScroll;
                if (max <= 0) return RectangleF.Empty;
                float h = Math.Max(28, list.Height * list.Height / (shown.Count * RowH));
                return new RectangleF(list.Right - 7, list.Y + (list.Height - h) * scroll / max, 5, h);
            }
        }

        protected override int At(PointF p)
        {
            for (int i = 0; i < 3; i++) if (NavBox(i).Contains(p)) return BackId + i;
            if (SearchBox.Contains(p)) return SearchId;
            if (kind == Kind.Save && NameBox.Contains(p)) return NameId;
            if (filters.Count > 1 && FilterBox.Contains(p)) return FilterId;
            if (canMake && NewBox.Contains(p)) return NewId;
            if (CancelBox.Contains(p)) return CancelId;
            if (OkBox.Contains(p)) return OkId;
            for (int i = 0; i < places.Count; i++) if (PlaceBox(i).Contains(p)) return PlaceId + i;
            RectangleF list = ListRect;
            if (list.Contains(p))
            {
                if (MaxScroll > 0 && p.X > list.Right - 12) return BarId;
                int row = (int)((p.Y - list.Y + scroll) / RowH);
                if (row >= 0 && row < shown.Count) return RowId + row;
            }
            return 0;
        }

        // ---------- drawing ----------

        protected override void PaintContent(Graphics g)
        {
            Font body = Typography.Text(9.5f), small = Typography.Text(8.5f), bold = Typography.Text(8.5f, Weight.Semibold);
            Fill(g, new RectangleF(1, 1, Side, Tall - 3), 17, Wash(Theme.Light ? 10 : 12));
            Say(g, "Favourites", bold, Soft, new RectangleF(18, 16, Side - 20, 20), StringAlignment.Near);
            Say(g, "Locations", bold, Soft, new RectangleF(18, PlaceBox(7).Y - 22, Side - 20, 20), StringAlignment.Near);
            for (int i = 0; i < places.Count; i++)
            {
                RectangleF r = PlaceBox(i);
                bool here = string.Equals(places[i].Path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                if (here || hover == PlaceId + i) Fill(g, r, 7, Wash(here ? 34 : 18));
                Symbol(g, places[i].Glyph, r.X + 15, r.Y + r.Height / 2, Blue);
                Say(g, places[i].Label, body, Ink, new RectangleF(r.X + 30, r.Y, r.Width - 32, r.Height), StringAlignment.Near);
            }

            Say(g, heading, Typography.Text(10f, Weight.Semibold), Ink, new RectangleF(Side + 10, 8, Wide - Side - 20, 22));
            for (int i = 0; i < 3; i++)
            {
                RectangleF r = NavBox(i);
                bool on = i == 0 ? back.Count > 0 : i == 1 ? forward.Count > 0 : Parent != null;
                if (on && hover == BackId + i) Fill(g, r, 8, Wash(26));
                Symbol(g, i == 0 ? "left" : i == 1 ? "right" : "up", r.X + 14, r.Y + 14, on ? Ink : Wash(70));
            }
            string title = Path.GetFileName(folder.TrimEnd('\\'));
            Say(g, title.Length == 0 ? folder : title, Typography.Text(10f, Weight.Semibold), Ink, new RectangleF(Side + 106, 36, SearchBox.X - Side - 116, 28), StringAlignment.Near);
            FieldBox(g, SearchBox, search.Length == 0 ? "" : search, "Search or type a path", !nameFocus, false);

            RectangleF list = ListRect;
            Fill(g, list, 10, Theme.Light ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(60, 0, 0, 0));
            Say(g, "Name", bold, Soft, new RectangleF(list.X + 34, list.Y - 18, 100, 16), StringAlignment.Near);
            Say(g, "Date Modified", bold, Soft, new RectangleF(list.Right - 218, list.Y - 18, 120, 16), StringAlignment.Near);
            Say(g, "Size", bold, Soft, new RectangleF(list.Right - 90, list.Y - 18, 76, 16), StringAlignment.Far);
            GraphicsState state = g.Save();
            g.SetClip(list);
            for (int i = (int)(scroll / RowH); i < shown.Count && i * RowH - scroll < list.Height; i++)
            {
                Entry x = shown[i];
                var r = new RectangleF(list.X + 4, list.Y + i * RowH - scroll, list.Width - 8, RowH);
                bool on = chosen.Contains(i);
                if (on) Fill(g, r, 6, Blue);
                else if (hover == RowId + i) Fill(g, r, 6, Wash(18));
                else if (i % 2 == 1) Fill(g, r, 6, Wash(8));
                Color ink = on ? Color.White : Ink, soft = on ? Color.FromArgb(220, 255, 255, 255) : Soft;
                Symbol(g, x.Folder ? "folder" : "doc", r.X + 15, r.Y + RowH / 2, on ? Color.White : x.Folder ? Color.FromArgb(64, 169, 255) : Soft);
                Say(g, x.Name, body, ink, new RectangleF(r.X + 30, r.Y, r.Width - 258, RowH), StringAlignment.Near);
                Say(g, x.Date.ToString("d MMM yyyy, HH:mm"), small, soft, new RectangleF(list.Right - 218, r.Y, 124, RowH), StringAlignment.Near);
                Say(g, x.Folder ? "--" : Bytes(x.Size), small, soft, new RectangleF(list.Right - 90, r.Y, 76, RowH), StringAlignment.Far);
            }
            g.Restore(state);
            if (shown.Count == 0) Say(g, search.Length > 0 && status.Length == 0 ? "No matches" : status, body, Soft, list);
            if (MaxScroll > 0) Fill(g, Thumb, 2.5f, Wash(held == BarId || hover == BarId ? 130 : 70));

            if (kind == Kind.Save)
            {
                Say(g, "Save As:", body, Ink, new RectangleF(Side + 10, NameBox.Y, 60, NameBox.Height), StringAlignment.Near);
                FieldBox(g, NameBox, name, "Name", nameFocus, nameFocus && fresh);
            }
            if (filters.Count > 1)
            {
                Fill(g, FilterBox, 15, Wash(hover == FilterId ? 34 : 20));
                Say(g, filters[filter].Key, body, Ink, new RectangleF(FilterBox.X + 12, FilterBox.Y, FilterBox.Width - 32, 30), StringAlignment.Near);
                Symbol(g, "updown", FilterBox.Right - 14, FilterBox.Y + 15, Soft);
            }
            if (canMake) Push(g, NewBox, "New Folder", NewId, false);
            Push(g, CancelBox, "Cancel", CancelId, false);
            Push(g, OkBox, kind == Kind.Save ? "Save" : kind == Kind.Folder ? "Choose" : "Open", OkId, true, Ready);
        }

        static string Bytes(long n)
        {
            return n < 1000 ? n + " bytes" : n < 1000000 ? (n / 1000) + " KB" : n < 1000000000 ? (n / 1e6).ToString("0.#") + " MB" : (n / 1e9).ToString("0.##") + " GB";
        }

        // Line symbols in the SF Symbols style, centred on (x, y), about 14 across.
        static void Symbol(Graphics g, string what, float x, float y, Color c)
        {
            GraphicsState state = g.Save();
            g.TranslateTransform(x, y);
            using (var p = new Pen(c, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var b = new SolidBrush(c))
            {
                Func<float[], PointF[]> pts = v => Enumerable.Range(0, v.Length / 2).Select(i => new PointF(v[i * 2], v[i * 2 + 1])).ToArray();
                switch (what)
                {
                    case "folder": g.FillPolygon(b, pts(new[] { -7f, -5.5f, -2.5f, -5.5f, -0.5f, -3.5f, 7, -3.5f, 7, 5.5f, -7, 5.5f })); break;
                    case "doc": g.DrawPolygon(p, pts(new[] { -5f, -7, 1.5f, -7, 5, -3.5f, 5, 7, -5, 7 })); g.DrawLines(p, pts(new[] { 1.5f, -7, 1.5f, -3.5f, 5, -3.5f })); break;
                    case "house": g.DrawLines(p, pts(new[] { -7f, 0, 0, -6, 7, 0 })); g.DrawLines(p, pts(new[] { -5f, -1, -5, 6, 5, 6, 5, -1 })); break;
                    case "desktop": g.DrawRectangle(p, -7, -6, 14, 9.5f); g.DrawLine(p, -3, 6.5f, 3, 6.5f); g.DrawLine(p, 0, 3.5f, 0, 6.5f); break;
                    case "down": g.DrawEllipse(p, -7, -7, 14, 14); g.DrawLine(p, 0, -3.5f, 0, 3.5f); g.DrawLines(p, pts(new[] { -3f, 0.5f, 0, 3.5f, 3, 0.5f })); break;
                    case "photo": g.DrawRectangle(p, -7, -5.5f, 14, 11); g.DrawLines(p, pts(new[] { -7f, 3, -2, -1, 2, 3, 4, 1, 7, 3.5f })); g.FillEllipse(b, 1.5f, -3.5f, 2.5f, 2.5f); break;
                    case "music": g.FillEllipse(b, -5, 2.5f, 4.5f, 3.8f); g.FillEllipse(b, 2, 1, 4.5f, 3.8f); g.DrawLines(p, pts(new[] { -1f, 4, -1, -5, 6, -6.5f, 6, 3 })); break;
                    case "film": g.DrawRectangle(p, -7, -5, 14, 10); g.FillPolygon(b, pts(new[] { -2f, -2.5f, 3, 0, -2, 2.5f })); break;
                    case "drive": g.DrawRectangle(p, -7, -3.5f, 14, 7); g.FillEllipse(b, 2.5f, -1, 2, 2); break;
                    case "left": g.DrawLines(p, pts(new[] { 2f, -5, -3, 0, 2, 5 })); break;
                    case "right": g.DrawLines(p, pts(new[] { -2f, -5, 3, 0, -2, 5 })); break;
                    case "up": g.DrawLines(p, pts(new[] { -5f, 2, 0, -3, 5, 2 })); break;
                    case "updown": g.DrawLines(p, pts(new[] { -3f, -2, 0, -5, 3, -2 })); g.DrawLines(p, pts(new[] { -3f, 2, 0, 5, 3, 2 })); break;
                }
            }
            g.Restore(state);
        }

        // ---------- choosing ----------

        bool Ready
        {
            get
            {
                if (kind == Kind.Folder) return true;
                if (kind == Kind.Save) return name.Trim().Length > 0 || chosen.Any(i => shown[i].Folder);
                return chosen.Count > 0;
            }
        }

        void Accept()
        {
            if (!Ready || Leaving) return;
            List<Entry> picked = chosen.OrderBy(i => i).Select(i => shown[i]).ToList();
            if (kind == Kind.Folder) { Done0(new[] { picked.Count == 1 ? picked[0].Path : folder }); return; }
            if (picked.Count == 1 && picked[0].Folder && !(kind == Kind.Save && nameFocus && name.Trim().Length > 0)) { Go(picked[0].Path); return; }
            if (kind == Kind.Open)
            {
                string[] files = picked.Where(x => !x.Folder).Select(x => x.Path).ToArray();
                if (files.Length > 0) Done0(files);
                return;
            }
            string typed = name.Trim();
            if (typed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { MacBox.Show(this, "A file name can't contain \\ / : * ? \" < > |"); return; }
            // the filter's extension, when none was typed
            if (filters.Count > 0)
            {
                string ext = Path.GetExtension(filters[filter].Value.Split(';')[0]);
                if (ext.Length > 1 && !ext.Contains("*") && !filters[filter].Value.Split(';').Any(p => typed.EndsWith(p.TrimStart('*'), StringComparison.OrdinalIgnoreCase))) typed += ext;
            }
            string full = Path.Combine(folder, typed);
            if (File.Exists(full) && MacBox.Show(this, "\"" + typed + "\" already exists. Do you want to replace it?", "Replace file?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            Done0(new[] { full });
        }

        void Done0(string[] result) { Result = result; lastFolder = folder; Leave0(true); }

        void Select0(int row, bool extend, bool toggle)
        {
            if (multi && extend && anchor >= 0) { chosen.Clear(); for (int i = Math.Min(anchor, row); i <= Math.Max(anchor, row); i++) chosen.Add(i); return; }
            if (multi && toggle) { if (!chosen.Remove(row)) chosen.Add(row); }
            else { chosen.Clear(); chosen.Add(row); }
            anchor = row;
            if (kind == Kind.Save && !shown[row].Folder) { name = shown[row].Name; fresh = false; }
        }

        protected override void Pressed(int id, PointF p, MouseEventArgs e)
        {
            if (id == SearchId) nameFocus = false;
            if (id == NameId) { nameFocus = true; fresh = false; }
            if (id == BarId)
            {
                RectangleF t = Thumb;
                if (p.Y < t.Y || p.Y > t.Bottom) scroll = Math.Max(0, Math.Min(MaxScroll, (p.Y - ListRect.Y - t.Height / 2) / (ListRect.Height - t.Height) * MaxScroll));
                grabY = p.Y; grabScroll = scroll;
            }
            if (id >= RowId)
            {
                Select0(id - RowId, (ModifierKeys & Keys.Shift) != 0, (ModifierKeys & Keys.Control) != 0);
                if (e.Clicks == 2) { nameFocus = false; Accept(); }
            }
        }

        protected override void Dragged(int id, PointF p)
        {
            if (id != BarId) return;
            RectangleF t = Thumb;
            scroll = Math.Max(0, Math.Min(MaxScroll, grabScroll + (p.Y - grabY) / Math.Max(1, ListRect.Height - t.Height) * MaxScroll));
            Redraw();
        }

        protected override void Clicked(int id)
        {
            if (id == BackId && back.Count > 0) { forward.Push(folder); Go(back.Pop(), false); }
            else if (id == ForwardId && forward.Count > 0) { back.Push(folder); Go(forward.Pop(), false); }
            else if (id == UpId) Go(Parent);
            else if (id == FilterId) { filter = (filter + 1) % filters.Count; Load0(); }
            else if (id == NewId) NewFolder();
            else if (id == CancelId) Leave0(false);
            else if (id == OkId) Accept();
            else if (id >= PlaceId && id < PlaceId + places.Count) Go(places[id - PlaceId].Path);
        }

        void NewFolder()
        {
            string wanted = MacSheet.Show(this, "New Folder", "", "Create", "untitled folder");
            if (string.IsNullOrWhiteSpace(wanted)) return;
            try
            {
                if (wanted.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException("A folder name can't contain \\ / : * ? \" < > |");
                string full = Path.Combine(folder, wanted.Trim());
                Directory.CreateDirectory(full);
                Go(full);
            }
            catch (Exception ex) { MacBox.Show(this, ex.Message); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Point at = e.Location;
            (smooth ?? (smooth = new SmoothScroll(this, () => scroll, v => scroll = v, () => MaxScroll, () => ListRect.Height, () => { hover = At(Logical(PointToClient(Cursor.Position))); Redraw(); }))).Wheel(e.Delta, RowH * 3 / 120f);
        }

        // ---------- keyboard ----------

        void Typed(string next)
        {
            if (nameFocus) { name = next; fresh = false; }
            else { search = next; Filter0(); }
            Redraw();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (Leaving) return true;
            Keys key = keyData & Keys.KeyCode;
            if (keyData == Keys.Escape) { Leave0(false); return true; }
            if (key == Keys.Enter)
            {
                if (!nameFocus && (search.Contains(":\\") || search.StartsWith("\\\\"))) { Go(search.Trim().Trim('"')); return true; }
                if (!nameFocus && chosen.Count == 0 && shown.Count == 1 && search.Length > 0) Select0(0, false, false);
                Accept(); if (!IsDisposed) Redraw();
                return true;
            }
            if (keyData == (Keys.Alt | Keys.Up)) { Go(Parent); return true; }
            if (key == Keys.Up || key == Keys.Down)
            {
                if (shown.Count == 0) return true;
                int at = chosen.Count == 0 ? -1 : key == Keys.Up ? chosen.Min() : chosen.Max();
                at = Math.Max(0, Math.Min(shown.Count - 1, at + (key == Keys.Up ? -1 : 1)));
                Select0(at, (keyData & Keys.Shift) != 0, false);
                scroll = Math.Max(0, Math.Min(MaxScroll, Math.Max((at + 1) * RowH - ListRect.Height, Math.Min(scroll, at * RowH))));
                nameFocus = false;
                Redraw();
                return true;
            }
            if (key == Keys.Tab) { if (kind == Kind.Save) { nameFocus = !nameFocus; fresh = nameFocus; Redraw(); } return true; }
            if (key == Keys.Back)
            {
                string now = nameFocus ? name : search;
                if (now.Length > 0) Typed(nameFocus && fresh ? "" : now.Substring(0, now.Length - 1));
                else if (!nameFocus) Go(Parent);
                return true;
            }
            if (keyData == (Keys.Control | Keys.A)) { if (multi) { for (int i = 0; i < shown.Count; i++) if (!shown[i].Folder) chosen.Add(i); Redraw(); } return true; }
            if (keyData == (Keys.Control | Keys.V))
            {
                try
                {
                    string clip = Clipboard.GetText().Replace("\r", "").Replace("\n", "");
                    Typed(nameFocus && fresh ? clip : (nameFocus ? name : search) + clip);
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (Leaving || char.IsControl(e.KeyChar)) return;
            e.Handled = true;
            // a new name replaces the old one, but keeps its extension
            if (nameFocus && fresh) { keepExtension = true; Typed(e.KeyChar + Path.GetExtension(name)); }
            else Typed(nameFocus ? Insert(name, e.KeyChar) : search + e.KeyChar);
        }

        bool keepExtension;

        string Insert(string now, char c)
        {
            string ext = Path.GetExtension(now);
            if (!keepExtension || ext.Length == 0) return now + c;
            return now.Substring(0, now.Length - ext.Length) + c + ext;
        }
    }
}
