using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // "What's New in MacDock", as the macOS sheet shows it: a rounded window with traffic lights over a blurred picture of
    // what lies behind it, icon, title, one column of features that scrolls between the fixed header and footer, the
    // support QR card and Continue. Shown once after an update (OnboardingForm.ShowIfFirstRun) and re-openable from
    // Settings > About. It reads settings (theme) but writes none.
    sealed class WhatsNewForm : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        // A scroll frame is only GDI copies of two ready pictures: redrawing text and symbols misses 120 Hz refreshes.
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int sx, int sy, int rop);
        [DllImport("msimg32.dll")] static extern bool AlphaBlend(IntPtr to, int x, int y, int w, int h, IntPtr from, int sx, int sy, int sw, int sh, int blend);

        static WhatsNewForm open;

        // Rewrite for each release, headline features first: icon (see Symbol), tint, title, one short line.
        static readonly string[][] Items =
        {
            new[] { "airplayaudio", "FF9F0A", "File Share", "Faster, with list, grid and stack views." },
            new[] { "photo", "30D158", "Wallpapers", "60 time-of-day sets and 258 aerial clips." },
            new[] { "moon-line", "7D7AFF", "StandBy", "A wallpaper style and a lock transition." },
            new[] { "widgets-line", "32ADE6", "Timers", "One timer for the Island and widgets." },
            new[] { "switches", "0A84FF", "Hover and press", "A soft light that follows the pointer." },
            new[] { "launch", "BF5AF2", "Launchpad", "All Apps, Hidden, and a smoother grow." },
            new[] { "textlines", "E8A200", "Uninstall", "Mac-style alerts for every app type." },
            new[] { "touch", "8E8E93", "Now Playing", "Pick your music app; Play opens it." },
        };

        const int BaseW = 600, BaseH = 626, RowH = 58, ListTop = 190, ListH = 6 * RowH + 22;

        public static bool Under(Point screen) { return open != null && !open.IsDisposed && open.Visible && open.Bounds.Contains(screen); }

        public static void Open()
        {
            if (open != null && !open.IsDisposed) { open.Activate(); return; }
            open = new WhatsNewForm(0f, Size.Empty);
            open.Show();
        }

        // Debug hook: MacDock.exe --whatsnew-shot <scale> <workAreaWidthPx> <workAreaHeightPx> <scrollRows> <out.png>
        // scrollRows: how many rows the list is scrolled.
        public static int Shot(string[] a)
        {
            try
            {
                using (var f = new WhatsNewForm(float.Parse(a[0], CultureInfo.InvariantCulture), new Size(int.Parse(a[1]), int.Parse(a[2]))))
                {
                    f.CreateControl();
                    int rows = int.Parse(a[3]);
                    f.offset = f.target = Math.Max(0, Math.Min(MaxScroll, rows * RowH));
                    using (var bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height))
                    {
                        using (var g = Graphics.FromImage(bmp)) f.Render(g);
                        bmp.Save(a[4], System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                return 0;
            }
            catch (Exception ex) { Program.Log(ex); return 1; }
        }

        readonly float u; // pixels per design unit: the monitor's scale, smaller when the screen is short
        Bitmap logo, backdrop;
        double offset, target; // scroll position of the list, in design units
        static double MaxScroll { get { return Items.Length * RowH - ListH; } }
        VsyncDriver driver;
        readonly FrameClock clock = new FrameClock();
        Picture still, rows; // everything that stays still, and all rows of the list; redrawn when the hover or the list changes
        Rectangle button, close, thumb;
        int hot; // 0 none, 1 button, 3 close
        bool pressed;
        int dragY = -1; double dragFrom; // a scrollbar drag

        WhatsNewForm(float forceScale, Size forceArea)
        {
            SetUi.Apply(SetUi.WantDark());
            Text = "What's New in MacDock";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = SetUi.Content;
            DoubleBuffered = true;
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            if (forceScale > 0) wa = new Rectangle(Point.Empty, forceArea);
            float s = forceScale > 0 ? forceScale : Dpi.Of(wa);
            u = Math.Min(s, Math.Min((wa.Height - 12 * s) / BaseH, (wa.Width - 12 * s) / BaseW));
            ClientSize = new Size(I(BaseW), I(BaseH));
            Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + Math.Max(0, (wa.Height - Height) / 2));
            if (forceScale <= 0) backdrop = Behind(new Rectangle(Location, Size));
            try { Icon = DockForm.LogoIcon(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { logo = DockForm.Logo(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            KeyPreview = true;
            KeyDown += (a, e) =>
            {
                if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Enter) Close();
                else if (e.KeyCode == Keys.Down) ScrollTo(target + RowH);
                else if (e.KeyCode == Keys.Up) ScrollTo(target - RowH);
                else if (e.KeyCode == Keys.PageDown || e.KeyCode == Keys.Space) ScrollTo(target + 5 * RowH);
                else if (e.KeyCode == Keys.PageUp) ScrollTo(target - 5 * RowH);
                else if (e.KeyCode == Keys.Home) ScrollTo(0);
                else if (e.KeyCode == Keys.End) ScrollTo(MaxScroll);
            };
            FormClosed += (a, e) =>
            {
                if (logo != null) logo.Dispose();
                if (backdrop != null) backdrop.Dispose();
                DropChrome();
                if (driver != null) driver.Dispose();
                logo = backdrop = null;
                driver = null;
                open = null;
            };
        }

        // The blurred picture of the screen under the window, taken once before it shows.
        static Bitmap Behind(Rectangle r)
        {
            try
            {
                using (var shot = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
                    return GlassPanel.BlurBitmap(shot, 32);
                }
            }
            catch (Exception ex) { Program.Log(ex); return null; } // the plain tint is used
        }

        int I(float v) { return (int)Math.Round(v * u); }
        Rectangle ListArea { get { return new Rectangle(0, I(ListTop), ClientSize.Width, I(ListH)); } }

        // Eases the list towards a position, one step per screen refresh.
        void ScrollTo(double to)
        {
            wheeling = false;
            target = Math.Max(0, Math.Min(MaxScroll, to));
            if (Motion.Reduced || driver == null) { offset = target; Invalidate(ListArea); return; }
            if (!driver.Active) { clock.Reset(); driver.Wake(); }
        }

        KineticScroll kin; bool wheeling;

        void Step()
        {
            if (driver == null) return;
            double dt = driver.Frame(clock.Next());
            if (wheeling)
            {
                wheeling = kin.Step(dt);
                offset = kin.Value; target = Math.Max(0, Math.Min(MaxScroll, offset));
                if (!wheeling) { offset = target; driver.Sleep(); }
                Invalidate(ListArea);
                Update();
                return;
            }
            offset += (target - offset) * (1 - Math.Exp(-dt * 18)); // settles in about a quarter of a second
            if (Math.Abs(target - offset) * u < 0.5) { offset = target; driver.Sleep(); }
            Invalidate(ListArea);
            Update();
        }

        void Redraw() { DropChrome(); Invalidate(); }

        void DropChrome()
        {
            if (still != null) still.Dispose();
            if (rows != null) rows.Dispose();
            still = rows = null;
        }

        // A bitmap kept as a memory DC for GDI copies (alpha is kept, premultiplied, for AlphaBlend).
        sealed class Picture : IDisposable
        {
            public readonly IntPtr Dc;
            readonly IntPtr bitmap, old;
            public Picture(int width, int height, float dpiX, float dpiY, Action<Graphics> draw)
            {
                using (var b = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    b.SetResolution(dpiX, dpiY);
                    using (var g = Graphics.FromImage(b)) draw(g);
                    bitmap = b.GetHbitmap(Color.FromArgb(0));
                }
                Dc = CreateCompatibleDC(IntPtr.Zero);
                old = SelectObject(Dc, bitmap);
            }
            public void Dispose() { SelectObject(Dc, old); DeleteObject(bitmap); DeleteDC(Dc); }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { } // the still layer covers every pixel

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (driver == null) driver = new VsyncDriver(this, Step);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // rounded corners and shadow
        }

        // The title area drags the window, except on the close button.
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x84 && (int)m.Result == 1) // WM_NCHITTEST, HTCLIENT
            {
                long l = m.LParam.ToInt64();
                Point p = PointToClient(new Point(unchecked((short)l), unchecked((short)(l >> 16))));
                if (p.Y < I(52) && !close.Contains(p)) m.Result = (IntPtr)2; // HTCAPTION
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (Motion.Reduced || driver == null) ScrollTo(target - e.Delta / 120.0 * RowH);
            else if (MaxScroll > 0 && e.Delta != 0)
            {
                // a wheel notch is one row; the shared glide and stretch
                if (kin == null) kin = new KineticScroll(() => MaxScroll, () => ListH);
                if (!wheeling) kin.Jump(offset);
                kin.Wheel(e.Delta, RowH / 108.0);
                wheeling = true;
                if (!driver.Active) { clock.Reset(); driver.Wake(); }
            }
            base.OnMouseWheel(e);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && button.Contains(e.Location)) { pressed = true; Redraw(); }
            if (e.Button == MouseButtons.Left && e.X >= ClientSize.Width - I(24) && ListArea.Contains(e.Location))
            {
                if (e.Y >= thumb.Top && e.Y < thumb.Bottom) { dragY = e.Y; dragFrom = offset; }
                else ScrollTo(target + (e.Y < thumb.Top ? -5 : 5) * RowH);
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragY >= 0)
            {
                double free = I(ListH) - thumb.Height;
                if (free > 0) { offset = target = Math.Max(0, Math.Min(MaxScroll, dragFrom + (e.Y - dragY) * MaxScroll / free)); Invalidate(ListArea); }
            }
            int h = button.Contains(e.Location) ? 1 : close.Contains(e.Location) ? 3 : 0;
            if (h != hot) { hot = h; Redraw(); } // buttons keep the arrow pointer, as on macOS
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { if (hot != 0) { hot = 0; Redraw(); } base.OnMouseLeave(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (dragY >= 0) dragY = -1;
                else if (button.Contains(e.Location) || close.Contains(e.Location)) Close();
                if (pressed) { pressed = false; if (!IsDisposed) Redraw(); }
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e) { Render(e.Graphics, e.ClipRectangle); }


        static Color Hex(string s) { return Color.FromArgb(unchecked((int)0xFF000000) | int.Parse(s, NumberStyles.HexNumber)); }

        void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var gp = SetUi.Round(r, radius * u))
            using (var b = new SolidBrush(c)) g.FillPath(b, gp);
        }

        // The still layer, then the rows on top of it: a scroll frame only repaints the list.
        void Render(Graphics g) { Render(g, new Rectangle(Point.Empty, ClientSize)); }

        void Render(Graphics g, Rectangle clip)
        {
            if (still == null) still = new Picture(ClientSize.Width, ClientSize.Height, g.DpiX, g.DpiY, Still);
            if (rows == null) rows = new Picture(ClientSize.Width, I(Items.Length * RowH), g.DpiX, g.DpiY, Rows);
            Rectangle area = ListArea;
            int shift = I((float)offset), gap = Math.Max(0, -shift); // stretched past the top: the rows sit lower
            if (gap > 0) { shift = 0; area = new Rectangle(area.X, area.Y + gap, area.Width, area.Height - gap); }
            IntPtr dc = g.GetHdc();
            try
            {
                BitBlt(dc, clip.X, clip.Y, clip.Width, clip.Height, still.Dc, clip.X, clip.Y, 0xCC0020);
                // the visible slice of the rows; soft edges (thin strips) where more rows wait above or below
                const int Strips = 7;
                int h = Math.Max(1, I(3)), height = Math.Min(area.Height, I(Items.Length * RowH) - shift);
                int topFade = shift > 0 ? Strips * h : 0, bottomFade = offset < MaxScroll - 0.5 ? Strips * h : 0;
                Blend(dc, area.Top + topFade, shift + topFade, height - topFade - bottomFade, 255);
                for (int i = 0; i < Strips; i++)
                {
                    int alpha = (int)(255 * (i + 0.5f) / Strips);
                    if (topFade > 0) Blend(dc, area.Top + i * h, shift + i * h, h, alpha);
                    if (bottomFade > 0) Blend(dc, area.Top + height - (i + 1) * h, shift + height - (i + 1) * h, h, alpha);
                }
            }
            finally { g.ReleaseHdc(dc); }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float view = ListH * u, length = view * ListH / (Items.Length * RowH);
            float top = ListTop * u + (float)((view - length) * Math.Max(0, Math.Min(MaxScroll, offset)) / MaxScroll);
            var bar = new RectangleF(ClientSize.Width - 14 * u, top, 5 * u, length);
            thumb = Rectangle.Round(bar);
            Fill(g, bar, 2.5f, SetUi.Track);
        }

        void Blend(IntPtr dc, int y, int sourceY, int height, int alpha)
        {
            if (height > 0) AlphaBlend(dc, 0, y, ClientSize.Width, height, rows.Dc, 0, sourceY, ClientSize.Width, height, 0x01000000 | (alpha << 16));
        }

        // Text as macOS draws it: grey-scale smoothing (no coloured fringes), laid out by its own widths.
        static void Say(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment across = StringAlignment.Near, bool wrap = false)
        {
            using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = across, LineAlignment = wrap ? StringAlignment.Near : StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            using (var b = new SolidBrush(c))
            {
                if (!wrap) format.FormatFlags |= StringFormatFlags.NoWrap;
                g.DrawStringAA(s, f, b, r, format);
            }
        }

        // Every row of the list on a clear background.
        void Rows(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            float pt = 72f / g.DpiY * u;
            Font head = Typography.Text(15f * pt, Weight.Semibold), body = Typography.Text(13.5f * pt);
            for (int i = 0; i < Items.Length; i++)
            {
                int y = I(i * RowH);
                string[] it = Items[i];
                Symbol(g, it[0], 80 * u, y + I(RowH) / 2f, 1.22f * u, Hex(it[1]));
                Say(g, it[2], head, SetUi.Text, new RectangleF(I(112), y + I(8), I(468), I(21)));
                Say(g, it[3], body, SetUi.Dim, new RectangleF(I(112), y + I(29), I(468), I(21)));
            }
        }

        void Still(Graphics g)
        {
            bool dark = SetUi.Dark;
            int W = ClientSize.Width, H = ClientSize.Height;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            if (backdrop != null) g.DrawImage(backdrop, 0, 0, W, H);
            else
                using (var b = new LinearGradientBrush(new Rectangle(0, 0, W, H), Color.FromArgb(38, 52, 110), Color.FromArgb(110, 66, 100), 55f)) g.FillRectangle(b, 0, 0, W, H);
            using (var b = new SolidBrush(dark ? Color.FromArgb(205, 30, 30, 36) : Color.FromArgb(218, 246, 246, 249))) g.FillRectangle(b, 0, 0, W, H);

            float pt = 72f / g.DpiY * u;
            Font title = Typography.Text(29f * pt, Weight.Semibold), head = Typography.Text(15f * pt, Weight.Semibold),
                 body = Typography.Text(13.5f * pt), small = Typography.Text(13f * pt),
                 bf = Typography.Text(14f * pt, Weight.Medium), cardHead = Typography.Text(17f * pt, Weight.Semibold);

            // traffic lights: only close works, as in a macOS sheet
            Color off = dark ? Color.FromArgb(90, 90, 94) : Color.FromArgb(205, 205, 210);
            for (int i = 0; i < 3; i++)
                using (var b = new SolidBrush(i == 0 ? Color.FromArgb(255, 95, 87) : off)) g.FillEllipse(b, I(20 + i * 22), I(20), I(13), I(13));
            close = new Rectangle(I(16), I(16), I(21), I(21));
            if (hot == 3)
                using (var pen = new Pen(Color.FromArgb(120, 20, 16), 1.5f * u))
                {
                    g.DrawLine(pen, 23.5f * u, 23.5f * u, 29.5f * u, 29.5f * u);
                    g.DrawLine(pen, 29.5f * u, 23.5f * u, 23.5f * u, 29.5f * u);
                }

            if (logo != null) g.DrawImage(logo, (W - I(72)) / 2, I(32), I(72), I(72));
            Say(g, "What\u2019s New in MacDock", title, SetUi.Text, new RectangleF(0, I(112), W, I(42)), StringAlignment.Center);
            Say(g, "Version " + Application.ProductVersion, small, SetUi.Dim, new RectangleF(0, I(155), W, I(20)), StringAlignment.Center);

            // Continue: the macOS default push button (accent gradient, soft shadow, thin top light; darker while pressed)
            button = new Rectangle(I(180), I(BaseH - 52), I(240), I(34));
            for (int i = 3; i >= 1; i--)
                Fill(g, new RectangleF(button.X - i * 0.5f * u, button.Y + i * u, button.Width + i * u, button.Height), 9 + i * 0.5f, Color.FromArgb(16, 0, 0, 0));
            bool down = pressed && hot == 1;
            Color high = down ? Color.FromArgb(0, 102, 214) : Color.FromArgb(38, 142, 255), low = down ? Color.FromArgb(0, 90, 196) : Color.FromArgb(0, 116, 245);
            var face = new RectangleF(button.X, button.Y, button.Width, button.Height);
            using (var gp = SetUi.Round(face, 9 * u))
            using (var b = new LinearGradientBrush(new RectangleF(face.X, face.Y - 1, face.Width, face.Height + 2), high, low, LinearGradientMode.Vertical))
                g.FillPath(b, gp);
            using (var gp = SetUi.Round(new RectangleF(face.X + 0.5f, face.Y + 0.5f, face.Width - 1, face.Height - 1), 9 * u))
            using (var edge = new LinearGradientBrush(new RectangleF(face.X, face.Y - 1, face.Width, face.Height + 2), Color.FromArgb(down ? 20 : 80, 255, 255, 255), Color.FromArgb(8, 255, 255, 255), LinearGradientMode.Vertical))
            using (var pen = new Pen(edge, 1f))
                g.DrawPath(pen, gp);
            Say(g, "Continue", bf, Color.White, face, StringAlignment.Center);
        }
        // A tinted symbol about 24 units wide: line drawings in the manner of SF Symbols, else a CcGlyphs glyph.
        static void Symbol(Graphics g, string name, float cx, float cy, float k, Color c)
        {
            if (name != "widgets-line" && name != "pill" && name != "switches" && name != "photo" && name != "moon-line"
                && name != "touch" && name != "calendar" && name != "launch" && name != "reminders" && name != "siri")
            {
                CcGlyphs.Draw(g, name, cx, cy, k, c);
                return;
            }
            GraphicsState state = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(k, k);
            using (var b = new SolidBrush(c))
            using (var p = new Pen(c, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                Action<float, float, float, float, float> box = (x, y, w, h, r) => { using (var gp = SetUi.Round(new RectangleF(x, y, w, h), r)) g.DrawPath(p, gp); };
                if (name == "widgets-line") { box(-8.5f, -8.5f, 7.5f, 7.5f, 2); box(1, -8.5f, 7.5f, 7.5f, 2); box(-8.5f, 1, 17, 7.5f, 2); }
                else if (name == "pill") { box(-9, -4.5f, 18, 9, 4.4f); g.FillEllipse(b, -6.4f, -1.7f, 3.4f, 3.4f); }
                else if (name == "switches")
                {
                    box(-9, -8.5f, 18, 7.2f, 3.5f); box(-9, 1.3f, 18, 7.2f, 3.5f);
                    g.FillEllipse(b, 3.6f, -6.8f, 3.8f, 3.8f); g.FillEllipse(b, -7.4f, 3, 3.8f, 3.8f);
                }
                else if (name == "photo")
                {
                    box(-9, -7.5f, 18, 15, 3);
                    g.DrawEllipse(p, -5.2f, -4.2f, 3.4f, 3.4f);
                    g.DrawLines(p, new[] { new PointF(-7, 6), new PointF(-2, 1), new PointF(1.5f, 4.5f), new PointF(4, 2), new PointF(8, 6) });
                }
                else if (name == "moon-line") // a crescent: the large circle minus the bite at the upper right
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddBezier(7.5f, 2.5f, 6, 6.2f, 2.6f, 8.5f, -0.5f, 8.5f);
                        gp.AddBezier(-0.5f, 8.5f, -5.2f, 8.5f, -8.5f, 4.7f, -8.5f, 0.3f);
                        gp.AddBezier(-8.5f, 0.3f, -8.5f, -3.4f, -6, -6.6f, -2.5f, -7.5f);
                        gp.AddBezier(-2.5f, -7.5f, -4.5f, -1.2f, 1.4f, 4.6f, 7.5f, 2.5f);
                        gp.CloseFigure();
                        g.DrawPath(p, gp);
                    }
                else if (name == "touch") // touchpad with three fingertips
                {
                    box(-10, -7.5f, 20, 15, 3.5f);
                    for (int i = -1; i <= 1; i++) g.FillEllipse(b, i * 5.2f - 1.6f, -2.2f, 3.2f, 3.2f);
                }
                else if (name == "calendar")
                {
                    box(-8.5f, -8, 17, 16.5f, 3.5f);
                    g.DrawLine(p, -8.5f, -3, 8.5f, -3);
                    for (int row = 0; row < 2; row++)
                        for (int i = -1; i <= 1; i++) g.FillEllipse(b, i * 4.6f - 1.1f, 0.3f + row * 3.8f, 2.2f, 2.2f);
                }
                else if (name == "launch") // 3 x 3 app grid
                {
                    for (int row = -1; row <= 1; row++)
                        for (int i = -1; i <= 1; i++) box(i * 6.6f - 2.2f, row * 6.6f - 2.2f, 4.4f, 4.4f, 1.4f);
                }
                else if (name == "siri") // an orb
                {
                    g.DrawEllipse(p, -9, -9, 18, 18);
                    g.FillEllipse(b, -3.6f, -3.6f, 7.2f, 7.2f);
                }
                else // reminders: a bulleted list
                {
                    for (int row = -1; row <= 1; row++)
                    {
                        g.FillEllipse(b, -9, row * 6f - 1.6f, 3.2f, 3.2f);
                        g.DrawLine(p, -2, row * 6f, 8.5f, row * 6f);
                    }
                }
            }
            g.Restore(state);
        }
    }
}
