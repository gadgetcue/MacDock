// macOS versions of the smaller Windows pop-ups: print, open with, the copy progress, a tooltip, and the sheet look of
// MacDock's own little dialogs.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // A macOS sheet has no title bar: rounded, with its own buttons.
    static class MacLook
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr h, string app, string ids);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        public static void Sheet(Form f, bool drag)
        {
            f.FormBorderStyle = FormBorderStyle.None;
            f.HandleCreated += (o, e) => { try { int round = 2; DwmSetWindowAttribute(f.Handle, 33, ref round, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
            if (drag) f.MouseDown += (o, e) => { if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(f.Handle, 0xA1, (IntPtr)2, IntPtr.Zero); } };
        }

        // Drawn entirely here: a flat WinForms button still shows a square default-button border.
        public static void Pill(Button b, bool primary)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.Cursor = Cursors.Hand;
            bool hot = false;
            b.MouseEnter += (o, e) => { hot = true; b.Invalidate(); };
            b.MouseLeave += (o, e) => { hot = false; b.Invalidate(); };
            b.Paint += (o, e) =>
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(b.Parent != null ? b.Parent.BackColor : SetUi.Content);
                Color fill = primary ? SetUi.Accent : SetUi.PillFill;
                if (hot && b.Enabled) fill = ControlPaint.Light(fill, 0.15f);
                if (!b.Enabled) fill = Color.FromArgb(110, fill);
                using (var p = SetUi.Round(new RectangleF(0.5f, 0.5f, b.Width - 1.5f, b.Height - 1.5f), b.Height / 2f - 1))
                using (var br = new SolidBrush(fill)) g.FillPath(br, p);
                Color ink = primary ? Color.White : SetUi.Text;
                using (var br = new SolidBrush(b.Enabled ? ink : Color.FromArgb(150, 150, 156)))
                using (var f = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                {
                    Typography.Prepare(g);
                    g.DrawStringAA(b.Text, b.Font, br, b.ClientRectangle, f);
                }
            };
        }
    }

    // A short list to pick from (printers, apps), with Cancel and a blue button.
    sealed class MacListPanel : MacPanelBase
    {
        const int Wide = 340, Tall = 380, RowH = 30, Rows = 7;
        const int CancelId = 1, OkId = 2, OtherId = 3, LessId = 4, MoreId = 5, RowId = 100;

        readonly string heading, action, other;
        readonly List<string> items;
        readonly bool copies;
        int chosen;
        float top; // pixels scrolled
        SmoothScroll smooth;

        public int Chosen { get { return chosen; } }
        public int Copies = 1;
        public bool Other;
        public bool Accepted;

        public MacListPanel(IWin32Window owner, string heading, List<string> items, int chosen, string action, string other, bool copies)
            : base(owner, Wide, Tall, heading)
        {
            this.heading = heading; this.items = items; this.action = action; this.other = other; this.copies = copies;
            this.chosen = items.Count == 0 ? -1 : Math.Max(0, chosen);
            top = Math.Max(0, Math.Min(items.Count - Rows, this.chosen - Rows / 2)) * RowH;
        }

        static RectangleF List { get { return new RectangleF(16, 48, Wide - 32, Rows * RowH + 8); } }
        RectangleF Row(int item) { return new RectangleF(20, 52 + item * RowH - top, Wide - 40, RowH); }
        static RectangleF Less { get { return new RectangleF(Wide - 108, 284, 28, 28); } }
        static RectangleF More { get { return new RectangleF(Wide - 44, 284, 28, 28); } }
        static RectangleF OtherBox { get { return new RectangleF(16, 284, 100, 28); } }
        static RectangleF Cancel { get { return new RectangleF(16, Tall - 46, 150, 32); } }
        static RectangleF Ok { get { return new RectangleF(Wide - 166, Tall - 46, 150, 32); } }

        protected override int At(PointF p)
        {
            if (Cancel.Contains(p)) return CancelId;
            if (Ok.Contains(p)) return OkId;
            if (other != null && OtherBox.Contains(p)) return OtherId;
            if (copies && Less.Contains(p)) return LessId;
            if (copies && More.Contains(p)) return MoreId;
            if (List.Contains(p)) for (int i = 0; i < items.Count; i++) if (Row(i).Contains(p)) return RowId + i;
            return 0;
        }

        protected override void PaintContent(Graphics g)
        {
            Say(g, heading, Typography.Text(10.5f, Weight.Semibold), Ink, new RectangleF(16, 14, Wide - 32, 22));
            Fill(g, List, 10, Wash(14));
            Font body = Typography.Text(9.5f);
            var state = g.Save();
            g.SetClip(List, System.Drawing.Drawing2D.CombineMode.Intersect);
            for (int i = Math.Max(0, (int)(top / RowH) - 1); i < items.Count && Row(i).Top < List.Bottom; i++)
            {
                RectangleF r = Row(i);
                bool on = i == chosen;
                if (on) Fill(g, r, 7, Blue); else if (hover == RowId + i) Fill(g, r, 7, Wash(20));
                Say(g, items[i], body, on ? Color.White : Ink, new RectangleF(r.X + 10, r.Y, r.Width - 20, r.Height), StringAlignment.Near);
            }
            g.Restore(state);
            if (items.Count == 0) Say(g, "Nothing found", body, Soft, List);
            if (other != null) Push(g, OtherBox, other, OtherId, false);
            if (copies)
            {
                Say(g, "Copies", body, Ink, new RectangleF(16, 284, 100, 28), StringAlignment.Near);
                Push(g, Less, "−", LessId, false);
                Say(g, Copies.ToString(), body, Ink, new RectangleF(Less.Right, 284, More.X - Less.Right, 28));
                Push(g, More, "+", MoreId, false);
            }
            Push(g, Cancel, "Cancel", CancelId, false);
            Push(g, Ok, action, OkId, true, chosen >= 0);
        }

        void Accept() { if (chosen < 0) return; Accepted = true; Leave0(true); }

        protected override void Pressed(int id, PointF p, MouseEventArgs e)
        {
            if (id < RowId) return;
            chosen = id - RowId;
            if (e.Clicks == 2) Accept();
        }

        protected override void Clicked(int id)
        {
            if (id == CancelId) Leave0(false);
            else if (id == OkId) Accept();
            else if (id == OtherId) { Other = true; Leave0(true); }
            else if (id == LessId) Copies = Math.Max(1, Copies - 1);
            else if (id == MoreId) Copies = Math.Min(99, Copies + 1);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            (smooth ?? (smooth = new SmoothScroll(this, () => top, v => top = v, () => (items.Count - Rows) * RowH, () => Rows * RowH, Redraw))).Wheel(e.Delta, RowH / 108f);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (Leaving) return true;
            if (key == Keys.Escape) { Leave0(false); return true; }
            if (key == Keys.Enter) { Accept(); return true; }
            if ((key == Keys.Up || key == Keys.Down) && items.Count > 0)
            {
                chosen = Math.Max(0, Math.Min(items.Count - 1, chosen + (key == Keys.Up ? -1 : 1)));
                top = Math.Max((chosen - Rows + 1) * RowH, Math.Min(top, chosen * RowH));
                Redraw();
                return true;
            }
            return base.ProcessCmdKey(ref msg, key);
        }

        // The print sheet: printer and copies. True when the document should be printed.
        public static bool Print(Form owner, PrintDocument doc)
        {
            List<string> printers = PrinterSettings.InstalledPrinters.Cast<string>().ToList();
            using (var p = new MacListPanel(owner, "Print", printers, printers.IndexOf(doc.PrinterSettings.PrinterName), "Print", null, true))
            {
                p.ShowDialog(owner);
                if (!p.Accepted) return false;
                doc.PrinterSettings.PrinterName = printers[p.Chosen];
                doc.PrinterSettings.Copies = (short)p.Copies;
                return true;
            }
        }
    }

    // "Open With": the apps Windows offers for the file's type, in a macOS list.
    static class MacOpenWith
    {
        [ComImport, Guid("F04061AC-1659-4A3F-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAssocHandler
        {
            [PreserveSig] int GetName(out IntPtr path);
            [PreserveSig] int GetUIName(out IntPtr name);
            [PreserveSig] int GetIconLocation(out IntPtr path, out int index);
            [PreserveSig] int IsRecommended();
            [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);
            [PreserveSig] int Invoke(System.Runtime.InteropServices.ComTypes.IDataObject data);
        }

        [ComImport, Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnumAssocHandlers { [PreserveSig] int Next(int count, out IAssocHandler handler, out int fetched); }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHAssocEnumHandlers(string extension, int filter, out IEnumAssocHandlers handlers);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object item);

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr bind, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        }

        // STA thread.
        public static void Show(string path)
        {
            var names = new List<string>();
            var apps = new List<IAssocHandler>();
            IEnumAssocHandlers all;
            if (SHAssocEnumHandlers(Path.GetExtension(path), 0, out all) == 0)
            {
                IAssocHandler h;
                int got;
                while (all.Next(1, out h, out got) == 0 && got == 1)
                {
                    IntPtr name;
                    if (h.GetUIName(out name) != 0) continue;
                    names.Add(Marshal.PtrToStringUni(name));
                    Marshal.FreeCoTaskMem(name);
                    apps.Add(h);
                }
            }
            using (var p = new MacListPanel(null, "Open With", names, 0, "Open", "Other...", false))
            {
                p.ShowDialog();
                if (p.Other)
                {
                    using (var d = new MacOpenDialog { Title = "Choose an app", Filter = "Apps|*.exe", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
                        if (d.ShowDialog() == DialogResult.OK) System.Diagnostics.Process.Start(d.FileName, "\"" + path + "\"");
                    return;
                }
                if (!p.Accepted) return;
                Guid itemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), dataHandler = new Guid("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"), dataId = new Guid("0000010E-0000-0000-C000-000000000046");
                object item, data;
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref itemId, out item));
                Marshal.ThrowExceptionForHR(((IShellItem)item).BindToHandler(IntPtr.Zero, ref dataHandler, ref dataId, out data));
                Marshal.ThrowExceptionForHR(apps[p.Chosen].Invoke((System.Runtime.InteropServices.ComTypes.IDataObject)data));
            }
        }
    }

    // Shown while a long copy or move runs. "Hide" only closes the sheet; the work goes on.
    sealed class MacProgress : MacPanelBase
    {
        readonly string text;
        readonly ManualResetEvent done;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 30 };
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        public MacProgress(string text, ManualResetEvent done) : base(null, 320, 130, text)
        {
            this.text = text; this.done = done;
            tick.Tick += (o, e) => { if (done.WaitOne(0)) Leave0(true); else Redraw(); };
            tick.Start();
        }

        static RectangleF Hide0 { get { return new RectangleF(110, 84, 100, 30); } }
        protected override int At(PointF p) { return Hide0.Contains(p) ? 1 : 0; }
        protected override void Clicked(int id) { Leave0(false); }

        protected override void PaintContent(Graphics g)
        {
            Say(g, text, Typography.Text(10f, Weight.Semibold), Ink, new RectangleF(16, 18, 288, 22));
            var track = new RectangleF(24, 58, 272, 6);
            Fill(g, track, 3, Wash(34));
            float at = (float)(clock.Elapsed.TotalSeconds % 1.4 / 1.4);
            float left = track.X - 90 + (track.Width + 90) * at, from = Math.Max(track.X, left), to = Math.Min(track.Right, left + 90);
            if (to - from > 6) Fill(g, new RectangleF(from, track.Y, to - from, track.Height), 3, Blue);
            Push(g, Hide0, "Hide", 1, false);
        }

        protected override void Dispose(bool disposing) { if (disposing) tick.Dispose(); base.Dispose(disposing); }
    }

    // A small macOS tooltip: never takes the focus.
    sealed class MacTip : Form
    {
        readonly System.Windows.Forms.Timer delay = new System.Windows.Forms.Timer { Interval = 350 };
        Surface surface;
        string text;
        Point at;

        public MacTip()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true; AutoScaleMode = AutoScaleMode.None;
            delay.Tick += (o, e) => { delay.Stop(); Present(); };
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x20; return cp; } // layered, tool, no activate, click-through
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // null hides it.
        public void Say(string words, Point screen)
        {
            delay.Stop();
            if (Visible) Hide();
            if (string.IsNullOrEmpty(words)) return;
            text = Typography.Safe(words); at = screen;
            delay.Start();
        }

        void Present()
        {
            float s = Dpi.Of(Screen.FromPoint(at));
            Font f = Typography.FontFor(Typography.Text(9f), text);
            SizeF size;
            using (var probe = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(probe)) { probe.SetResolution(96, 96); Typography.Prepare(g); size = g.MeasureString(text, f, 360); }
            int w = (int)Math.Ceiling((size.Width + 18) * s), h = (int)Math.Ceiling((size.Height + 10) * s);
            Rectangle wa = Screen.FromPoint(at).WorkingArea;
            Bounds = new Rectangle(Math.Max(wa.Left + 4, Math.Min(wa.Right - w - 4, at.X - w / 2)), at.Y, w, h);
            if (surface != null) surface.Dispose();
            surface = new Surface(w, h);
            surface.Bitmap.SetResolution(96, 96);
            using (Graphics g = surface.Begin())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                using (GraphicsPath p = Layered.RoundedRect(new RectangleF(0.5f, 0.5f, w - 1.5f, h - 1.5f), 8 * s))
                using (var back = new SolidBrush(Theme.Light ? Color.FromArgb(245, 246, 246, 249) : Color.FromArgb(240, 44, 45, 50)))
                using (var edge = new Pen(Color.FromArgb(40, Theme.Light ? Color.Black : Color.White)))
                { g.FillPath(back, p); g.DrawPath(edge, p); }
                g.ScaleTransform(s, s);
                using (var ink = new SolidBrush(Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(242, 242, 246)))
                    g.DrawStringAA(text, f, ink, new RectangleF(9, 5, size.Width + 2, size.Height + 2));
            }
            Show();
            surface.Present(Handle, Left, Top);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { delay.Dispose(); if (surface != null) surface.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
