// The Edit Controls sheet: search, category sidebar, What's New, Suggestions, every control by category, and the
// footer with Reset to Default and Done. Static parts and the scrolling content are cached; a scroll frame is two blits.
// The sheet is a real app window (MacWindow), like Notes: dock tile, previews, screenshots, stays on focus loss.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace MacDock
{
    sealed class CcSheetWindow : MacWindow
    {
        public const string Target = ShellIcons.AppsFolderPrefix + "macdock:editcontrols";
        static readonly Color Dark_ = Color.FromArgb(30, 30, 32); // the controls are drawn white: dark in both themes
        public Surface Frame;

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        public CcSheetWindow() : base(Target)
        {
            Text = "Edit Controls";
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Dark_;
        }

        public static Bitmap AppIcon(int size)
        {
            var b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float m = size * 0.08f, w = size - 2 * m;
                using (GraphicsPath p = Layered.RoundedRect(new RectangleF(m, m, w, w), w * 0.23f))
                using (var fill = new LinearGradientBrush(new RectangleF(0, 0, size, size), Color.FromArgb(110, 112, 120), Color.FromArgb(52, 54, 60), LinearGradientMode.Vertical)) g.FillPath(fill, p);
                for (int i = 0; i < 2; i++) // two switches
                {
                    float y = m + w * (0.22f + i * 0.34f), h = w * 0.22f;
                    using (GraphicsPath p = Layered.RoundedRect(new RectangleF(m + w * 0.18f, y, w * 0.64f, h), h / 2))
                    using (var track = new SolidBrush(i == 0 ? Color.FromArgb(10, 132, 255) : Color.FromArgb(150, 255, 255, 255))) g.FillPath(track, p);
                    g.FillEllipse(Brushes.White, m + w * (i == 0 ? 0.60f : 0.18f), y, h, h);
                }
            }
            return b;
        }

        void DarkCaption() { try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); DarkCaption(); }
        protected override void Reskin() { BackColor = Dark_; if (IsHandleCreated) BeginInvoke((Action)DarkCaption); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Frame != null) Frame.Blit(e.Graphics, e.ClipRectangle); // GDI copy: DrawImage misses 120 Hz refreshes
        }
    }

    sealed partial class Surface
    {
        public void Blit(Graphics g, Rectangle r)
        {
            IntPtr dc = g.GetHdc();
            try { BitBlt(dc, r.X, r.Y, r.Width, r.Height, memDc, r.X, r.Y, 0x00CC0020); } finally { g.ReleaseHdc(dc); }
        }
    }

    sealed partial class CcEditSession
    {
        // Logical metrics measured from the macOS reference.
        const int SheetW = 734, SheetH = 835, SheetGap = 38, SideW = 245, CaptionH = 32, FooterH = 66;
        static readonly Color Blue = Color.FromArgb(10, 132, 255);
        static readonly string[] Categories = { "All Controls", "Accessibility", "Battery", "Clock", "Connectivity", "Desktop & Dock", "Display & Brightness", "Focus", "Hearing", "Lock Screen", "Now Playing", "Screenshot", "Sounds", "Utilities" };

        sealed class SheetItem { public RectangleF Rect; public CcInfo Info; }

        CcSheetWindow sheet;
        Rectangle sheetRect;
        Surface sheetBase, sheetContent, sheetFrame; // sidebar and footer; scrolling controls; the last two put together
        readonly List<SheetItem> items = new List<SheetItem>(); // in content coordinates
        string category = "All Controls", query = "";
        bool searchFocus, caretOn, sheetWanted = true;
        int caretAt;
        double sheetP;                         // 0..1, keeps the session alive while the window animates away
        float scroll;                          // may be past an end while stretched
        SmoothScroll smooth;
        int contentH;
        SheetItem sheetPressed;
        RectangleF searchRect, doneRect, resetRect, viewRect;
        bool sheetDirty = true;

        public bool SheetShown { get { return sheetWanted; } }

        void CreateSheet(int gridLeft)
        {
            float fit = Math.Min(1f, (floor - barBottom - Px(16)) / (float)Px(SheetH));
            int w = Px(SheetW), h = (int)(Px(SheetH) * fit);
            // The sheet never reaches the tiles: with too little room the gap narrows to 16, then the sheet does.
            int tileLeft = gridLeft + Px(Pad), tileRight = tileLeft + Px(CcLayout.Width), edge = screen.Left + Px(8), minW = Px(SideW + 340);
            int right = gridLeft - Px(SheetGap);
            if (right - w < edge) right = Math.Min(tileLeft - Px(16), edge + w);
            w = Math.Min(w, Math.Max(minW, right - edge));
            int x = right - w;
            if (x < edge) // Control Center is near the left edge: the sheet goes on its other side
            {
                x = tileRight + Px(16);
                w = Math.Max(minW, Math.Min(Px(SheetW), screen.Right - Px(8) - x));
            }
            sheetRect = new Rectangle(x, barBottom + Px(8) + Px(CaptionH), w, h - Px(CaptionH)); // the client area, under the title bar
        }

        void ShowSheet()
        {
            sheet = new CcSheetWindow();
            sheet.ClientSize = sheetRect.Size;
            Point client = sheet.PointToScreen(Point.Empty); // creates the handle
            sheet.Location = new Point(sheetRect.X - (client.X - sheet.Left), sheetRect.Y - (client.Y - sheet.Top) + Px(CaptionH));
            searchRect = new RectangleF(Px(20), Px(20), Px(205), Px(28));
            doneRect = new RectangleF(sheetRect.Width - Px(80), sheetRect.Height - Px(48), Px(60), Px(28));
            resetRect = new RectangleF(doneRect.Left - Px(132), doneRect.Top, Px(120), Px(28));
            viewRect = new RectangleF(Px(SideW + 1), Px(1), sheetRect.Width - Px(SideW + 2), sheetRect.Height - Px(FooterH));
            sheetBase = new Surface(sheetRect.Width, sheetRect.Height);
            sheetFrame = new Surface(sheetRect.Width, sheetRect.Height);
            sheet.Frame = sheetFrame;
            sheet.MouseDown += SheetDown;
            sheet.MouseMove += (o, e) => PointerMove();
            sheet.MouseUp += SheetUp;
            smooth = new SmoothScroll(sheet, () => scroll, v => scroll = v, () => contentH - viewRect.Height, () => viewRect.Height, () => { ComposeView(sheetFrame); sheet.Invalidate(Rectangle.Round(viewRect)); });
            sheet.MouseWheel += (o, e) => { if (!closing) smooth.Wheel(e.Delta, s * 0.75f); };
            sheet.FormClosed += (o, e) => { FreeSheet(); if (!disposed && !closing) CcEditor.Dismiss(null); };
            sheet.KeyPress += SheetKey;
            sheet.Deactivate += (o, e) => { if (searchFocus) { searchFocus = false; RenderSheetBase(); } };
            RenderSheetContent();
            RenderSheetBase();
            if (Motion.Reduced) sheetP = 1;
            PresentSheet();
            sheet.Show();
            WinUtil.Focus(sheet.Handle); // opened from the menu bar: bring it to the front, like the other apps
        }

        void DisposeSheet()
        {
            if (sheet == null || sheet.IsDisposed) FreeSheet();
            else if (!sheet.Visible) { sheet.Dispose(); FreeSheet(); }
            else sheet.Close(); // plays the window's own close animation, then FormClosed frees the layers
        }

        void FreeSheet()
        {
            if (sheet != null) sheet.Frame = null;
            if (sheetBase != null) { sheetBase.Dispose(); sheetBase = null; }
            if (sheetContent != null) { sheetContent.Dispose(); sheetContent = null; }
            if (sheetFrame != null) { sheetFrame.Dispose(); sheetFrame = null; }
        }

        public void ToggleSheet()
        {
            sheetWanted = !sheetWanted;
            if (sheetWanted) { sheet.Show(); sheet.WindowState = FormWindowState.Normal; sheet.Activate(); }
            else sheet.Hide();
            sheetDirty = true;
            Wake();
        }

        // ---------- content ----------

        List<CcInfo> Matches(IEnumerable<CcInfo> from)
        {
            return from.Where(i => query.Length == 0 || i.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || i.Category.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        void RenderSheetContent()
        {
            items.Clear();
            int width = (int)viewRect.Width, left = Px(17), usable = width - left * 2;
            var heads = new List<KeyValuePair<float, string>>();
            var lines = new List<float>();
            RectangleF news = RectangleF.Empty;
            float y = Px(20);
            bool all = category == "All Controls";
            if (all && query.Length == 0) { news = new RectangleF(left, y, usable, Px(166)); y = news.Bottom + Px(16); }

            var sections = new List<KeyValuePair<string, List<CcInfo>>>();
            if (all && query.Length == 0) sections.Add(new KeyValuePair<string, List<CcInfo>>("Suggestions", CcLayout.Suggestions.Select(CcLayout.Info).ToList()));
            foreach (string c in Categories.Skip(1))
            {
                if (!all && c != category && query.Length == 0) continue;
                List<CcInfo> found = Matches(CcLayout.All.Where(i => i.Category == c));
                if (found.Count > 0) sections.Add(new KeyValuePair<string, List<CcInfo>>(c, found));
            }
            foreach (var section in sections)
            {
                heads.Add(new KeyValuePair<float, string>(y, section.Key));
                y += Px(36);
                float x = left, rowH = 0;
                foreach (CcInfo info in section.Value)
                {
                    Size cells = info.Sizes[0];
                    if (info.Id == "display" || info.Id == "sound") cells = new Size(4, 1);
                    float w = cells.Width * Px(CcLayout.Unit + CcLayout.Gap) - Px(CcLayout.Gap), h = cells.Height * Px(CcLayout.Unit + CcLayout.Gap) - Px(CcLayout.Gap);
                    float cell = Math.Max(w, Px(74));
                    if (x + cell > left + usable + 1) { x = left; y += rowH + Px(14); rowH = 0; }
                    items.Add(new SheetItem { Info = info, Rect = new RectangleF(x + (cell - w) / 2, y, w, h) });
                    rowH = Math.Max(rowH, h + Px(40));
                    x += cell + Px(CcLayout.Gap);
                }
                y += rowH + Px(8);
                lines.Add(y);
                y += Px(16);
            }
            contentH = Math.Max((int)y, (int)viewRect.Height);

            if (sheetContent != null) sheetContent.Dispose();
            sheetContent = new Surface(width, contentH);
            using (Graphics g = sheetContent.Begin())
            {
                CcPaint.Prepare(g);
                using (var white = new SolidBrush(Color.White))
                using (var gray = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
                using (var line = new Pen(Color.FromArgb(34, 255, 255, 255)))
                using (var left_ = Typography.Format())
                using (var centre = CcPaint.Centered(true))
                {
                    if (!news.IsEmpty) DrawNews(g, news);
                    foreach (var head in heads) g.DrawStringAA(head.Value, Typography.Heading(), gray, new RectangleF(left, head.Key, usable, Px(22)), left_);
                    foreach (float at in lines.Take(Math.Max(0, lines.Count - 1))) g.DrawLine(line, left, at, left + usable, at);
                    foreach (SheetItem item in items)
                    {
                        float rad = CcPaint.Radius(item.Rect, s);
                        CcPaint.Fill(g, item.Rect, rad, Color.FromArgb(34, 255, 255, 255));
                        if (GlassRim.On) GlassRim.Draw(g, item.Rect, rad, s, true);
                        CcPaint.Content(g, item.Info, item.Rect, s);
                        float cw = Math.Max(item.Rect.Width, Px(74)) + Px(8);
                        g.DrawStringAA(item.Info.Name, Typography.Caption(), white, new RectangleF(item.Rect.X + item.Rect.Width / 2 - cw / 2, item.Rect.Bottom + Px(4), cw, Px(34)), centre);
                    }
                    if (sections.Count == 0) g.DrawStringAA("No Results", Typography.Title(), gray, new RectangleF(0, 0, width, viewRect.Height), centre);
                }
            }
            scroll = Math.Max(0, Math.Min(scroll, contentH - viewRect.Height));
        }

        void DrawNews(Graphics g, RectangleF r)
        {
            CcPaint.Fill(g, r, Px(12), Color.FromArgb(26, 255, 255, 255));
            using (var white = new SolidBrush(Color.White))
            using (var soft = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
            {
                bool roomy = r.Width >= Px(440); // a narrowed sheet has no room for the picture
                var text = new RectangleF(r.X + Px(26), r.Y + Px(24), roomy ? Px(190) : r.Width - Px(52), r.Height - Px(30));
                g.DrawStringAA("What’s New", Typography.Heading(), white, text.X, text.Y);
                g.DrawStringAA("Resize and rearrange controls to suit you: drag a tile to move it, or drag its corner to resize it. Controls can also go in the menu bar.", Typography.Caption(), soft,
                    new RectangleF(text.X, text.Y + Px(24), text.Width, text.Height - Px(24)), StringFormat.GenericTypographic);
            }
            if (r.Width < Px(440)) return;
            // A small picture of a desktop with Control Center at its right edge.
            var art = new RectangleF(r.Right - Px(226), r.Y + Px(18), Px(200), Px(130));
            using (var path = Layered.RoundedRect(art, Px(6)))
            using (var sky = new LinearGradientBrush(art, Color.FromArgb(108, 160, 214), Color.FromArgb(150, 100, 170), LinearGradientMode.Vertical))
                g.FillPath(sky, path);
            Color mini = Color.FromArgb(110, 255, 255, 255);
            float x = art.Right - Px(52), y = art.Y + Px(12), u = Px(10);
            CcPaint.Fill(g, new RectangleF(x, y, u * 2, u), u / 2, mini);
            CcPaint.Fill(g, new RectangleF(x + u * 2 + Px(3), y, u * 2, u * 2 + Px(3)), Px(5), mini);
            CcPaint.Fill(g, new RectangleF(x, y + u + Px(3), u * 2, u), u / 2, mini);
            for (int i = 0; i < 4; i++) CcPaint.Fill(g, new RectangleF(x + i * (u + Px(1)), y + (u + Px(3)) * 2, u, u), u / 2, mini);
            for (int i = 0; i < 2; i++) CcPaint.Fill(g, new RectangleF(x, y + (u + Px(3)) * (3 + i), u * 4 + Px(3), u), u / 2, mini);
            CcPaint.Fill(g, new RectangleF(art.X + art.Width / 2 - Px(34), art.Bottom - Px(14), Px(68), Px(8)), Px(4), mini);
        }

        // ---------- frame, sidebar and footer ----------

        RectangleF SideRect(int i)
        {
            int pitch = Math.Min(Px(46), (sheetRect.Height - Px(70)) / Categories.Length); // all rows fit a short screen
            return new RectangleF(Px(20), Px(60) + i * pitch, Px(205), pitch - Px(4));
        }

        static string CategoryGlyph(string c)
        {
            switch (c)
            {
                case "Battery": return "battery.full";
                case "Accessibility": return "accessibility";
                case "Clock": return "timer";
                case "Hearing": return "hearing";
                case "Utilities": return "calculator";
                case "Connectivity": return "wifi";
                case "Desktop & Dock": return "stage";
                case "Display & Brightness": return "sunmin";
                case "Focus": return "moon";
                case "Lock Screen": return "lock";
                case "Now Playing": return "play";
                case "Screenshot": return "shot";
                case "Sounds": return "speakerwave";
                default: return "grid";
            }
        }

        static Color CategoryColor(string c)
        {
            switch (c)
            {
                case "Battery": return Color.FromArgb(48, 176, 80);
                case "Accessibility": case "Hearing": case "Connectivity": case "Display & Brightness": return Blue;
                case "Focus": return Color.FromArgb(94, 92, 230);
                case "Now Playing": case "Sounds": return Color.FromArgb(230, 50, 80);
                default: return Color.FromArgb(44, 44, 48);
            }
        }

        void RenderSheetBase()
        {
            if (sheetBase == null || disposed || sheet.IsDisposed) return;
            var all = new Rectangle(0, 0, sheetRect.Width, sheetRect.Height);
            using (Graphics g = sheetBase.Begin())
            {
                CcPaint.Prepare(g);
                using (var line = new Pen(Color.FromArgb(34, 255, 255, 255)))
                {
                    g.DrawLine(line, Px(SideW), Px(1), Px(SideW), all.Height - Px(1));
                    g.DrawLine(line, Px(SideW + 17), all.Height - Px(FooterH), all.Width - Px(17), all.Height - Px(FooterH));
                }
                using (var white = new SolidBrush(Color.White))
                using (var gray = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
                using (var left = Typography.Format())
                using (var centre = CcPaint.Centered(false))
                {
                    // Search field; a blue ring while focused.
                    CcPaint.Fill(g, searchRect, searchRect.Height / 2, Color.FromArgb(38, 255, 255, 255));
                    if (searchFocus)
                        using (var path = Layered.RoundedRect(searchRect, searchRect.Height / 2))
                        using (var ring = new Pen(Color.FromArgb(200, Blue), 3f * s)) g.DrawPath(ring, path);
                    using (var pen = new Pen(Color.FromArgb(170, 255, 255, 255), 1.5f * s))
                    {
                        g.DrawEllipse(pen, searchRect.X + Px(10), searchRect.Y + Px(8), Px(9), Px(9));
                        g.DrawLine(pen, searchRect.X + Px(18), searchRect.Y + Px(16), searchRect.X + Px(22), searchRect.Y + Px(20));
                    }
                    var text = new RectangleF(searchRect.X + Px(30), searchRect.Y, searchRect.Width - Px(40), searchRect.Height);
                    string shown = Typography.Safe(query);
                    g.DrawStringAA(query.Length == 0 ? "Search Controls" : shown, Typography.Body(), query.Length == 0 ? gray : white, text, left);
                    if (searchFocus && caretOn)
                    {
                        float cx = text.X + (query.Length == 0 ? 0 : Math.Min(text.Width, g.MeasureString(shown, Typography.Body(), 4000, left).Width));
                        using (var pen = new Pen(Color.White, 1.5f * s)) g.DrawLine(pen, cx, text.Y + Px(6), cx, text.Bottom - Px(6));
                    }

                    for (int i = 0; i < Categories.Length; i++)
                    {
                        RectangleF r = SideRect(i);
                        if (r.Bottom > all.Height - Px(6)) break;
                        if (Categories[i] == category && query.Length == 0) CcPaint.Fill(g, r, Px(10), Color.FromArgb(36, 255, 255, 255));
                        var ic = new RectangleF(r.X + Px(10), r.Y + (r.Height - Px(26)) / 2, Px(26), Px(26));
                        if (i > 0) CcPaint.Fill(g, ic, Px(7), CategoryColor(Categories[i]));
                        CcGlyphs.Draw(g, CategoryGlyph(Categories[i]), ic.X + ic.Width / 2, ic.Y + ic.Height / 2, (i > 0 ? 0.7f : 0.95f) * s, Color.White);
                        g.DrawStringAA(Categories[i], Typography.Body(), white, new RectangleF(r.X + Px(50), r.Y, r.Width - Px(54), r.Height), left);
                    }

                    float fy = all.Height - Px(FooterH) + Px(4);
                    using (var wrap = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
                        g.DrawStringAA("Drag a control to place it in Control Center or Menu Bar…", Typography.Caption(), white,
                            new RectangleF(Px(SideW + 18), fy, resetRect.Left - Px(SideW + 28), Px(FooterH - 8)), wrap);
                    CcPaint.Fill(g, resetRect, resetRect.Height / 2, Color.FromArgb(40, 255, 255, 255));
                    g.DrawStringAA("Reset to Default", Typography.Caption(), white, resetRect, centre);
                    CcPaint.Fill(g, doneRect, doneRect.Height / 2, Blue);
                    g.DrawStringAA("Done", Typography.Heading(), white, doneRect, centre);
                }
            }
            sheetDirty = true;
            Wake();
        }

        void PresentSheet()
        {
            if (sheet == null || sheet.IsDisposed || sheetFrame == null || !sheetDirty) return;
            ComposeSheet(sheetFrame);
            sheetDirty = false;
            sheet.Invalidate();
        }

        void ComposeSheet(Surface target)
        {
            using (Graphics g = target.Begin())
            {
                g.Clear(sheet.BackColor);
                sheetBase.BlendOnto(target, g, 0, 0, 255);
            }
            ComposeView(target);
        }

        // A scroll frame redraws only the controls' area: the sidebar and footer are already there.
        void ComposeView(Surface target)
        {
            Rectangle view = Rectangle.Round(viewRect);
            view.Height = Math.Min(view.Height, sheetRect.Height - Px(FooterH) - view.Y); // stop above the footer's line
            using (Graphics g = Graphics.FromImage(target.Bitmap))
            {
                using (var back = new SolidBrush(sheet.BackColor)) g.FillRectangle(back, view);
                g.Flush(FlushIntention.Sync);
                int off = (int)Math.Round(scroll);
                target.BlendScaled(sheetContent, new Rectangle(view.X, view.Y - off, sheetContent.Width, sheetContent.Height), view, 255);
                double max = contentH - viewRect.Height;
                if (max > 1)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float h = (float)Math.Max(Px(30), viewRect.Height * viewRect.Height / contentH);
                    float y = viewRect.Y + Px(14) + (float)(Math.Max(0, Math.Min(1, scroll / max)) * (viewRect.Height - h - Px(22)));
                    CcPaint.Fill(g, new RectangleF(sheetRect.Width - Px(9), y, Px(5), h), Px(3), Color.FromArgb(120, 255, 255, 255));
                }
            }
        }

        bool StepSheet(double dt)
        {
            double goal = sheetWanted && !closing ? 1 : 0;
            bool showing = Advance(ref sheetP, goal, dt);
            if (sheetDirty) PresentSheet();
            return showing;
        }

        // ---------- input ----------

        void Refilter()
        {
            scroll = 0;
            RenderSheetContent();
            RenderSheetBase();
        }

        void SheetDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || landing || closing) return;
            bool focus = searchRect.Contains(e.Location);
            if (focus != searchFocus) { searchFocus = focus; caretOn = focus; caretAt = Environment.TickCount; RenderSheetBase(); }
            if (focus) return;
            if (viewRect.Contains(e.Location))
            {
                var at = new PointF(e.X - viewRect.X, e.Y - viewRect.Y + scroll);
                sheetPressed = items.FirstOrDefault(i => i.Rect.Contains(at));
                pressAt = Cursor.Position;
                if (sheetPressed != null) sheet.Capture = true;
            }
        }

        // A pressed sheet control that has moved far enough becomes a drag.
        bool SheetPress(Point p)
        {
            if (sheetPressed == null || !Moved(p)) return false;
            SheetItem item = sheetPressed; sheetPressed = null;
            Size cells = item.Info.Sizes[0];
            int step = Px(CcLayout.Unit + CcLayout.Gap), gap = Px(CcLayout.Gap);
            Point at = sheet.PointToClient(pressAt);
            float inX = at.X - viewRect.X - item.Rect.X, inY = at.Y - viewRect.Y + scroll - item.Rect.Y;
            grab = new PointF(inX / item.Rect.Width * (cells.Width * step - gap), inY / item.Rect.Height * (cells.Height * step - gap));
            dragTile = null; fromGrid = false;
            StartDrag(item.Info, cells, p);
            return true;
        }

        void SheetUp(object sender, MouseEventArgs e)
        {
            sheet.Capture = false;
            if (closing) return;
            if (dragging) { if (!landing) Drop(Cursor.Position); return; }
            if (e.Button != MouseButtons.Left) return;
            if (sheetPressed != null)
            {
                // A plain click adds the control to Control Center (or bounces it if it is already there).
                CcInfo info = sheetPressed.Info; sheetPressed = null;
                Tile have = tiles.FirstOrDefault(t => !t.Removing && t.Item.Id == info.Id);
                if (have == null)
                {
                    tiles.Add(new Tile { Item = new CcItem(info.Id, info.Sizes[0].Width, info.Sizes[0].Height), Pop = new Spring(0.4) });
                    if (info.Id == "shot") ScreenCapture.TileShot = true;
                    if (info.Id == "rec") ScreenCapture.TileRec = true;
                    Arrange(false); Save();
                }
                else have.Pop = new Spring(0.92); // already there: a brief dip points it out
                Redraw();
                return;
            }
            if (doneRect.Contains(e.Location))
            {
                TopBar bar = TopBar.CcHost;
                CcEditor.Dismiss(bar == null ? null : (Action)(() => { if (!bar.IsDisposed) bar.TogglePanel("control"); }));
                return;
            }
            if (resetRect.Contains(e.Location))
            {
                CcLayout.Reset();
                foreach (Tile t in tiles) if (t.Sprite != null) t.Sprite.Dispose();
                tiles.Clear();
                foreach (CcItem item in CcLayout.Load()) tiles.Add(new Tile { Item = item, Pop = new Spring(0.85) });
                hot = null;
                Arrange(true);
                Redraw();
                TopBar bar = TopBar.CcHost; if (bar != null && !bar.IsDisposed) bar.CcRefresh();
                return;
            }
            for (int i = 0; i < Categories.Length; i++)
                if (SideRect(i).Contains(e.Location)) { category = Categories[i]; query = ""; Refilter(); return; }
        }

        void SheetKey(object sender, KeyPressEventArgs e)
        {
            char c = e.KeyChar;
            if (c == (char)27) return; // Esc is handled by the poll
            e.Handled = true;
            if (!searchFocus) { if (char.IsControl(c)) return; searchFocus = true; }
            if (c == '\b') { if (query.Length > 0) query = query.Substring(0, query.Length - 1); }
            else if (!char.IsControl(c) && query.Length < 24) query += c;
            else return;
            caretOn = true; caretAt = Environment.TickCount;
            Refilter();
        }

        // Esc first clears the search; false when there was nothing to clear.
        bool EscapeSearch()
        {
            if (!sheetWanted || query.Length == 0) return false;
            query = "";
            Refilter();
            return true;
        }

        void BlinkCaret()
        {
            if (!searchFocus || !sheetWanted || unchecked(Environment.TickCount - caretAt) < 530) return;
            caretAt = Environment.TickCount;
            caretOn = !caretOn;
            RenderSheetBase();
        }
    }
}
