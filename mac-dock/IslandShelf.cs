// Island file shelf: drag files onto the island to hold them, then drag them out into any app. Only the original
// paths are referenced; drag-out offers Copy/Link (never Move), so originals are never moved or deleted.
// Setting (dock.txt): island-shelf. The shelf lives in memory and empties on restart.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        sealed class ShelfItem
        {
            public string Path, Name;
            public Bitmap Icon;
        }

        struct ShelfRect { public Rectangle Rect; public ShelfItem Item; } // Item null: the "drag all" handle

        const int ShelfCols = 5, ShelfRows = 2;
        readonly List<ShelfItem> shelf = new List<ShelfItem>();
        readonly List<ShelfRect> shelfRects = new List<ShelfRect>();
        bool shelfTab, dropOver, draggingOut, shelfPressed;
        double shelfScroll;              // rows; the drawn position follows it on a spring
        Spring shelfShown = new Spring(0);
        Point shelfPressAt;
        ShelfItem shelfPressItem;
        Spring aDrop = new Spring(0); // not readonly: Spring is a struct

        static bool ShelfOn { get { return SetCfg.GetBool("island-shelf", true); } }
        static int ShelfTileH { get { return (int)(66 * Ds); } }

        int ShelfShownRows { get { return Math.Max(1, Math.Min(ShelfRows, (shelf.Count + ShelfCols - 1) / ShelfCols)); } }
        int ShelfHeight() { return ShelfShownRows * ShelfTileH + (shelf.Count > 0 ? FooterH : 0) + 12 + DropActionsHeight(); }

        // ---------- drop in ----------

        void ShelfDragCheck(DragEventArgs e)
        {
            bool ok = Enabled && (ShelfOn || ImgCardsOn) && (!draggingOut || PlusCfg.On("drag-share")) && e.Data.GetDataPresent(DataFormats.FileDrop)
                && (e.AllowedEffect & (DragDropEffects.Copy | DragDropEffects.Link)) != 0;
            // The files are only referenced: report Copy (or Link) so the source never removes them.
            e.Effect = !ok ? DragDropEffects.None : (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.Link;
            if (ok == dropOver) { if (ok) { lastHover = DateTime.Now; DropActionsHover(e); } return; }
            if (ok) ImageDragStart(e);
            dropOver = ok;
            if (ok) { mode = Mode.Panel; shelfTab = true; clipTab = focusTab = false; lastHover = DateTime.Now; }
            Wake();
        }

        protected override void OnDragEnter(DragEventArgs e) { base.OnDragEnter(e); ShelfDragCheck(e); }
        protected override void OnDragOver(DragEventArgs e) { base.OnDragOver(e); ShelfDragCheck(e); }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            if (!dropOver) return;
            dropOver = false;
            Wake();
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            ShelfDragCheck(e);
            int tile = DropActionAt(e);
            dropOver = false;
            if (e.Effect == DragDropEffects.None) return;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (DropActionsRun(tile, files)) return; // dropped on an action tile
            if (files != null && ShelfOn) ShelfAdd(files);
            lastHover = DateTime.Now.AddSeconds(1.2); // show what landed before closing
            Wake();
        }

        void ShelfAdd(string[] files)
        {
            var added = new List<ShelfItem>();
            foreach (string f in files)
            {
                if (string.IsNullOrEmpty(f) || shelf.Exists(s => string.Equals(s.Path, f, StringComparison.OrdinalIgnoreCase))) continue;
                string trimmed = f.TrimEnd('\\'), name = trimmed.Substring(trimmed.LastIndexOf('\\') + 1); // never throws on odd paths
                var item = new ShelfItem { Path = f, Name = Typography.Safe(string.IsNullOrEmpty(name) ? f : name) };
                shelf.Add(item);
                added.Add(item);
            }
            if (added.Count == 0) return;
            shelfScroll = int.MaxValue; // newest row; clamped when drawn
            // Thumbnails come from the shell on a worker: a slow disk must not stall the animation.
            var t = new System.Threading.Thread(delegate ()
            {
                foreach (ShelfItem item in added)
                {
                    Bitmap bmp = null;
                    try { bmp = ShellIcons.LoadThumb(item.Path, 96); if (ShellIcons.IsBlank(bmp)) bmp = ShellIcons.Load(item.Path, 96); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    try { if (bmp == null) bmp = ShellIcons.Generic(item.Name, 96); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    ShelfItem it = item; Bitmap b = bmp;
                    try { BeginInvoke((Action)delegate { if (shelf.Contains(it)) { it.Icon = b; Wake(); } else if (b != null) b.Dispose(); }); }
                    catch { return; }
                }
            });
            t.IsBackground = true;
            t.SetApartmentState(System.Threading.ApartmentState.STA);
            t.Start();
        }

        void ShelfRemove(ShelfItem item)
        {
            if (shelf.Remove(item) && item.Icon != null) item.Icon.Dispose();
        }

        void ShelfClear()
        {
            while (shelf.Count > 0) ShelfRemove(shelf[shelf.Count - 1]);
        }

        // ---------- drag out ----------

        bool ShelfMouseDown(MouseEventArgs e)
        {
            if (!shelfTab) return false;
            foreach (ShelfRect r in shelfRects)
            {
                if (!r.Rect.Contains(e.Location)) continue;
                shelfPressed = true; shelfPressItem = r.Item; shelfPressAt = e.Location;
                return true;
            }
            return false;
        }

        bool ShelfMouseMove(MouseEventArgs e)
        {
            if (!shelfPressed) return false;
            Size d = SystemInformation.DragSize;
            if (e.Button != MouseButtons.Left) { shelfPressed = false; return false; }
            if (Math.Abs(e.X - shelfPressAt.X) < d.Width && Math.Abs(e.Y - shelfPressAt.Y) < d.Height) return true;
            shelfPressed = false;
            var paths = new List<string>();
            foreach (ShelfItem s in shelfPressItem != null ? new List<ShelfItem> { shelfPressItem } : shelf)
                if (File.Exists(s.Path) || Directory.Exists(s.Path)) paths.Add(s.Path);
                else if (shelfPressItem != null) { ShelfRemove(s); Wake(); return true; } // the original is gone
            if (paths.Count == 0) return true;
            draggingOut = true;
            try { DoDragDrop(new DataObject(DataFormats.FileDrop, paths.ToArray()), DragDropEffects.Copy | DragDropEffects.Link); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            finally { draggingOut = false; }
            Wake();
            return true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (editing) { ScrollEdit(-e.Delta / 120.0 * EditPitch * 0.6); StartFrames(); return; }
            if (StackWheel(-e.Delta)) return;
            if (mode != Mode.Panel || e.Delta == 0) return;
            ListGlide(e.Delta); // one row a notch, with the shared glide and stretch
        }

        // Moves the list by "rows" under touchpad gestures (positive: down the list).
        void ListWheel(double rows)
        {
            if (clipTab) clipScroll = Math.Max(0, Math.Min(Math.Max(0, clips.Count - Math.Min(ClipMax, clips.Count)), clipScroll + rows));
            else if (shelfTab) shelfScroll = Math.Max(0, Math.Min(Math.Max(0, (shelf.Count + ShelfCols - 1) / ShelfCols - ShelfRows), shelfScroll + rows));
            else return;
            dragDirty = true;
            Wake();
        }

        // The clipboard or shelf list under the wheel; the physics runs in pixels, the lists keep rows.
        KineticScroll listKin;
        bool listWheeling, listIsClip;
        double listRows; // what the glide last wrote: any other value was set from outside and wins

        double RowSize { get { return listIsClip ? ClipRowH : ShelfTileH; } }
        double ListMaxRows { get { return listIsClip ? Math.Max(0, clips.Count - Math.Min(ClipMax, clips.Count)) : Math.Max(0, (shelf.Count + ShelfCols - 1) / ShelfCols - ShelfRows); } }

        void ListGlide(int delta)
        {
            if (!clipTab && !shelfTab) return;
            bool clip = clipTab;
            if (listKin == null) listKin = new KineticScroll(() => ListMaxRows * RowSize, () => RowSize * 2.4); // stretch stays under one row
            double at = clip ? clipScroll : shelfScroll;
            if (!listWheeling || listIsClip != clip || at != listRows)
            {
                listIsClip = clip;
                listKin.Jump((clip ? clipShown.Value : shelfShown.Value) * RowSize);
                listRows = at;
            }
            if (ListMaxRows <= 0) return;
            listKin.Wheel(delta, RowSize / 108);
            listWheeling = true;
            dragDirty = true;
            Wake();
        }

        // One frame of a wheel glide on the given list. False when the wheel isn't moving it.
        bool StepWheel(bool clip, ref double to, ref Spring shown, double dt)
        {
            if (!listWheeling || listIsClip != clip) return false;
            if (to != listRows) { listWheeling = false; return false; }
            listWheeling = listKin.Step(dt);
            double rows = listKin.Value / RowSize;
            shown.Snap(rows);
            to = listRows = listWheeling ? Math.Max(0, Math.Min(ListMaxRows, rows)) : rows;
            return true;
        }

        // True while the drawn list is still on its way.
        static bool StepList(ref Spring shown, double to, double dt)
        {
            if (shown.IsSettled(to, 0.004)) { shown.Snap(to); return false; }
            shown.Step(to, 20, 1.0, dt);
            return true;
        }

        // ---------- drawing ----------

        bool StepShelf(double dt)
        {
            double to = dropOver ? 1 : 0;
            bool busy = shelfTab && (StepWheel(false, ref shelfScroll, ref shelfShown, dt) || StepList(ref shelfShown, shelfScroll, dt));
            if (aDrop.IsSettled(to, 0.004)) { aDrop.Snap(to); return busy; }
            aDrop.Step(to, 22, 1.0, dt);
            return true;
        }

        void DrawShelf(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            var name = new StringFormat(center) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            float gridH = ShelfShownRows * ShelfTileH;
            var area = new RectangleF(pill.Left + 12, pill.Top + y + 4, pill.Width - 24, gridH);
            int rows = (shelf.Count + ShelfCols - 1) / ShelfCols;
            if (!listWheeling || listIsClip) shelfScroll = Math.Max(0, Math.Min(shelfScroll, rows - ShelfRows));
            Point cur = PointToClient(Cursor.Position);

            if (shelf.Count == 0)
                g.DrawStringAA(dropOver ? "Drop to add" : "Drag files here", bodyFont, dropOver ? white : gray, area, center);

            float tw = area.Width / ShelfCols, icon = 36 * Ds;
            double pos = listWheeling && !listIsClip ? shelfShown.Value : Math.Max(0, Math.Min(shelfShown.Value, rows - ShelfRows));
            int first = (int)pos, shift = (int)Math.Round((pos - first) * ShelfTileH);
            var view = Rectangle.Ceiling(area);
            var clip = g.Save();
            g.SetClip(area, CombineMode.Intersect);
            for (int i = first * ShelfCols; i < shelf.Count && i < (first + ShelfRows + 1) * ShelfCols; i++)
            {
                ShelfItem item = shelf[i];
                int cell = i - first * ShelfCols;
                var r = new Rectangle((int)(area.Left + (cell % ShelfCols) * tw), (int)(area.Top + (cell / ShelfCols) * ShelfTileH) - shift, (int)tw, ShelfTileH);
                var seen = Rectangle.Intersect(r, view);
                if (seen.IsEmpty) continue;
                bool hot = !dropOver && seen.Contains(cur);
                if (hot)
                {
                    using (var path = Layered.RoundedRect(Rectangle.Inflate(r, -2, -2), 12))
                    using (var fb = new SolidBrush(A(Color.FromArgb(34, 255, 255, 255), alpha)))
                        g.FillPath(fb, path);
                    // Remove button; its hit comes before the tile so a press on it never starts a drag.
                    float d = 16 * Ds;
                    var x = new Rectangle((int)(r.Right - d - 4), r.Top + 3, (int)d, (int)d);
                    if (view.Contains(x)) hits.Add(new Hit { Rect = x, Click = () => ShelfRemove(item) });
                }
                Bitmap bmp = item.Icon;
                if (bmp != null)
                {
                    float s = icon / Math.Max(bmp.Width, bmp.Height), w = bmp.Width * s, h = bmp.Height * s;
                    var dest = new Rectangle((int)(r.Left + (r.Width - w) / 2f), (int)(r.Top + 6 * Ds + (icon - h) / 2f), (int)w, (int)h);
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetColorMatrix(new ColorMatrix { Matrix33 = alpha / 255f });
                        g.DrawImage(bmp, dest, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                g.DrawStringAA(item.Name, Typography.FontFor(nameFont, item.Name), white, new RectangleF(r.Left + 4, r.Top + 8 * Ds + icon, r.Width - 8, 18 * Ds), name);
                if (hot)
                {
                    float d = 16 * Ds, bx = r.Right - d - 4, by = r.Top + 3, m = d * 0.32f;
                    using (var fb = new SolidBrush(A(Color.FromArgb(110, 110, 116), alpha))) g.FillEllipse(fb, bx, by, d, d);
                    using (var pen = new Pen(A(Color.White, alpha), 1.4f))
                    {
                        g.DrawLine(pen, bx + m, by + m, bx + d - m, by + d - m);
                        g.DrawLine(pen, bx + d - m, by + m, bx + m, by + d - m);
                    }
                }
                shelfRects.Add(new ShelfRect { Rect = seen, Item = item });
            }
            g.Restore(clip);

            double drop = Math.Max(0, Math.Min(1, aDrop.Value));
            if (drop > 0.01)
                using (var path = Layered.RoundedRect(Rectangle.Round(area), 16))
                using (var fb = new SolidBrush(A(Color.FromArgb((int)(40 * drop), 10, 132, 255), alpha)))
                using (var pen = new Pen(A(Color.FromArgb((int)(255 * drop), 10, 132, 255), alpha), 2f) { DashStyle = DashStyle.Dash })
                {
                    g.FillPath(fb, path);
                    g.DrawPath(pen, path);
                }

            DrawDropActions(g, pill, pill.Top + y + ShelfHeight() - DropActionsHeight() - 4, white, alpha);
            if (shelf.Count == 0) return;
            float fy = pill.Top + y + 8 + gridH, bh = 24 * Ds;
            string count = shelf.Count == 1 ? "1 file" : shelf.Count + " files";
            if (rows > ShelfRows) count += "  ·  scroll";
            g.DrawStringAA(count, nameFont, gray, new RectangleF(pill.Left + 22, fy, 150 * Ds, bh), new StringFormat(center) { Alignment = StringAlignment.Near });
            float right = pill.Right - 14;
            var clear = new RectangleF(right - 76 * Ds, fy, 76 * Ds, bh);
            DrawBtn(g, pill, right, fy + bh / 2f, clear.Width, "Clear all", alpha, ShelfClear);
            if (ShareSheet.On)
                DrawBtn(g, pill, (shelf.Count > 1 ? clear.Left - 16 - 76 * Ds : clear.Left - 8), fy + bh / 2f, 62 * Ds, "Share", alpha, () => ShareFiles(shelf.ConvertAll(i => i.Path).ToArray()));
            if (shelf.Count > 1)
            {
                var all = new Rectangle((int)(clear.Left - 8 - 76 * Ds), (int)fy, (int)(76 * Ds), (int)bh);
                using (var path = Layered.RoundedRect(all, all.Height / 2))
                using (var pen = new Pen(A(Color.FromArgb(90, 255, 255, 255), alpha), 1f))
                    g.DrawPath(pen, path);
                g.DrawStringAA("Drag all", nameFont, white, all, center);
                shelfRects.Add(new ShelfRect { Rect = all, Item = null });
            }
        }

        // Idle pill: how many files are being held.
        void DrawShelfCount(Graphics g, RectangleF pill, Brush white)
        {
            var center = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawStringAA(shelf.Count > 99 ? "99" : shelf.Count.ToString(), nameFont, white, pill, center);
        }
    }
}
