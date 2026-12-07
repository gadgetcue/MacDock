// Glue between the island and its tool features: the home area (Smart Stack or fixed rows), the built-in cards,
// the compact idle pill (recording / Pomodoro), global shortcuts and once-a-second checks.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {

        public const string DefaultNoteKey = "Ctrl+Alt+N", DefaultCalcKey = "Ctrl+Alt+C", DefaultSiriKey = "Ctrl+Alt+S";
        const int HkNote = 0x4D11, HkCalc = 0x4D12, HkSiri = 0x4D13;
        string noteKey, calcKey, siriKey;
        public static bool SiriKeyTaken { get; private set; } // another app holds Siri's shortcut
        bool cardsReady;
        DateTime lastTools = DateTime.MinValue;

        bool HomeTab { get { return CurrentTab == "alerts"; } }

        // ---------- cards ----------

        void EnsureCards()
        {
            if (cardsReady) return;
            cardsReady = true;
            Section("media", 10, () => MediaSectionH, (g, r, w, gr, a) => { if (MediaCardOn) DrawMediaCard(g, r, 0, w, gr, fmtLeft, a); else DrawMediaPeek(g, r, 0, w, gr, fmtLeft, a); });
            Section("activities", 20, () => ActivitiesOn ? ActivitiesHeight() : 0, (g, r, w, gr, a) => DrawActivities(g, r, 0, w, gr, a));
            Section("calendar", 30, () => CalendarOn ? CalendarHeight() : 0, (g, r, w, gr, a) => DrawCalendar(g, r, 0, w, gr, a));
            Section("weather", 40, () => WeatherOn ? WeatherHeight() : 0, (g, r, w, gr, a) => DrawWeather(g, r, 0, w, gr, a));
            HookShots();
            IslandStack.Register(new IslandCard("screenshot", 45, () => ShotsOn, s => ShotsH, DrawShots));
            IslandStack.Register(new IslandCard("rings", 50, () => RingsOn, s => RingsH, DrawRings));
            IslandStack.Register(new IslandCard("tools", 60, () => ToolsShown, s => ToolsH, DrawTools));
            RegisterLenovoCard();
            RegisterImageCards();
            RegisterMoreCards();
            RegisterMoreCards2();
            RegisterLiveCards();
            RegisterShareCards();
            RegisterControlsCard();
            RegisterSearchCard();
            RegisterSiriCard();
            RegisterOnlineCards();
            RegisterAiCard();
            IslandStack.Register(new IslandCard("reminders", 22, () => IslandNotes.On, s => RemindersH, DrawReminders));
        }

        // An existing panel section (drawn at pill.Top + y) as a card; hidden while its height is 0.
        void Section(string id, int order, Func<int> height, Action<Graphics, RectangleF, Brush, Brush, int> draw)
        {
            IslandStack.Register(new IslandCard(id, order, () => height() > 0, s => height(), (c, r) => draw(c.G, r, c.White, c.Gray, c.Alpha)));
        }

        // ---------- Smart Stack, or the tools row under the fixed sections ----------

        int HomeHeight()
        {
            EnsureCards();
            if (IslandStack.On) return NowStripHeight + StackHeight();
            stackRect = Rectangle.Empty;
            return (ToolsShown ? ToolsH : 0) + (ShotsOn ? ShotsH : 0);
        }

        int DrawHome(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            EnsureCards();
            if (IslandStack.On)
            {
                int strip = NowStripHeight, rows = DrawStack(g, pill, y + strip, alpha);
                DrawNowStrip(g, pill, y, white, gray, alpha);
                return strip + rows;
            }
            stackRect = Rectangle.Empty;
            var c = new IslandCardContext { G = g, Scale = Ds, Alpha = alpha, White = white, Gray = gray, Cursor = PointToClient(Cursor.Position), AddHit = (rc, click) => hits.Add(new Hit { Rect = rc, Click = click }) };
            int used = 0;
            if (ToolsShown) { DrawTools(c, new RectangleF(pill.Left, pill.Top + y, pill.Width, ToolsH)); used = ToolsH; }
            if (ShotsOn) { DrawShots(c, new RectangleF(pill.Left, pill.Top + y + used, pill.Width, ShotsH)); used += ShotsH; }
            return used;
        }

        // ---------- idle pill ----------

        bool RecLive { get { return (CaptureOn && ScreenCapture.Recording) || ScreenCapture.CountdownLeft > 0; } }

        // The ring around the plain dot.
        void DrawIdleTools(Graphics g, RectangleF pill)
        {
            if (RingsOn) DrawIdleRing(g, pill);
            else if (PomoActive) DrawPomoRing(g, pill);
        }


        // ---------- shortcuts and timed checks ----------

        void CheckTools()
        {
            EnsureCards(); // screenshots taken elsewhere show up here too
            TrackRecording();
            DateTime now = DateTime.Now;
            if ((now - lastTools).TotalMilliseconds < 1000) return;
            lastTools = now;
            string n = IslandNotes.On ? (SetCfg.Get("hotkey-island-note") ?? DefaultNoteKey) : "";
            string c = IslandCalc.On ? (SetCfg.Get("hotkey-island-calc") ?? DefaultCalcKey) : "";
            if (n != noteKey) { noteKey = n; SetKey(HkNote, n); }
            if (c != calcKey) { calcKey = c; SetKey(HkCalc, c); }
            string q = SiriOn ? (SetCfg.Get("hotkey-island-siri") ?? DefaultSiriKey) : "";
            if (q != siriKey) { siriKey = q; SetKey(HkSiri, q); }
            CheckReminders();
            SmartRotate();
        }

        void SetKey(int id, string text)
        {
            Native.UnregisterHotKey(Handle, id);
            if (id == HkSiri) SiriKeyTaken = false;
            int mods, vk;
            if (text.Length == 0 || !HotkeyHook.TryParse(text, out mods, out vk)) return;
            uint m = 0x4000; // MOD_NOREPEAT
            if ((mods & HotkeyHook.ModWin) != 0) m |= 8;
            if ((mods & HotkeyHook.ModCtrl) != 0) m |= 2;
            if ((mods & HotkeyHook.ModAlt) != 0) m |= 1;
            if ((mods & HotkeyHook.ModShift) != 0) m |= 4;
            bool taken = !Native.RegisterHotKey(Handle, id, m, (uint)vk);
            if (id == HkSiri) SiriKeyTaken = taken;
            if (taken) Program.Log("Island shortcut " + text + " is taken by another app");
        }

        bool ToolHotkey(int id)
        {
            if (id == HkNote) { OpenEntry(false); return true; }
            if (id == HkCalc) { OpenEntry(true); return true; }
            if (id == HkSiri) { if (IslandSheet.ShowingSiri) IslandSheet.CloseOpen(); else if (Enabled) OpenSiri(); return true; } // the same keys close it
            return false;
        }

        void OpenEntry(bool calc)
        {
            if (!Enabled || (calc ? !IslandCalc.On : !IslandNotes.On)) return;
            ClosePanel();
            IslandEntry.HandBack = TakeBack;
            IslandEntry.Open(calc, (int)springW.Value, (int)springH.Value, (int)CompactW, IdleH, Ds); // grows out of what is showing now
            Wake();
        }

        // The typing box has shrunk to the pill: show the pill, already drawn, before the box closes.
        void TakeBack()
        {
            if (!Enabled || IsDisposed || Fullscreen.Active) return;
            mode = Mode.Idle;
            springW.Snap(CompactW); springH.Snap(IdleH); targetW = CompactW; targetH = IdleH;
            DropContentCache();
            Redraw();
            if (!Visible) Show();
            Raise();
            Wake();
        }

        // ---------- tools card: note, calculator, screenshot, snip, record ----------

        bool ToolsShown { get { return IslandNotes.On || IslandCalc.On || CaptureOn || (ShotsOn && IslandStack.On); } }
        static int ToolsH { get { return (int)(72 * Ds); } }

        void DrawTools(IslandCardContext c, RectangleF r)
        {
            bool shots = ShotsOn && IslandStack.On; // with the stack off the screenshot row is always in view
            int n = (IslandNotes.On ? 1 : 0) + (IslandCalc.On ? 1 : 0) + (shots ? 1 : 0) + (CaptureOn ? 1 : 0);
            if (n == 0) return;
            if (CaptureOn && ScreenCapture.Recording) n++; // Pause / Resume
            else toolRects[4] = Rectangle.Empty;
            float w = Math.Min(86 * Ds, (r.Width - (IslandCfg.TileScale > 1 ? 8 : 24)) / n), x = r.Left + (r.Width - n * w) / 2f;
            if (IslandNotes.On) { ToolButton(c, r, x, w, 0, "note", "Note", SysYellow, false, () => OpenEntry(false)); x += w; }
            if (IslandCalc.On) { ToolButton(c, r, x, w, 1, "calc", "Calculate", SysOrange, false, () => OpenEntry(true)); x += w; }
            if (shots) { ToolButton(c, r, x, w, 2, "shot", "Screenshot", SysBlue, false, () => { stackId = "screenshot"; Wake(); }); x += w; }
            if (!CaptureOn) return;
            bool on = ScreenCapture.Recording;
            ToolButton(c, r, x, w, 3, on ? "stop" : "rec", on ? "Stop " + Clock0(RecSeconds) : "Record", SysRed, on, () => { if (on) ScreenCapture.StopRecording(); else AfterClose(ScreenCapture.ToggleRecord); });
            if (!on) return;
            bool held = ScreenCapture.RecPaused;
            ToolButton(c, r, x + w, w, 4, held ? "play" : "pause", held ? "Resume" : "Pause", SysYellow, held, ScreenCapture.PauseRecording);
        }

        readonly Font toolFont = Typography.Text(9f, Weight.Semibold);
        readonly Spring[] toolPress = { new Spring(0), new Spring(0), new Spring(0), new Spring(0), new Spring(0) };
        readonly Spring[] toolHover = { new Spring(0), new Spring(0), new Spring(0), new Spring(0), new Spring(0) };
        readonly Rectangle[] toolRects = new Rectangle[5]; // where each tile was last drawn on screen
        int toolHot = -1;

        int ToolAt(Point p)
        {
            if (mode == Mode.Panel) for (int i = 0; i < toolRects.Length; i++) if (toolRects[i].Contains(p)) return i;
            return -1;
        }

        // Frames start when the pointer reaches, leaves or presses a tile.
        void ToolsPointer(Point p, bool pressed)
        {
            int at = ToolAt(p);
            if (at == toolHot && !(pressed && at >= 0)) return;
            toolHot = at;
            Wake();
        }

        bool StepTools(double dt)
        {
            bool busy = false;
            int at = mode == Mode.Panel ? ToolAt(PointToClient(Cursor.Position)) : -1;
            for (int i = 0; i < toolRects.Length; i++)
            {
                if (mode != Mode.Panel) { toolPress[i].Snap(0); toolHover[i].Snap(0); toolRects[i] = Rectangle.Empty; continue; }
                double hover = i == at && !PressFx.On ? 1 : 0, press = i == at && !PressFx.On && Control.MouseButtons == MouseButtons.Left && !stackDragging ? 1 : 0;
                if (toolHover[i].IsSettled(hover, 0.01)) toolHover[i].Snap(hover);
                else { toolHover[i].Step(hover, 24, 0.9, dt); busy = true; }
                if (toolPress[i].IsSettled(press, 0.004)) toolPress[i].Snap(press);
                else { toolPress[i].Step(press, press > 0 ? 40 : 28, press > 0 ? 0.85 : 0.4, dt); busy = true; } // loose on release: overshoots
            }
            return busy;
        }

        // iOS-style tile: a soft accent squircle with the glyph in the accent colour and the label underneath.
        void ToolButton(IslandCardContext c, RectangleF r, float x, float w, int i, string glyph, string label, Color color, bool filled, Action click)
        {
            float s = c.Scale, d = 38 * s, gap = 7 * s, lh = 16 * s;
            float cx = x + w / 2f, top = r.Top + (r.Height - d - gap - lh) / 2f; // tile and label centred together
            var hit = new Rectangle((int)x, (int)r.Top, (int)w, (int)r.Height);
            c.AddHit(hit, click);
            if (c.Cursor.X > -1000) toolRects[i] = hit;
            float hov = (float)Math.Max(0, Math.Min(1, toolHover[i].Value));
            float sc = 1f - 0.08f * (float)Math.Max(-0.6, Math.Min(1, toolPress[i].Value));
            GraphicsState st = c.G.Save();
            c.G.SmoothingMode = SmoothingMode.AntiAlias;
            c.G.TranslateTransform(cx, top + d / 2f);
            c.G.ScaleTransform(sc, sc);
            c.G.TranslateTransform(-cx, -(top + d / 2f));
            using (var path = Squircle(new RectangleF(cx - d / 2f, top, d, d)))
            using (var b = new SolidBrush(c.Fade(Color.FromArgb(filled ? (int)(220 + 35 * hov) : (int)(46 + 34 * hov), color))))
                c.G.FillPath(b, path);
            DrawToolGlyph(c.G, glyph, cx, top + d / 2f, s, c.Fade(filled ? Color.White : color));
            c.G.Restore(st);
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                c.G.DrawStringAA(label, toolFont, filled || hov > 0.5f ? c.White : c.Gray, new RectangleF(x - 6, top + d + gap, w + 12, 18 * s), sf);
        }

        // Continuous-corner square (superellipse), as on iOS.
        static GraphicsPath Squircle(RectangleF r)
        {
            var pts = new PointF[72];
            for (int i = 0; i < pts.Length; i++)
            {
                double t = i * 2 * Math.PI / pts.Length, co = Math.Cos(t), si = Math.Sin(t);
                pts[i] = new PointF(r.Left + r.Width / 2 * (float)(1 + Math.Sign(co) * Math.Pow(Math.Abs(co), 0.44)),
                    r.Top + r.Height / 2 * (float)(1 + Math.Sign(si) * Math.Pow(Math.Abs(si), 0.44)));
            }
            var path = new GraphicsPath();
            path.AddPolygon(pts);
            return path;
        }

        static void DrawToolGlyph(Graphics g, string name, float cx, float cy, float s, Color c)
        {
            IslandSharp.Run(g, cx, cy, 30 * s, c, (o, x, y, k) => DrawToolGlyphArt(o, name, x, y, s, k));
        }

        static void DrawToolGlyphArt(Graphics g, string name, float cx, float cy, float s, Color c)
        {
            if (name == "shot" || name == "rec") { CcGlyphs.Draw(g, name, cx, cy, s, c); return; }
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(s, s);
            using (var p = new Pen(c, IslandTheme.GlyphStroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var b = new SolidBrush(c))
            {
                switch (name)
                {
                    case "note": // square.and.pencil
                        using (var path = new GraphicsPath())
                        {
                            path.AddArc(-8, -6, 5, 5, 180, 90); path.AddLine(-5.5f, -6, 0, -6);
                            path.StartFigure();
                            path.AddLine(-8, -3.5f, -8, 5.5f); path.AddArc(-8, 3, 5, 5, 180, -90); path.AddLine(-5.5f, 8, 3.5f, 8);
                            path.AddArc(1, 3, 5, 5, 90, -90); path.AddLine(6, 5.5f, 6, 0);
                            g.DrawPath(p, path);
                        }
                        g.DrawLine(p, -2.5f, 2.5f, 7.5f, -7.5f);
                        break;
                    case "calc": // plus.forwardslash.minus
                        g.DrawLine(p, -7, -4.5f, -1, -4.5f); g.DrawLine(p, -4, -7.5f, -4, -1.5f);
                        g.DrawLine(p, -6, 7, 6, -7);
                        g.DrawLine(p, 1.5f, 5, 7.5f, 5);
                        break;
                    case "area": // rectangle.dashed
                        p.Width = 1.8f;
                        for (int k = 0; k < 4; k++)
                        {
                            int sx = (k & 1) == 0 ? -1 : 1, sy = (k & 2) == 0 ? -1 : 1;
                            g.DrawLines(p, new[] { new PointF(sx * 8, sy * 2.5f), new PointF(sx * 8, sy * 7), new PointF(sx * 3.5f, sy * 7) });
                        }
                        g.DrawLine(p, -1, -7, 1, -7); g.DrawLine(p, -1, 7, 1, 7);
                        break;
                    case "display": // display
                        using (var path = Layered.RoundedRect(new RectangleF(-9, -7.5f, 18, 12), 2.5f)) g.DrawPath(p, path);
                        g.DrawLine(p, 0, 4.5f, 0, 7.5f); g.DrawLine(p, -4, 8, 4, 8);
                        break;
                    case "window": // macwindow
                        using (var path = Layered.RoundedRect(new RectangleF(-9, -7.5f, 18, 15), 3)) g.DrawPath(p, path);
                        g.DrawLine(p, -9, -3, 9, -3); g.FillEllipse(b, -7, -6.2f, 2, 2); g.FillEllipse(b, -3.8f, -6.2f, 2, 2);
                        break;
                    case "stop": // stop.fill
                        using (var path = Layered.RoundedRect(new RectangleF(-6, -6, 12, 12), 2.5f)) g.FillPath(b, path);
                        break;
                }
            }
            g.Restore(st);
        }
    }
}
