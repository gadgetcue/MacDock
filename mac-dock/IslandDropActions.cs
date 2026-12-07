// Drop actions: while files are dragged onto the island, tiles under the file shelf's drop zone take them to
// File Share (QR / browser), LocalSend, a zip, or the clipboard (paths). Dropping anywhere else still adds them to the shelf.
// Originals are never changed, moved or deleted. Setting (dock.txt): island-actions.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Windows.Forms;

namespace MacDock
{
    static class ZipItems
    {
        // Zips files and folders into a new archive next to the first one; never overwrites. Returns its path.
        public static string Create(string[] paths)
        {
            string first = paths[0].TrimEnd('\\');
            string dir = Path.GetDirectoryName(first);
            if (string.IsNullOrEmpty(dir)) throw new IOException("Drives can't be zipped");
            string stem = paths.Length > 1 ? "Archive" : Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first);
            if (string.IsNullOrEmpty(stem)) stem = "Archive";
            string part = Path.Combine(dir, stem + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".zip.part");
            try
            {
                using (var fs = new FileStream(part, FileMode.CreateNew))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string p in paths)
                    {
                        string full = p.TrimEnd('\\'), name = Path.GetFileName(full);
                        string unique = name;
                        for (int i = 2; !used.Add(unique); i++) unique = Path.GetFileNameWithoutExtension(name) + " " + i + Path.GetExtension(name);
                        Add(zip, full, unique, part);
                    }
                }
                string target = Path.Combine(dir, stem + ".zip");
                for (int i = 2; File.Exists(target) || Directory.Exists(target); i++) target = Path.Combine(dir, stem + " " + i + ".zip");
                File.Move(part, target);
                return target;
            }
            catch
            {
                try { File.Delete(part); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // only our own half-written archive
                throw;
            }
        }

        static void Add(ZipArchive zip, string path, string entry, string self)
        {
            if (Directory.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return; // links could loop
                string[] children = Directory.GetFileSystemEntries(path);
                if (children.Length == 0) zip.CreateEntry(entry + "/");
                foreach (string c in children) Add(zip, c, entry + "/" + Path.GetFileName(c), self);
            }
            else if (!string.Equals(path, self, StringComparison.OrdinalIgnoreCase))
                zip.CreateEntryFromFile(path, entry, CompressionLevel.Optimal);
        }
    }

    sealed partial class IslandForm
    {
        const int ToastAction = 40;
        static readonly string[] ActionNames = { "LocalSend", "Zip", "Copy path", "Reduce size", "Convert", "File Share" };
        static readonly string[] ActionGlyphs = { "localsend", "doc.zipper", "doc.on.doc", "", "", "iphone" };
        readonly Rectangle[] actionRects = new Rectangle[6];
        int dropAction = -1; // tile under the dragged files

        static bool FileActionsOn { get { return SetCfg.GetBool("island-actions", true); } }
        bool DropActionsShown { get { return dropOver && (FileActionsOn || dragReduce || dragConvert); } }
        int DropActionsHeight() { return DropActionsShown ? (int)(62 * Ds) : 0; }

        int DropActionAt(DragEventArgs e)
        {
            if (!DropActionsShown) return -1;
            Point p = PointToClient(new Point(e.X, e.Y));
            for (int i = 0; i < actionRects.Length; i++) if (actionRects[i].Contains(p)) return i;
            return -1;
        }

        void DropActionsHover(DragEventArgs e)
        {
            int at = DropActionAt(e);
            if (at == dropAction) return;
            dropAction = at;
            Wake();
            Redraw();
        }

        // True when the files were dropped on a tile and handled here.
        bool DropActionsRun(int at, string[] files)
        {
            dropAction = -1;
            Array.Clear(actionRects, 0, actionRects.Length);
            if (at < 0 || files == null || files.Length == 0) return false;
            mode = Mode.Idle;
            // Run after the drop returns, so the app the files came from is not kept waiting.
            BeginInvoke((Action)delegate
            {
                if (at == 0) LocalSendPopup.Open(files);
                else if (at == 1) ZipDropped(files);
                else if (at == 2) CopyPaths(files);
                else if (at == ActReduce) ImageJobs.Reduce(files);
                else if (at == ActShare) ShareCard.Open(files);
                else ImageJobs.Convert(files);
            });
            Wake();
            return true;
        }

        void ActionToast(string text, string sub, string glyph, Color color, double seconds)
        {
            if (mode == Mode.Panel) mode = Mode.Idle;
            ShowToast(text, sub, color, ToastAction, -1, seconds, glyph, null);
        }

        void CopyPaths(string[] files)
        {
            try { Clipboard.SetText(string.Join("\r\n", files), TextDataFormat.UnicodeText); }
            catch { ActionToast("Copy failed", "Clipboard is busy", "doc.on.doc", Color.FromArgb(255, 69, 58), 2.5); return; }
            ActionToast(files.Length == 1 ? "Path copied" : files.Length + " paths copied", "", "doc.on.doc", Color.FromArgb(10, 132, 255), 2);
        }

        void ZipDropped(string[] files)
        {
            ActionToast("Zipping…", "", "doc.zipper", Color.FromArgb(255, 214, 10), 2);
            var t = new System.Threading.Thread(delegate ()
            {
                string made = null, error = null;
                try { made = ZipItems.Create(files); }
                catch (Exception ex) { error = ex.Message; Program.Log("island zip: " + ex.Message); }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (made == null) { ActionToast("Zip failed", Typography.Safe(error), "doc.zipper", Color.FromArgb(255, 69, 58), 4); return; }
                        Program.Log("island zip: made " + made);
                        ShelfAdd(new[] { made }); // ready to drag out
                        string name = Path.GetFileName(made);
                        if (name.Length > 24) name = name.Substring(0, 14) + "…" + name.Substring(name.Length - 8);
                        ActionToast("Zipped", Typography.Safe(name), "doc.zipper", Color.FromArgb(48, 209, 88), 3);
                    });
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
            t.IsBackground = true;
            t.Start();
        }

        void DrawDropActions(Graphics g, RectangleF pill, float top, Brush white, int alpha)
        {
            if (!DropActionsShown) return;
            var ids = new List<int>();
            if (FileActionsOn) ids.AddRange(new[] { ActShare, 0, 1, 2 });
            if (dragReduce) ids.Add(ActReduce);
            if (dragConvert) ids.Add(ActConvert);
            Array.Clear(actionRects, 0, actionRects.Length);
            float gap = 8 * Ds, w = (pill.Width - 24 - (ids.Count - 1) * gap) / ids.Count, h = 52 * Ds;
            var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            for (int slot = 0; slot < ids.Count; slot++)
            {
                int i = ids[slot];
                var r = new Rectangle((int)(pill.Left + 12 + slot * (w + gap)), (int)(top + 2), (int)w, (int)h);
                actionRects[i] = r;
                bool hot = i == dropAction;
                var shown = hot ? Rectangle.Inflate(r, 3, 2) : r; // the tile under the files lifts
                using (var path = Layered.RoundedRect(shown, 14))
                using (var fb = new SolidBrush(A(hot ? Color.FromArgb(10, 132, 255) : Color.FromArgb(40, 255, 255, 255), alpha)))
                    g.FillPath(fb, path);
                if (i == ActReduce || i == ActConvert) ImageToolUi.Glyph(g, i == ActConvert, r.Left + r.Width / 2f, shown.Top + 18 * Ds, (hot ? 0.95f : 0.82f) * Ds, A(Color.White, alpha));
                else IslandSharp.Cc(g, ActionGlyphs[i], r.Left + r.Width / 2f, shown.Top + 18 * Ds, (hot ? 0.95f : 0.82f) * Ds, A(Color.White, alpha));
                g.DrawStringAA(ActionNames[i], nameFont, white, new RectangleF(r.Left, shown.Bottom - 22 * Ds, r.Width, 18 * Ds), center);
            }
        }
    }
}
