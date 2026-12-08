// Island clipboard shelf: recent copies (text, images, files). Click a row to copy it again, drag it into any app.
// History lasts for one run; full-size pictures wait in scratch\clip, not in memory. Copies marked "exclude from history" (password managers) are skipped.
// Setting (dock.txt): island-clipboard.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        sealed class ClipEntry
        {
            public string Text;      // text entry
            public string[] Files;   // file entry
            public bool IsImage;
            public Bitmap Image;     // image entry (full size), only until it is written to ImagePath
            public string ImagePath;
            public Bitmap Thumb;     // image thumbnail or file icon
            public string Label, Sub, Key;
            public float Gone;       // 0..1 while a dismissed row collapses
            public bool Removing;
            public bool Pinned;
        }

        struct ClipRect { public Rectangle Rect; public ClipEntry Item; }

        const int ClipMax = 5, ClipKeep = 25, ClipKeepImages = 6;
        const long ClipMaxPixels = 36000000;
        readonly List<ClipEntry> clips = new List<ClipEntry>(); // newest first
        readonly List<ClipRect> clipRects = new List<ClipRect>();
        ClipEntry clipPressed;
        Point clipPressAt;
        double clipScroll;              // rows; the drawn position follows it on a spring
        Spring clipShown = new Spring(0);

        static bool ClipOn { get { return SetCfg.GetBool("island-clipboard", false); } }
        static int ClipRowH { get { return (int)(36 * Ds) + 6; } }

        int ClipHeight() { float r = Math.Min(ClipMax, clips.Sum(c => 1 - c.Gone)); return (clips.Count > 0 ? (int)(r * ClipRowH) + FooterH : 30) + 6; }

        bool StepClip(double dt)
        {
            bool busy = clipTab && (StepWheel(true, ref clipScroll, ref clipShown, dt) || StepList(ref clipShown, clipScroll, dt));
            for (int i = clips.Count - 1; i >= 0; i--)
            {
                if (!clips[i].Removing) continue;
                clips[i].Gone = Math.Min(1f, clips[i].Gone + (float)(dt / 0.18));
                if (clips[i].Gone >= 1f) ClipRemove(i);
                busy = true;
            }
            return busy;
        }

        void OnClipboardChanged()
        {
            if (!ClipOn) return;
            try
            {
                uint pid; Native.GetWindowThreadProcessId(GetClipboardOwner(), out pid);
                if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id) return;
                ClipEntry entry = null;
                for (int i = 0; i < 3 && entry == null; i++)
                {
                    try { entry = ReadClip(); if (entry == null) return; }
                    catch { System.Threading.Thread.Sleep(25); }
                }
                if (entry == null) return;
                ClipAdd(entry);
                if (mode == Mode.Panel || mode == Mode.Notif || !Enabled || !IslandCfg.CopyPopOn || !IslandRules.Allows("copy")) return;
                copyText = entry.Label;
                mode = Mode.Copy;
                until = DateTime.Now.AddSeconds(2.2);
                Wake();
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        static ClipEntry ReadClip()
        {
            IDataObject data = Clipboard.GetDataObject();
            if (data == null || data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return null;
            var allow = data.GetData("CanIncludeInClipboardHistory") as MemoryStream;
            if (allow != null && allow.Length >= 4 && allow.ReadByte() == 0) return null;

            if (Clipboard.ContainsFileDropList())
            {
                string[] files = Clipboard.GetFileDropList().Cast<string>().ToArray();
                if (files.Length == 0) return null;
                string first = Path.GetFileName(files[0].TrimEnd('\\'));
                if (first.Length == 0) first = files[0];
                return new ClipEntry { Files = files, Label = Typography.Safe(files.Length == 1 ? first : first + " + " + (files.Length - 1) + " more"),
                    Sub = files.Length == 1 ? "File" : files.Length + " files", Key = "f:" + string.Join("|", files) };
            }
            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (string.IsNullOrWhiteSpace(text) || text.Length > 1000000) return null;
                string line = text.Trim();
                if (line.Length > 120) line = line.Substring(0, 120);
                line = System.Text.RegularExpressions.Regex.Replace(line, @"\s+", " ");
                return new ClipEntry { Text = text, Label = Typography.Safe(line), Sub = "Text", Key = "t:" + text };
            }
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage() as Bitmap;
                if (img == null) return null;
                if ((long)img.Width * img.Height > ClipMaxPixels) { img.Dispose(); return null; }
                float s = 96f / Math.Max(img.Width, img.Height);
                var thumb = new Bitmap(img, Math.Max(1, (int)(img.Width * s)), Math.Max(1, (int)(img.Height * s)));
                return new ClipEntry { IsImage = true, Image = img, Thumb = thumb, Label = "Image", Sub = img.Width + " × " + img.Height, Key = ImageKey(img, thumb) };
            }
            return null;
        }

        // One copy can announce itself twice, so equal pictures share a key.
        static string ImageKey(Bitmap img, Bitmap thumb)
        {
            long h = 17;
            for (int y = 0; y < 12; y++)
                for (int x = 0; x < 12; x++)
                    h = unchecked(h * 31 + thumb.GetPixel(x * thumb.Width / 12, y * thumb.Height / 12).ToArgb());
            return "i:" + img.Width + "x" + img.Height + ":" + h;
        }

        void ClipAdd(ClipEntry entry)
        {
            int old = clips.FindIndex(c => c.Key == entry.Key);
            if (old >= 0)
            {
                entry.Pinned = clips[old].Pinned;
                if (entry.Files != null) { entry.Thumb = clips[old].Thumb; clips.RemoveAt(old); }
                else ClipRemove(old);
            }
            clips.Insert(0, entry);
            clipScroll = 0;
            ClipSortPins();
            while (clips.Count(c => c.IsImage && !c.Pinned) > ClipKeepImages) ClipRemove(clips.FindLastIndex(c => c.IsImage && !c.Pinned));
            while (clips.Count(c => !c.Pinned) > ClipKeep) ClipRemove(clips.FindLastIndex(c => !c.Pinned));
            if (entry.IsImage) ClipSpill(entry);
            if (entry.Files == null || entry.Thumb != null) return;
            // The file's icon comes from the shell on a worker: a slow disk must not stall the animation.
            var t = new System.Threading.Thread(delegate ()
            {
                Bitmap bmp = null;
                try { bmp = ShellIcons.LoadThumb(entry.Files[0], 96); if (ShellIcons.IsBlank(bmp)) bmp = ShellIcons.Load(entry.Files[0], 96); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { if (bmp == null) bmp = ShellIcons.Generic(Path.GetFileName(entry.Files[0]), 96); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { BeginInvoke((Action)delegate { entry.Thumb = bmp; Wake(); }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
            t.IsBackground = true;
            t.SetApartmentState(System.Threading.ApartmentState.STA);
            t.Start();
        }

        void ClipRemove(int i)
        {
            ClipEntry c = clips[i];
            clips.RemoveAt(i);
            Bitmap img = c.Image;
            c.Image = null;
            if (img != null) lock (img) img.Dispose();
            if (c.Thumb != null) c.Thumb.Dispose();
            if (c.ImagePath != null) try { File.Delete(c.ImagePath); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        static string ClipDir { get { return Path.Combine(Application.StartupPath, "scratch", "clip"); } }

        // Pictures left by an earlier run are deleted at startup and at exit.
        static void ClipSweep()
        {
            // Both the history pictures and the "Clipboard <time>.png" files made for drag-out: by startup or exit every drop
            // target has long finished reading them, and copied pictures shouldn't pile up on disk.
            foreach (string pattern in new[] { "hist-*.png", "Clipboard *.png" })
                try { if (Directory.Exists(ClipDir)) foreach (string f in Directory.GetFiles(ClipDir, pattern)) try { File.Delete(f); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Writes the full picture to disk on a worker, then drops it from memory. If the write fails it stays in memory.
        void ClipSpill(ClipEntry entry)
        {
            Bitmap img = entry.Image;
            string path = Path.Combine(ClipDir, "hist-" + Guid.NewGuid().ToString("N") + ".png");
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Directory.CreateDirectory(ClipDir);
                    lock (img) img.Save(path, ImageFormat.Png);
                    BeginInvoke((Action)delegate
                    {
                        if (entry.Image != img) { try { File.Delete(path); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } return; } // removed meanwhile
                        entry.ImagePath = path;
                        entry.Image = null;
                        lock (img) img.Dispose();
                    });
                }
                catch { try { File.Delete(path); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
            });
        }

        // A full-size copy of an image entry; the caller disposes it.
        static Bitmap ClipImage(ClipEntry c)
        {
            if (c.Image != null) lock (c.Image) return new Bitmap(c.Image);
            using (var file = new Bitmap(c.ImagePath)) return new Bitmap(file);
        }

        void ClipClear()
        {
            while (clips.Count > 0) ClipRemove(clips.Count - 1);
            clipPressed = null;
            clipScroll = 0;
            copyText = null;
            if (mode == Mode.Copy) mode = Mode.Idle;
        }

        // Puts a history item back on the clipboard (moved to the top), and confirms with the Copied pill.
        void CopyBack(ClipEntry c)
        {
            try
            {
                if (c.IsImage) { using (var img = ClipImage(c)) Clipboard.SetImage(img); }
                else if (c.Files != null)
                {
                    var list = new System.Collections.Specialized.StringCollection();
                    list.AddRange(c.Files.Where(f => File.Exists(f) || Directory.Exists(f)).ToArray());
                    if (list.Count == 0) { clips.Remove(c); return; }
                    Clipboard.SetFileDropList(list);
                }
                else Clipboard.SetText(c.Text, TextDataFormat.UnicodeText);
            }
            catch { return; }
            clips.Remove(c);
            clips.Insert(0, c);
            ClipSortPins();
            clipScroll = 0;
            if (!IslandCfg.CopyPopOn) return;
            copyText = c.Label;
            mode = Mode.Copy;
            until = DateTime.Now.AddSeconds(1.4);
        }

        // ---------- press / drag out ----------

        bool ClipMouseDown(MouseEventArgs e)
        {
            if (!clipTab) return false;
            foreach (ClipRect r in clipRects)
                if (r.Rect.Contains(e.Location)) { clipPressed = r.Item; clipPressAt = e.Location; return true; }
            return false;
        }

        bool ClipMouseMove(MouseEventArgs e)
        {
            ClipEntry c = clipPressed;
            if (c == null) return false;
            if (e.Button != MouseButtons.Left) { clipPressed = null; return false; }
            Size d = SystemInformation.DragSize;
            if (Math.Abs(e.X - clipPressAt.X) < d.Width && Math.Abs(e.Y - clipPressAt.Y) < d.Height) return true;
            clipPressed = null;
            draggingOut = true; // the island must not accept its own drag
            Bitmap full = null;
            try
            {
                var data = new DataObject();
                if (c.Text != null) data.SetData(DataFormats.UnicodeText, c.Text);
                else if (c.Files != null) data.SetData(DataFormats.FileDrop, c.Files.Where(f => File.Exists(f) || Directory.Exists(f)).ToArray());
                else
                {
                    full = ClipImage(c);
                    Directory.CreateDirectory(ClipDir);
                    // a separate file: the target may still be reading it, so it is left on disk
                    string png = Path.Combine(ClipDir, "Clipboard " + DateTime.Now.ToString("yyyy-MM-dd HHmmss-fff") + ".png");
                    full.Save(png, ImageFormat.Png);
                    data.SetData(DataFormats.Bitmap, full);
                    data.SetData(DataFormats.FileDrop, new[] { png });
                }
                DoDragDrop(data, DragDropEffects.Copy);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            finally { draggingOut = false; if (full != null) full.Dispose(); }
            Wake();
            return true;
        }

        bool ClipMouseUp(MouseEventArgs e)
        {
            ClipEntry c = clipPressed;
            clipPressed = null;
            if (c == null) return false;
            CopyBack(c);
            Wake();
            return true;
        }

        // ---------- drawing ----------

        void DrawClipboard(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            if (clips.Count == 0)
            {
                g.DrawStringAA(ClipOn ? "Nothing copied yet" : "Clipboard history is off", bodyFont, gray, new RectangleF(pill.Left, pill.Top + y, pill.Width, 28), center);
                return;
            }
            int rows = Math.Min(ClipMax, clips.Count);
            if (!listWheeling || !listIsClip) clipScroll = Math.Max(0, Math.Min(clipScroll, clips.Count - rows));
            var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            Point cur = PointToClient(Cursor.Position);
            float d = 28 * Ds;
            float used = 0, limit = ClipMax * ClipRowH;
            double pos = listWheeling && listIsClip ? clipShown.Value : Math.Max(0, Math.Min(clipShown.Value, clips.Count - rows));
            int first = (int)pos;
            var view = Rectangle.Ceiling(new RectangleF(pill.Left, pill.Top + y + 2, pill.Width, limit - 2));
            var clip = g.Save();
            g.SetClip(view, CombineMode.Intersect);
            if (first < clips.Count) used = -(float)Math.Round((pos - first) * ClipRowH);
            for (int i = first; i < clips.Count && used < limit - 0.5f; i++)
            {
                ClipEntry c = clips[i];
                float keep = 1 - c.Gone;
                int ra = (int)(alpha * keep);
                var r = new Rectangle((int)pill.Left + 10, (int)(pill.Top + y + 2 + used), (int)pill.Width - 20, ClipRowH - 4);
                used += keep * ClipRowH;
                var seen = Rectangle.Intersect(r, view);
                bool hot = !c.Removing && seen.Contains(cur);
                float xd = 16 * Ds;
                var x = new Rectangle((int)(r.Right - xd - 8), (int)(r.Top + (r.Height - xd) / 2f), (int)xd, (int)xd);
                if (hot && view.Contains(x)) hits.Add(new Hit { Rect = x, Click = () => c.Removing = true }); // hits win over the row, so it never copies or drags
                var pin = new Rectangle((int)(x.Left - xd - 6), x.Top, x.Width, x.Height);
                if (hot && ClipPinsOn && view.Contains(pin)) hits.Add(new Hit { Rect = pin, Click = () => ClipTogglePin(c) });
                if (!c.Removing && !seen.IsEmpty) clipRects.Add(new ClipRect { Rect = seen, Item = c });
                var state = g.Save();
                if (c.Removing) g.SetClip(new RectangleF(r.Left, r.Top, r.Width, Math.Max(0, keep * ClipRowH - 4)), CombineMode.Intersect);
                if (hot)
                    using (var path = Layered.RoundedRect(r, 10))
                    using (var fb = new SolidBrush(A(Color.FromArgb(34, 255, 255, 255), alpha)))
                        g.FillPath(fb, path);
                var box = new RectangleF(r.Left + 8, r.Top + (r.Height - d) / 2f, d, d);
                if (c.Thumb != null)
                {
                    float s = d / Math.Max(c.Thumb.Width, c.Thumb.Height), w = c.Thumb.Width * s, h = c.Thumb.Height * s;
                    var dest = new Rectangle((int)(box.X + (d - w) / 2f), (int)(box.Y + (d - h) / 2f), (int)w, (int)h);
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetColorMatrix(new ColorMatrix { Matrix33 = ra / 255f });
                        g.DrawImage(c.Thumb, dest, 0, 0, c.Thumb.Width, c.Thumb.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                else
                {
                    using (var path = Layered.RoundedRect(Rectangle.Round(box), (int)(7 * Ds)))
                    using (var fb = new SolidBrush(A(Color.FromArgb(40, 255, 255, 255), ra)))
                        g.FillPath(fb, path);
                    IslandSharp.Cc(g, c.Files != null ? "doc" : "textlines", box.X + d / 2f, box.Y + d / 2f, d / 36f, A(Color.White, ra));
                }
                float tx = box.Right + 10, tw = (hot ? (ClipPinsOn ? pin.Left : x.Left) - 6 : r.Right - (c.Pinned ? 28 : 10)) - tx;
                var face = c.IsImage ? bodyFont : Typography.FontFor(bodyFont, c.Label);
                using (var rw = new SolidBrush(A(((SolidBrush)white).Color, (int)(255 * keep))))
                using (var rg = new SolidBrush(A(((SolidBrush)gray).Color, (int)(255 * keep))))
                {
                    g.DrawStringAA(c.Label, face, rw, new RectangleF(tx, r.Top + 1, tw, r.Height / 2f), fmt);
                    g.DrawStringAA(c.Sub, nameFont, rg, new RectangleF(tx, r.Top + r.Height / 2f, tw, r.Height / 2f - 1), fmt);
                }
                if (hot)
                {
                    float m = xd * 0.32f;
                    using (var fb = new SolidBrush(A(Color.FromArgb(110, 110, 116), alpha))) g.FillEllipse(fb, x);
                    using (var pen = new Pen(A(Color.White, alpha), 1.4f))
                    {
                        g.DrawLine(pen, x.Left + m, x.Top + m, x.Right - m, x.Bottom - m);
                        g.DrawLine(pen, x.Right - m, x.Top + m, x.Left + m, x.Bottom - m);
                    }
                }
                if (ClipPinsOn && (hot || c.Pinned))
                {
                    var at = hot ? pin : x;
                    DrawPin(g, at.Left + at.Width / 2f, at.Top + at.Height / 2f, xd / 18f, A(c.Pinned ? Color.FromArgb(255, 159, 10) : Color.FromArgb(170, 255, 255, 255), ra));
                }
                g.Restore(state);
            }
            g.Restore(clip);
            float fy = pill.Top + y + 6 + Math.Min(used, limit), bh = 24 * Ds;
            g.DrawStringAA(clips.Count > rows ? clips.Count + " items  ·  scroll" : "Click to copy  ·  drag out", nameFont, gray,
                new RectangleF(pill.Left + 22, fy, pill.Width - 140 * Ds, bh), fmt);
            DrawBtn(g, pill, pill.Right - 14, fy + bh / 2f, 76 * Ds, "Clear all", alpha, ClipClearUnpinned);
        }
    }
}
