// Expanded cards: tapping a Smart Stack card morphs the island into a larger view of it, with a back button.
// Back and Esc return to the stack with the reverse morph; a click elsewhere collapses into the pill.
// A card gets an expanded view by registering a SheetView for its id.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // One card's expanded content. Draw is called again after every change; clickable areas are re-added each time.
    abstract partial class SheetView
    {
        protected IslandSheet S;
        public void Attach(IslandSheet sheet) { S = sheet; }
        public abstract string Title { get; }
        public abstract string Symbol { get; }
        public abstract Color Tint { get; }
        public virtual void Opened() { }
        public virtual void Closed() { }
        public abstract void Draw(Graphics g, RectangleF area, int alpha);
        public virtual void Backdrop(Graphics g, GraphicsPath shape, RectangleF r, int alpha) { } // a view's own background
        // The header's left pill, and an optional one on the right: a labelled action, or "+".
        public virtual string BackLabel { get { return "Back"; } }
        public virtual void Back() { S.Dismiss(true); }
        public virtual string ActionLabel { get { return null; } }
        public virtual bool ActionEnabled { get { return true; } }
        public virtual bool HasPlus { get { return false; } }
        public virtual string PlusGlyph { get { return null; } }   // drawn in the "+" button instead of the plus
        public virtual void Act() { }
        public virtual bool Key(Keys key) { return false; }
        public virtual void Typed(char c) { }
        public virtual bool StaysOpen { get { return false; } }  // keeps open when another window gets the focus
        public virtual bool Drop(string[] files) { return false; }
        // The card without the parts a motion draws itself.
        public virtual void DrawStill(Graphics g, RectangleF area, int alpha) { }
        public virtual int RefreshMs { get { return 0; } } // redraw interval while at rest, 0 = only on changes
        public virtual bool Animating { get { return false; } }
        // A view that draws its own shapes over the whole canvas (Siri): no panel, no header.
        public virtual bool Free { get { return false; } }
        public virtual void Glass(Control host, Surface surface, float us) { }
        public virtual bool Contains(Point p) { return true; } // keeps frames coming while the view's own content moves
    }

    sealed partial class IslandForm
    {
        // A tap anywhere on a card that has an expanded view opens it; the card's own buttons were added first and win.
        void ExpandTap(string id, RectangleF tile)
        {
            if (IslandSheet.Has(id)) hits.Add(new Hit { Rect = Rectangle.Round(tile), Click = () => ExpandCard(id), Expands = id });
        }

        void ExpandCard(string id)
        {
            if (!Enabled) return;
            int w = (int)springW.Value, h = (int)springH.Value; // the open stack: where the morph starts and Back returns
            sheetOwner = this; Surface shot = StackShot(w, h);
            ClosePanel();
            IslandSheet.HandBack = TakeBack;
            IslandSheet.BackToStack = () => ReturnToStack(id, w, h);
            IslandSheet.Open(id, w, h, (int)CompactW, IdleH, Ds).KeepStack(shot);
            Wake();
        }

        void ReturnToStack(string id, int w, int h)
        {
            if (!Enabled || IsDisposed || Fullscreen.Active) return;
            mode = Mode.Panel;
            if (cardTab != null) panelWasOpen = true; // Back returns to the tab it came from
            if (!(id == "media" && NowStripOn)) OnRow(IslandStackRows.RowOf(id), () => { stackId = id; return true; });
            springW.Snap(w); springH.Snap(h); targetW = w; targetH = h;
            lastHover = DateTime.Now.AddSeconds(3); // stays while the pointer finds its way back
            DropContentCache();
            Redraw();
            if (!Visible) Show();
            Raise();
            Wake();
        }
    }

    sealed partial class IslandSheet : Form
    {
        static readonly Dictionary<string, Func<SheetView>> views = new Dictionary<string, Func<SheetView>>
        {
            { "calendar", () => new CalendarView() }, { "month", () => new CalendarView() }, { "worldclock", () => new IslandForm.WorldClockView() },
            { "media", () => new IslandForm.NowPlayingView() }, { "weather", () => new IslandForm.WeatherView() },
            { "reminders", () => new IslandForm.RemindersView() }, { "note", () => new IslandForm.QuickNoteView() },
            { "system", () => new IslandForm.SystemView() }, { "storage", () => new IslandForm.StorageView() }, { "pcmanager", () => new IslandForm.PcManagerView() },
            { "battery", () => new IslandForm.BatteriesView() }, { "tools", () => new IslandForm.ToolsView() },
            { "screenshot", () => new IslandForm.ScreenshotView() },
            { "activities", () => new IslandForm.TimersView() }, { "rings", () => new IslandForm.RingsView() },
            { "converter", () => new IslandForm.ConverterView() }, { "countdown", () => new IslandForm.CountdownView() },
            { "recentfiles", () => new IslandForm.RecentFilesView() }, { "memories", () => new IslandForm.MemoriesView() },
            { "tips", () => new IslandForm.ListsView(0) }, { "quote", () => new IslandForm.ListsView(1) }, { "word", () => new IslandForm.ListsView(2) },
            { "screentime", () => new IslandForm.ScreenTimeView() }, { "sun", () => new IslandForm.SkyView(false) }, { "moonphase", () => new IslandForm.SkyView(true) },
            { "network", () => new IslandForm.ConnectivityView() }, { "yearprogress", () => new IslandForm.ProgressView() }, { "photo", () => new IslandForm.WallpaperView() },
            { "recentplayed", () => new IslandForm.NowPlayingView() }, { "lenovo", () => new IslandForm.ShortcutsView() },
            { "image-reducer", () => new IslandForm.ImageView(false) }, { "image-converter", () => new IslandForm.ImageView(true) },
            { "controls", () => new IslandForm.ControlsView() }, { "multitimer", () => new IslandForm.LapsView() }, { "shotstrip", () => new IslandForm.ScreenshotView() },
        };
        public static void Register(string cardId, Func<SheetView> make) { views[cardId] = make; }
        public static bool Has(string cardId) { return views.ContainsKey(cardId); }

        static IslandSheet open;
        // The window the menu bar must stay under while a card is showing.
        public static IntPtr Ceiling { get { return IsOpen && open.IsHandleCreated && open.Visible ? open.Handle : IntPtr.Zero; } }
        public static bool ShowingSiri { get { return IsOpen && !open.closing && open.view is IslandForm.SiriView; } }
        public static void CloseOpen() { if (IsOpen) open.Dismiss(false); }
        public static bool IsOpen { get { return open != null && !open.IsDisposed && !open.handedBack; } }
        public static Action HandBack;      // the island shows its idle pill, before the sheet goes away
        public static Action BackToStack;   // the island shows the open stack
        bool handedBack;

        public const float ExpandedW = 420, ExpandedH = 500; // design units, the same for every card

        public SheetView View { get { return view; } }
        public static IslandSheet Open(string cardId, int startW, int startH, int idleW, int idleH, float scale)
        {
            Func<SheetView> make;
            if (!views.TryGetValue(cardId, out make)) return null;
            if (open != null && !open.IsDisposed) open.Close();
            open = new IslandSheet(make(), startW, startH, idleW, idleH, scale);
            IntPtr created = open.Handle;
            if (open.deskFrom != null) DeskGlide.Hold(open, true); // drawn in full, off screen, while the motion runs
            open.view.Opened();
            var month = open.deskFrom == null ? null : open.view as CalendarView;
            if (month != null) month.LoadEventsNow(); // nothing arrives while the motion runs
            open.Redraw(); // a layered window shows what was last presented: draw before it appears
            open.Show();
            if (open.deskFrom != null) open.DeskIn();
            if (!TestMode) open.TakeFocus();
            return open;
        }

        // ---------- test hooks (the island's "expand" test) ----------
        public static bool TestMode;
        string fault;
        protected override bool ShowWithoutActivation { get { return TestMode; } }
        public static string TestFault()
        {
            if (!IsOpen) return null;
            if (open.fault != null) return open.fault;
            return Math.Abs(open.sh.Value - open.targetH) > 2 || Math.Abs(open.sw.Value - open.targetW) > 2 ? "did not finish opening" : null;
        }
        public static void TestBack()
        {
            if (!IsOpen) return;
            var p = new Point((int)Math.Round(((open.canvasW - (float)open.targetW) / 2 + 18 + 37 * open.Ds) * open.us), (int)Math.Round((4 + 28 * open.Ds) * open.us));
            open.OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, p.X, p.Y, 0));
        }
        public static IntPtr TestHandle { get { return IsOpen ? open.Handle : IntPtr.Zero; } }
        public static void TestOpen(SheetView content, int idleW, int idleH, float scale)
        {
            if (open != null && !open.IsDisposed) open.Close();
            open = new IslandSheet(content, idleW, idleH, idleW, idleH, scale);
            IntPtr created = open.Handle;
            content.Opened(); open.Redraw(); open.Show();
        }
        // The text of the open view's (first) text field.
        public static string TestTyped()
        {
            if (!IsOpen) return null;
            foreach (System.Reflection.FieldInfo f in open.view.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))
            {
                object v = f.GetValue(open.view);
                var one = v as LineInput;
                if (one != null) return one.Text;
                var many = v as LineInput[];
                if (many != null) return many[0].Text;
            }
            return null;
        }
        public static void TestPicture(string file)
        {
            if (!IsOpen) return;
            using (var bmp = IslandCfg.TextDpi(new Bitmap(open.Width, open.Height)))
            {
                using (Graphics g = Graphics.FromImage(bmp)) open.PaintSheet(g);
                bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            }
        }
        public static void TestEscape()
        {
            if (!IsOpen) return;
            var m = new Message();
            open.ProcessCmdKey(ref m, Keys.Escape);
        }

        // Test hook: draws every expanded view to a picture without showing it ("calendar" writes file, others file-id).
        public static void SaveSheet(string file, float scale)
        {
            var done = new HashSet<Type>();
            foreach (var pair in views)
                try
                {
                    using (var f = new IslandSheet(pair.Value(), 200, 40, 200, 40, scale))
                    {
                        if (!done.Add(f.view.GetType())) continue;
                        var cal = f.view as CalendarView;
                        if (cal != null) cal.LoadEventsNow(); else f.view.Opened();
                        f.sw.Snap(f.targetW); f.sh.Snap(f.targetH);
                        using (var bmp = IslandCfg.TextDpi(new Bitmap(f.Width, f.Height)))
                        {
                            using (Graphics g = Graphics.FromImage(bmp)) f.PaintSheet(g);
                            bmp.Save(cal != null ? file : file.Replace(".png", "-" + pair.Key + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                }
                catch (Exception ex) { Program.Log("Island sheet check " + pair.Key + ": " + ex); }
            try
            {
                using (var f = new IslandSheet(new EventEditView(new CalendarView(), DateTime.Today), 200, 40, 200, 40, scale))
                {
                    f.sw.Snap(f.targetW); f.sh.Snap(f.targetH);
                    using (var bmp = IslandCfg.TextDpi(new Bitmap(f.Width, f.Height)))
                    {
                        using (Graphics g = Graphics.FromImage(bmp)) f.PaintSheet(g);
                        bmp.Save(file.Replace(".png", "-newevent.png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
            }
            catch (Exception ex) { Program.Log("Island sheet check new event: " + ex); }
        }

        // Test hook: one view at its full size.
        public static void SaveOne(string id, string file, float scale)
        {
            using (var f = new IslandSheet(views[id](), 200, 40, 200, 40, scale))
            {
                f.sw.Snap(f.targetW); f.sh.Snap(f.targetH);
                using (var bmp = IslandCfg.TextDpi(new Bitmap(f.Width, f.Height)))
                {
                    using (Graphics g = Graphics.FromImage(bmp)) f.PaintSheet(g);
                    bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }


        public readonly float Ds;
        public Size IdleSize { get { return new Size(idleW, idleH); } }
        readonly float us = DeskHome.IsEmpty ? IslandCfg.Scale : IslandCfg.Scale * Dpi.Of(DeskHome) / Dpi.Of(TopBar.BarScreen());
        SheetView view;
        readonly int idleW, idleH, backW, backH, canvasW, canvasH;
        readonly double targetW, targetH;
        Spring sw, sh;
        bool closing, toStack, wasMoving;
        bool gliding; // the compositor is closing the view: its own spring and redraws stay out of the way
        Spring scroll = new Spring(0);
        double scrollTo, scrollMax;
        readonly List<KeyValuePair<Rectangle, Action>> hits = new List<KeyValuePair<Rectangle, Action>>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15 };
        readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        double lastT, lostAt = -1, drawnAt, raisedAt;
        VsyncDriver frames;
        Surface surface;
        public readonly Font TitleFont = Typography.Display(17f, Weight.Semibold);
        public readonly Font Number = Typography.Text(10f, Weight.Medium);
        public readonly Font Small = Typography.Text(8f, Weight.Semibold);
        public readonly Font Caption = Typography.Text(9f, Weight.Regular);
        public readonly Font Row = Typography.Text(10f, Weight.Semibold);
        public readonly Font Huge = Typography.Display(34f, Weight.Semibold);

        // The island's text and fill colours at an opacity.
        public Color White(int a) { return A(Color.White, a); }
        public Color Gray(int a) { return A(Color.FromArgb(150, 255, 255, 255), a); }
        public Color Faint(int a) { return A(Color.FromArgb(80, 255, 255, 255), a); }
        public Color Fill(int a) { return A(Color.FromArgb(28, 255, 255, 255), a); }

        public void Empty(Graphics g, RectangleF area, string text, int a) { Say(g, text, Caption, Gray(a), new RectangleF(area.Left + 18, area.Top + area.Height / 2 - 40 * Ds, area.Width - 36, 24 * Ds), StringAlignment.Center); }

        // A capsule button tinted like the card's own buttons.
        public void Button(Graphics g, RectangleF r, string label, Color tint, int a, Action click)
        {
            Round(g, r, r.Height / 2, A(Color.FromArgb(!PressFx.On && r.Contains(Pointer) ? 90 : 52, tint), a));
            var fit = IslandForm.FitText(g, label, Row, RectangleF.Inflate(r, -6, 0));
            Say(g, label, Row, A(tint, a), RectangleF.Inflate(r, r.Width, 0), StringAlignment.Center);
            g.Restore(fit);
            AddRoundHit(Rectangle.Round(r), click);
        }

        // A capsule track; a click sets the value when "set" is given.
        public void Slider(Graphics g, RectangleF r, float value, Color color, int a, Action<float> set)
        {
            Round(g, r, r.Height / 2, A(Color.FromArgb(50, 255, 255, 255), a));
            if (set != null) color = White(a); // a slider is white; a progress bar keeps its colour
            float w = r.Width * Math.Max(0, Math.Min(1, value));
            if (w >= r.Height) Round(g, new RectangleF(r.Left, r.Top, w, r.Height), r.Height / 2, color);
            if (set == null) return;
            bool held = (Control.MouseButtons & MouseButtons.Left) != 0 && RectangleF.Inflate(r, 6, 10 * Ds).Contains(Pointer);
            if (a >= 128) SliderKnob.Draw(g, r, value, held, r.Height / 6f, color, A(Color.FromArgb(50, 255, 255, 255), a), "view" + (int)r.Left + "," + (int)r.Top, Changed);
            sliders.Add(Tuple.Create(r, set));
        }

        // Set while a desktop widget opens a view: the sheet grows out of that widget instead of the top of the screen.
        public static Rectangle DeskHome;

        IslandSheet(SheetView view, int startW, int startH, int idleW, int idleH, float scale)
        {
            this.view = view; view.Attach(this);
            this.idleW = idleW; this.idleH = idleH; backW = startW; backH = startH; Ds = scale;
            Rectangle screen = DeskHome.IsEmpty ? TopBar.BarScreen().Bounds : Screen.FromRectangle(DeskHome).Bounds;
            targetW = ExpandedW * Ds;
            targetH = Math.Min(ExpandedH * Ds, screen.Height / us - 40);
            canvasW = (int)Math.Max(targetW, startW) + 40; canvasH = (int)Math.Max(targetH, startH) + 24;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = "MacDock island card";
            SafeDrop.Attach(this);
            int winW = (int)Math.Ceiling(canvasW * us), winH = (int)Math.Ceiling(canvasH * us);
            Bounds = new Rectangle(screen.Left + (screen.Width - winW) / 2, screen.Top, winW, winH);
            if (!DeskHome.IsEmpty)
            {
                // centred on the widget, its top edge on the widget's, the whole sheet kept on that monitor
                Rectangle area = Screen.FromRectangle(DeskHome).WorkingArea;
                int tall = (int)Math.Ceiling((targetH + 8) * us), wide = (int)Math.Ceiling(targetW * us), side = (winW - wide) / 2;
                int x = Math.Max(area.Left + 8 - side, Math.Min(area.Right - 8 - side - wide, DeskHome.Left + DeskHome.Width / 2 - winW / 2));
                int y = Math.Max(area.Top + (int)(30 * us), Math.Min(area.Bottom - (int)(80 * us) - tall, DeskHome.Top - (int)(4 * us)));
                desk = true;
                deskFrom = DeskFrom;
                if (deskFrom != null)
                {
                    // grows from the widget: same corner rule as MacDock's own large views; nothing shows until the motion is up
                    Point at = DeskGlide.Anchor(DeskHome, DeskExpand.Free(Screen.FromRectangle(DeskHome)), wide, (int)Math.Ceiling(targetH * us));
                    x = at.X - side; y = at.Y - (int)Math.Round(4 * us);
                    veiled = true;
                    FormClosed += (s, e) => DeskGone();
                }
                Bounds = new Rectangle(x, y, winW, winH);
            }
            sw = new Spring(deskFrom != null ? targetW : startW); sh = new Spring(deskFrom != null ? targetH : Math.Min(startH, canvasH - 12));
            timer.Tick += (s, e) => Step();
            timer.Start();
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x8; return cp; } // layered, tool window, topmost
        }

        void TakeFocus() { Activate(); Native.SetForegroundWindow(Handle); Focus(); }

        // ---------- motion ----------

        void Step()
        {
            if (gliding) { timer.Stop(); if (frames != null) frames.Sleep(); return; }
            double now = watch.Elapsed.TotalSeconds, dt = Math.Min(0.05, Math.Max(0.001, now - lastT));
            lastT = now;
            if (morphStart < 0 && IsHandleCreated && Visible) { morphStart = now; if (!closing && StartRun()) return; }
            if (motion is MorphRun) { timer.Stop(); if (frames != null) frames.Sleep(); return; }
            if (lostAt >= 0 && !closing && now - lostAt >= 0.35)
            {
                lostAt = -1;
                if (Win32.GetForegroundWindow() != Handle && !view.StaysOpen && !TestMode) Dismiss(false);
            }
            if (motion != null && !closing) { timer.Stop(); if (frames != null) frames.Sleep(); return; }
            // Siri hangs from the island over the menu bar, which keeps raising itself: stay above it
            if (view.Free && now - raisedAt >= 0.1) { raisedAt = now; DockForm.KeepOnTop(this); }
            if (wheeling)
            {
                wheeling = kin.Step(dt);
                scroll.Snap(kin.Value);
                scrollTo = Math.Max(0, Math.Min(scrollMax, kin.Value));
                if (!wheeling) scroll.Snap(scrollTo);
            }
            else scroll.Step(scrollTo, 20, 1.0, dt);
            double tw = !closing ? targetW : toStack ? backW : idleW, th = !closing ? targetH : toStack ? backH : idleH;
            if (closing && Math.Abs(sw.Value - tw) < 3 && Math.Abs(sh.Value - th) < 3)
            {
                if (frames != null) frames.Sleep();
                timer.Stop();
                handedBack = true;
                Action after = toStack ? BackToStack : HandBack, run = then;
                if (after != null) after();
                Close();
                if (run != null) run();
                return;
            }
            sw.Step(tw, view.Free ? 30 : 19, 1.0, dt);
            sh.Step(th, view.Free ? 30 : 19, 1.0, dt);
            bool settled = !closing && sw.IsSettled(tw, 0.3) && sh.IsSettled(th, 0.3) && !wheeling && scroll.IsSettled(scrollTo, 0.3) && !view.Animating && !morphing;
            if (settled)
            {
                sw.Snap(tw); sh.Snap(th); scroll.Snap(scrollTo);
                if (frames != null) frames.Sleep();
                timer.Interval = 100; timer.Start();
            }
            else
            {
                if (frames == null) frames = new VsyncDriver(this, Step);
                timer.Stop();
                if (!frames.Active) frames.Wake();
            }
            // including the frame it comes to rest on
            if (!settled || wasMoving || (view.RefreshMs > 0 && (now - drawnAt) * 1000 >= view.RefreshMs)) Redraw();
            wasMoving = !settled;
        }

        public void Changed()
        {
            if (!closing) morphStale = true;
            Redraw();
            if (closing || motion != null || (frames != null && frames.Active)) return;
            // Motion is paced by the display from its first frame: the 15 ms timer only fires once the message queue is empty.
            if (view.Animating)
            {
                if (frames == null) frames = new VsyncDriver(this, Step);
                timer.Stop(); lastT = watch.Elapsed.TotalSeconds; wasMoving = true; frames.Wake();
            }
            else { timer.Interval = 15; timer.Start(); }
        }

        // Composites a cached picture onto the sheet with GDI, far cheaper than DrawImage with a colour matrix.
        public void Blit(Graphics g, Surface source, RectangleF dest, int alpha)
        {
            var p = new[] { new PointF(dest.Left, dest.Top), new PointF(dest.Right, dest.Bottom) };
            g.TransformPoints(CoordinateSpace.Device, CoordinateSpace.World, p);
            g.Flush(FlushIntention.Sync);
            surface.BlendScaled(source, Rectangle.Round(RectangleF.FromLTRB(p[0].X, p[0].Y, p[1].X, p[1].Y)), new Rectangle(0, 0, surface.Width, surface.Height), (byte)Math.Max(0, Math.Min(255, alpha)));
        }

        // The same 1:1, for a prebuilt layer placed at "at" and cut to "clip" (drawing units).
        public void BlitClipped(Graphics g, Surface source, PointF at, RectangleF clip, int alpha)
        {
            var p = new[] { at, clip.Location, new PointF(clip.Right, clip.Bottom) };
            g.TransformPoints(CoordinateSpace.Device, CoordinateSpace.World, p);
            g.Flush(FlushIntention.Sync);
            surface.Blend(source, Point.Round(p[0]), Rectangle.Round(RectangleF.FromLTRB(p[1].X, p[1].Y, p[2].X, p[2].Y)), (byte)Math.Max(0, Math.Min(255, alpha)));
        }

        // Draws a view once into a throwaway picture, never shown, so the first real open does not pay for the cold start.
        public static void Prewarm(string cardId, int startW, int startH, float scale)
        {
            Func<SheetView> make;
            if (IsOpen || !views.TryGetValue(cardId, out make)) return;
            using (var sheet = new IslandSheet(make(), startW, startH, startW, startH, scale))
            {
                sheet.view.Opened();
                using (var picture = IslandCfg.NewSurface(sheet.Width, sheet.Height))
                    for (int i = 0; i < 3; i++)
                        using (Graphics g = picture.Begin()) sheet.PaintSheet(g);
            }
        }

        Action then;
        // Collapses into the pill, then runs an action that needs the screen or the keyboard.
        public void CloseThen(Action action) { if (!closing) { then = action; Dismiss(false); } }

        public void Dismiss(bool backToStack)
        {
            if (closing) return;
            StopMotion();
            if (fx != null) fx.Reset();
            closing = true; toStack = backToStack;
            morphStale = true; morphStart = watch.Elapsed.TotalSeconds;
            // back into the widget it came from, with the picture taken before the view lets go of its content
            if (DeskMove(true, () => { handedBack = true; Action run = then; Close(); if (run != null) run(); }))
            {
                gliding = true; timer.Stop(); if (frames != null) frames.Sleep();
                view.Closed();
                return;
            }
            if (!desk && !view.Free) Redraw(); // the closing picture, before the view lets go of its content
            view.Closed();
            if (StartRun()) return;
            timer.Interval = 15; timer.Start();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            lostAt = watch.Elapsed.TotalSeconds;
            timer.Interval = 15;
        }

        // ---------- input ----------

        // Swaps the content without closing (a card's sub-page and back).
        public void Show(SheetView next)
        {
            StopMotion();
            if (fx != null) fx.Reset();
            view.Closed();
            view = next; next.Attach(this);
            opened = true; // a sub-page swaps in place
            ScrollTop();
            next.Opened();
            Changed();
        }

        public void AddHit(Rectangle r, Action click) { hits.Add(new KeyValuePair<Rectangle, Action>(r, click)); }

        // A circle or capsule button: its hover and press highlight takes the same shape.
        public void AddRoundHit(Rectangle r, Action click) { AddHit(r, click); roundHits.Add(r); }
        readonly List<Rectangle> roundHits = new List<Rectangle>();

        // Level sliders the wheel adjusts: area, name, current value (0..1), setter.
        readonly List<Tuple<Rectangle, string, float, Action<float>>> wheels = new List<Tuple<Rectangle, string, float, Action<float>>>();
        public void AddWheel(Rectangle r, string key, float value, Action<float> set) { wheels.Add(Tuple.Create(r, key, value, set)); }

        // The pointer in drawing coordinates.
        public Point Pointer { get { Point p = PointToClient(Cursor.Position); return new Point((int)(p.X / us), (int)(p.Y / us)); } }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (closing) return true;
            if (view.Key(keyData)) return true;
            if (keyData == Keys.Escape) { Dismiss(true); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (closing || char.IsControl(e.KeyChar)) return;
            view.Typed(e.KeyChar);
            e.Handled = true;
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            e.Effect = view.StaysOpen && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && !closing) view.Drop(files);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (fx != null) fx.Up();
            if (closing || e.Button != MouseButtons.Left) return;
            if (sliding != null) { sliding = null; Changed(); return; } // the knob goes back to its resting shape
            if (EndPress()) return; // the end of a drag taps nothing
            var p = new Point((int)(e.X / us), (int)(e.Y / us));
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].Key.Contains(p)) { Fx.Fade(surface); hits[i].Value(); return; }
            // the empty canvas around the sheet counts as outside
            if (view.Free ? !view.Contains(p) : Math.Abs(p.X - canvasW / 2.0) > sw.Value / 2 || p.Y > 4 + sh.Value) Dismiss(false);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (closing) return;
            // a list being scrolled keeps scrolling when a slider passes under the pointer
            double now = watch.Elapsed.TotalSeconds;
            if (WheelLevels.On && now - scrolledAt > 0.4)
                foreach (var w in wheels)
                    if (w.Item1.Contains(Pointer)) { w.Item4((float)WheelLevels.Next(w.Item2, w.Item3, e.Delta)); Changed(); return; }
            if (view.Wheel(e.Delta, Pointer)){ Changed(); return; }
            if (scrollMax <= 0 || e.Delta == 0) return; // nothing to scroll
            if (kin == null) kin = new KineticScroll(() => scrollMax, () => sh.Value);
            if (!wheeling) kin.Jump(scroll.Value);
            kin.Wheel(e.Delta, 0.4 * Ds);
            wheeling = true; scrolledAt = now;
            Glide();
        }

        double scrolledAt = -1;
        KineticScroll kin; bool wheeling; // the wheel is moving the list (it may be stretched past an end)

        // Scrolling is drawn once per display refresh, however fast the wheel messages arrive. Redrawing inside each
        // message kept the timer from firing, so the list froze until the wheel stopped.
        void Glide()
        {
            if (motion != null) { Redraw(); return; }
            if (frames == null) frames = new VsyncDriver(this, Step);
            if (frames.Active) return;
            timer.Stop(); lastT = watch.Elapsed.TotalSeconds - 0.008; wasMoving = true; // the first frame starts gently
            frames.Wake();
        }

        // Scrolling for the view's list: draw offset by Scroll, then report how far it can go.
        public float Scroll { get { return (float)(Math.Round(scroll.Value * us) / us); } } // whole screen pixels
        public void ScrollLimit(float max) { scrollMax = Math.Max(0, max); if (scrollTo > scrollMax) scrollTo = scrollMax; }
        public void ScrollTop() { wheeling = false; scrollTo = 0; scroll.Snap(0); }
        public void ScrollTo(float y) { wheeling = false; scrollTo = Math.Max(0, Math.Min(scrollMax, y)); scroll.Snap(scrollTo); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (!closing) view.Closed();
                StopMotion();
                if (mover != null) mover.Dispose();
                if (fx != null) fx.Dispose();
                timer.Dispose();
                if (frames != null) frames.Dispose();
                if (surface != null) surface.Dispose();
                if (still != null) still.Dispose();
                if (plate != null) plate.Dispose(); if (morph != null) morph.Dispose(); if (stackShot != null) stackShot.Dispose();
            }
            if (open == this) open = null;
            base.Dispose(disposing);
        }

        // ---------- drawing ----------

        void Redraw()
        {
            if (!IsHandleCreated || IsDisposed || gliding) return;
            if (motion != null) { motion.Retarget(); mover.Wake(); return; } // the frame thread owns the surface
            if (!veiled && BeginMotion()) return;
            if (surface == null) surface = IslandCfg.NewSurface(Width, Height);
            drawnAt = watch.Elapsed.TotalSeconds;
            try
            {
                using (Graphics g = surface.Begin()) PaintSheet(g, false);
            }
            catch (Exception ex) { if (fault == null) Program.Log("Island card view " + view.Title + ": " + ex); fault = ex.GetType().Name; }
            float gw = (float)sw.Value, gh = (float)sh.Value;
            if (view.Free) view.Glass(this, surface, us);
            else if (desk) { surface.GlassBase = 0; LiveBlur.Set(this, new GlassShape(new RectangleF((canvasW - (float)targetW) / 2f * us, 4 * us, (float)targetW * us, (float)targetH * us), DeskArt.PanelRadius * us)); }
            else IslandGlass.Apply(this, surface, new RectangleF((canvasW - gw) / 2f, 4, gw, gh), Math.Min(gh / 2f, 32f), closing ? 0 : (gh - 120 * Ds) / (targetH - 120 * Ds), us);
            if (fx != null) fx.Apply(surface, us, new Rectangle(0, 0, surface.Width, surface.Height));
            surface.Present(Handle, Left, Top);
        }

        Surface still; // the card without the parts a motion draws (IslandMotion.cs)

        void PaintSheet(Graphics g) { PaintSheet(g, false); }
        void PaintSheet(Graphics g, bool stillOnly)
        {
            if (morph == null || morphStale) { hits.Clear(); roundHits.Clear(); wheels.Clear(); sliders.Clear(); } // a reused layer keeps its hits
            Prepare(g);
            if (view.Free) { view.Draw(g, new RectangleF(0, 4, canvasW, canvasH - 4), 255); return; }
            float w = (float)sw.Value, h = (float)sh.Value;
            var pill = new RectangleF((canvasW - w) / 2f, 4, w, h);
            float radius = Math.Min(pill.Height / 2f, 32f);
            if (desk)
            {
                // a desktop widget's view is made of the widget's own glass, from the first frame to the last
                // a view's own background (the weather sky) fills the whole shape, so no glass shows round its edge
                using (var path = Layered.RoundedRect(pill, radius)) { DeskArt.Glass(g, path, pill, false, true); view.Backdrop(g, path, pill, 255); }
                DeskArt.Rim(g, pill, radius);
            }
            else
            {
                IslandGlass.Shadow(g, pill, radius, (float)((h - 120 * Ds) / (targetH - 120 * Ds)));
                using (var path = Layered.RoundedRect(pill, radius))
                using (var fill = new SolidBrush(Color.Black))
                {
                    g.FillPath(fill, path);
                }
            }
            if (!stillOnly && PaintMorph(g, pill)) return;
            double openness = closing && !desk ? 0 : Math.Max(0, Math.Min(1, (h - 120 * Ds) / (targetH - 120 * Ds)));
            if (openness <= 0.05) return;
            g.SetClip(RectangleF.Inflate(pill, -1, -1));
            var full = new RectangleF((float)Math.Round((canvasW - targetW) / 2), 4, (float)targetW, (float)targetH);
            PaintContent(g, full, pill, radius, (int)(255 * openness * openness), stillOnly);
        }

        void Prepare(Graphics g)
        {
            g.ScaleTransform(us, us);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Typography.Prepare(g);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        void PaintContent(Graphics g, RectangleF full, RectangleF pill, float radius, int a, bool stillOnly)
        {
            var body = new RectangleF(full.Left, full.Top + 52 * Ds, full.Width, full.Height - 52 * Ds);
            if (!desk) using (var shape = Layered.RoundedRect(pill, radius)) view.Backdrop(g, shape, pill, a);
            Header(g, full, a);
            if (stillOnly) view.DrawStill(g, body, a); else view.Draw(g, body, a);
        }

        // Back pill (chevron.left) at the top left, the card's symbol and name in the middle, an action at the top right.
        void Header(Graphics g, RectangleF p, int a)
        {
            SheetView shown = view;
            var back = new RectangleF(p.Left + 18, p.Top + 14 * Ds, 74 * Ds, 28 * Ds);
            Round(g, back, back.Height / 2, A(Color.FromArgb(!PressFx.On && back.Contains(Pointer) ? 66 : 36, 255, 255, 255), a));
            float cx = back.Left + 16 * Ds, cy = back.Top + back.Height / 2, u = back.Height / 8f;
            if (shown.BackLabel == "Back")
            {
                using (var pen = new Pen(A(Color.White, a), 2f * Ds) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, new[] { new PointF(cx + u * 0.7f, cy - u * 1.4f), new PointF(cx - u * 0.7f, cy), new PointF(cx + u * 0.7f, cy + u * 1.4f) });
                Say(g, "Back", Caption, A(Color.White, a), new RectangleF(back.Left + 22 * Ds, back.Top, back.Width - 26 * Ds, back.Height));
            }
            else Say(g, shown.BackLabel, Caption, A(shown.Tint, a), back, StringAlignment.Center);
            AddRoundHit(Rectangle.Round(back), () => shown.Back());
            float tw = Math.Min(p.Width - 220 * Ds, g.MeasureString(shown.Title, Row).Width + 4), x = p.Left + (p.Width - tw) / 2 + (shown.Symbol == null ? 0 : 9 * Ds);
            if (shown.Symbol != null) IslandSharp.Stack(g, shown.Symbol, x - 12 * Ds, cy, 0.65f * Ds, A(shown.Tint, a));
            Say(g, shown.Title, Row, A(Color.White, a), new RectangleF(x, back.Top, tw + 8, back.Height));
            if (shown.ActionLabel != null)
            {
                var r = new RectangleF(p.Right - 18 - 74 * Ds, back.Top, 74 * Ds, back.Height);
                Round(g, r, r.Height / 2, shown.ActionEnabled ? A(shown.Tint, a) : A(Color.FromArgb(36, 255, 255, 255), a));
                Say(g, shown.ActionLabel, Row, shown.ActionEnabled ? A(Color.White, a) : Faint(a), r, StringAlignment.Center);
                AddRoundHit(Rectangle.Round(r), () => shown.Act());
            }
            else if (shown.HasPlus)
            {
                var r = new RectangleF(p.Right - 18 - back.Height, back.Top, back.Height, back.Height);
                Round(g, r, r.Height / 2, A(Color.FromArgb(!PressFx.On && r.Contains(Pointer) ? 66 : 36, 255, 255, 255), a));
                float px = r.Left + r.Width / 2, py = r.Top + r.Height / 2, arm = 7 * Ds;
                if (shown.PlusGlyph != null) NoteGlyphs.Draw(g, shown.PlusGlyph, px, py, 1.05f * Ds, A(shown.Tint, a));
                else using (var pen = new Pen(A(shown.Tint, a), 2.2f * Ds) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(pen, px - arm, py, px + arm, py);
                    g.DrawLine(pen, px, py - arm, px, py + arm);
                }
                AddRoundHit(Rectangle.Round(r), () => shown.Act());
            }
        }

        public static Color A(Color c, int alpha) { return Color.FromArgb(c.A * alpha / 255, c); }

        public void Say(Graphics g, string text, Font font, Color color, RectangleF r, StringAlignment align = StringAlignment.Near)
        {
            string t = Typography.Safe(text);
            r.Y += Ds; // optical centre, the same for every alignment so labels, values and buttons share a baseline
            using (var b = new SolidBrush(color))
            using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawStringAA(t, Typography.FontFor(font, t), b, r, sf);
        }

        public void Dot(Graphics g, Color c, float x, float y, float d) { using (var b = new SolidBrush(c)) g.FillEllipse(b, x - d / 2, y - d / 2, d, d); }

        public void Round(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var path = Layered.RoundedRect(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, path);
        }
    }
}
