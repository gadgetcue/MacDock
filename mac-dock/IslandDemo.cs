// Test hook, like the dock's click.trigger: the file scratch\island.trigger (next to the exe) makes the island open itself,
// swipe between two tabs, show the widget gallery, save what it drew to scratch\island-*.png and close. No input is sent,
// nothing is saved to settings.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace MacDock
{
    sealed partial class IslandForm
    {
        double demoStart = -1, demoPolled;
        int demoStage, demoShots;
        bool demo;
        bool demoNoRows;     // "corners": the panel as with no notifications
        float demoDs; // "demo100": lay the island out as at 100% display scaling while the test runs
        List<NotificationInfo> demoRows; // stand-in notification rows while a row test runs (IslandRowTest.cs); null otherwise
        int rowStep = -1;
        double stepStart; // when the current frame started (SlowTick, Pace); also read by IslandBench.cs

        string Front(int row) { return OnRow(row, () => stackId); }

        static string DemoDir { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch"); } }

        void DemoShot(string name)
        {
            try
            {
                float us = IslandCfg.Scale;
                var r = Rectangle.Ceiling(new RectangleF((CanvasW - (float)curW) / 2f * us, 0, (float)curW * us, ((float)curH + 8) * us));
                r.Intersect(new Rectangle(0, 0, surface.Width, surface.Height));
                using (Bitmap b = surface.Bitmap.Clone(r, PixelFormat.Format32bppArgb)) b.Save(Path.Combine(DemoDir, "island-" + name + ".png"), ImageFormat.Png);
            }
            catch (Exception ex) { Program.Log("island demo: " + ex.Message); }
        }

        double cornerStart = -1;
        int cornerStep;

        bool CornerTick(double now)
        {
            if (cornerStart < 0) return false;
            double t = now - cornerStart;
            lastHover = DateTime.Now.AddSeconds(2);
            StartFrames();
            // frames 0..9: at rest on the connectivity card, five through a swipe down, then the batteries card sliding in
            double[] at = { 1.2, 1.45, 1.49, 1.53, 1.59, 1.68, 2.4, 2.65, 2.72, 3.5 };
            if (cornerStep == 0 && t > 0.7 && drawnCards != null) { stackId = "network"; stackPos.Snap(StackIndex(drawnCards)); Wake(); cornerStep = 1; }
            if (cornerStep >= 1 && cornerStep <= at.Length && t > at[cornerStep - 1])
            {
                DemoShot("corner" + (cornerStep - 1));
                if (cornerStep == 1) { t = 0; StackGo(1); }
                if (cornerStep == 7 && drawnCards != null) { stackId = "battery"; stackPos.Snap(StackIndex(drawnCards)); Wake(); }
                if (cornerStep == 8) StackGo(-1);
                cornerStep++;
            }
            if (t > 4) { cornerStart = -1; demoNoRows = false; demoDs = 0; mode = Mode.Idle; lastHover = DateTime.MinValue; Wake(); }
            return true;
        }

        // "clicks": for every stack card, presses and releases each of its buttons through the real mouse handlers and
        // logs how many releases reached a button. The buttons' actions are not run.
        double probeStart = -1, probeAt;
        int probeCard, probeButton, probePhase, probeOk;
        bool clickProbe, probeHit;
        readonly System.Collections.Generic.List<Point> probePoints = new System.Collections.Generic.List<Point>();

        bool ProbeTick(double now)
        {
            if (probeStart < 0) return false;
            lastHover = DateTime.Now.AddSeconds(2);
            StartFrames();
            if (now < probeAt) return true;
            var l = drawnCards;
            if (mode != Mode.Panel || l == null || probeCard >= l.Count || now - probeStart > 90)
            {
                Program.Log("Island click probe: finished, " + probeCard + " cards");
                probeStart = -1; clickProbe = false; mode = Mode.Idle; lastHover = DateTime.MinValue; Wake(); return true;
            }
            float us = IslandCfg.Scale;
            if (probePhase == 0) { stackId = l[probeCard].Id; stackPos.Snap(probeCard); Wake(); probePhase = 1; probeAt = now + 0.5; }
            else if (probePhase == 1)
            {
                probePoints.Clear();
                float right = TileRect(stackPill, stackArea.Top, stackArea.Height, l.Count).Right;
                foreach (Hit h in hits)
                {
                    var c = new Point(h.Rect.Left + h.Rect.Width / 2, h.Rect.Top + h.Rect.Height / 2);
                    if (stackRect.Contains(c) && c.X < right) probePoints.Add(c);
                }
                probeButton = probeOk = 0; probePhase = 2;
            }
            else if (probeButton >= probePoints.Count)
            {
                Program.Log("Island click probe: " + l[probeCard].Id + " " + probeOk + "/" + probePoints.Count);
                probeCard++; probePhase = 0;
            }
            else
            {
                Point p = probePoints[probeButton];
                var e = new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, (int)Math.Round(p.X * us), (int)Math.Round(p.Y * us), 0);
                if (probePhase == 2) { probeHit = false; OnMouseDown(e); probePhase = 3; probeAt = now + 0.18; } // frames run while it is held
                else { OnMouseUp(e); if (probeHit) probeOk++; probeButton++; probePhase = 2; probeAt = now + 0.25; }
            }
            return true;
        }

        double reopenStart = -1;
        int reopenStep;

        bool ReopenTick(double now)
        {
            if (reopenStart < 0) return false;
            double t = now - reopenStart;
            if (reopenStep == 0 && t > 1.2) { DemoShot("reopen0"); mode = Mode.Idle; lastHover = DateTime.MinValue; Wake(); reopenStep = 1; }
            if (reopenStep == 1 && t > 2.4) { mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(5); Wake(); reopenStep = 2; }
            if (reopenStep == 2 && t > 3.8) { DemoShot("reopen1"); mode = Mode.Idle; lastHover = DateTime.MinValue; Wake(); reopenStart = -1; reopenStep = 0; }
            else if (reopenStep != 1) lastHover = DateTime.Now.AddSeconds(2);
            StartFrames();
            return true;
        }

        double popStart = -1;
        int popStep;

        // "popups": each short-lived pill in turn, saved once it has settled.
        bool PopTick(double now)
        {
            if (popStart < 0) return false;
            string[] names = { "pop-notif", "pop-power", "pop-copy", "pop-toastbar", "pop-toast" };
            double t = now - popStart - popStep * 1.4;
            StartFrames();
            if (popStep >= names.Length) { popStart = -1; mode = Mode.Idle; Wake(); return true; }
            until = DateTime.Now.AddSeconds(2); lastHover = DateTime.MinValue;
            if (t < 0.05)
            {
                if (popStep == 0) { if (Feed.History.Count == 0) { popStep++; return true; } current = Feed.History[0]; mode = Mode.Notif; }
                else if (popStep == 1) { powerText = "Charging"; powerColor = IslandTheme.Positive; mode = Mode.Power; }
                else if (popStep == 2) { copyText = "A line of copied text that is long enough to trim"; mode = Mode.Copy; }
                else { toastKind = popStep == 3 ? 1 : 7; toastText = popStep == 3 ? "Volume" : "Focus"; toastSub = "On"; toastBar = popStep == 3 ? 0.6 : -1; toastGlyph = "moon"; toastColor = Color.White; toastMoving = false; aPop.Snap(1); aIcon.Snap(popStep == 3 ? 0.6 : 1); mode = Mode.Toast; }
                Wake();
            }
            else if (t > 1.1) { DemoShot(names[popStep]); popStep++; }
            return true;
        }

        // "card:<id>": opens the panel on that stack card, saves it as island-card-<id>.png and closes.
        double oneStart = -1; string oneId;

        bool OneCardTick(double now)
        {
            if (oneStart < 0) return false;
            double t = now - oneStart;
            lastHover = DateTime.Now.AddSeconds(2);
            if (oneId != null && oneId[0] != '+' && t > 0.7 && drawnCards != null) { stackId = oneId; stackPos.Snap(StackIndex(drawnCards)); Wake(); if (stackId == oneId) oneId = "+" + oneId; }
            if (oneId != null && oneId[0] == '+' && now - oneStart > 2.2) { DemoShot("card-" + oneId.Substring(1)); oneId = null; }
            if (now - oneStart > 2.6) { oneStart = -1; mode = Mode.Idle; lastHover = DateTime.MinValue; Wake(); }
            StartFrames();
            return true;
        }

        void DemoTick()
        {
            double now = IslandTime.Now;
            if (OneCardTick(now)) return;
            if (PopTick(now)) return;
            if (ReopenTick(now)) return;
            if (ProbeTick(now)) return;
            if (CornerTick(now)) return;
            if (TimerTestTick(now)) return;
            if (tourStep >= 0) { TourTick(now); return; }
#if SELFTEST
            if (rowStep >= 0) { RowTestTick(now); return; }
#endif
            if (demoStart < 0)
            {
                if (now - demoPolled < 0.5) return;
                demoPolled = now;
#if !SELFTEST
                return; // test hook: only in -SelfTest builds
#endif
                string file = Path.Combine(DemoDir, "island.trigger");
                if (!File.Exists(file)) return;
                string what = "";
                try { what = File.ReadAllText(file).Trim(); File.Delete(file); } catch { return; }
                demoDs = what == "demo100" || what == "tour100" ? 1f : 0;
                if (what.StartsWith("corners"))
                {
                    demoDs = what.EndsWith("100") ? 1f : 0;
                    demoNoRows = true; cornerStart = now; cornerStep = 0; SelectTab(0); mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30); Wake(); return;
                }
                if (what == "cards") { foreach (int pc in new[] { 100, 125, 150, 200 }) CheckCards(pc / 100f, Path.Combine(DemoDir, "island-cards" + pc + ".png")); return; }
                if (what == "calendar") { float keepDpi = IslandCfg.MonitorDpi; foreach (int pc in new[] { 100, 125, 150, 200 }) { IslandCfg.MonitorDpi = pc / 100f; IslandSheet.SaveSheet(Path.Combine(DemoDir, "island" + pc + "-calendar.png"), Ds); } IslandCfg.MonitorDpi = keepDpi; return; }
                if (what == "battery") { SaveBatteryStates(Path.Combine(DemoDir, "island-battery.png")); return; }
                if (!Enabled || mode != Mode.Idle) return;
                if (what == "expand") { StartExpandTest(); return; }
                if (what == "picker") { CheckPicker(); return; }
#if SELFTEST
                if (what == "rows") { StartRowsTest(); return; }
                if (what == "strip") { StartStripTest(); return; }
#endif
                if (what == "wheel") { StartWheelTest(); return; }
                if (what == "timer") { StartTimerTest(now); return; }
                if (what == "cctimer") { OpenTimerFromTile(); return; }
#if SELFTEST
                if (what == "typing") { StartTypingTest(); return; }
                if (what == "reminders") { StartRemindersTest(); return; }
#endif
                if (what == "siri" || what.StartsWith("siri:")) { SiriTest(what.Length > 5 ? what.Substring(5) : ""); return; }
                if (what.StartsWith("tour")) { StartTour(now); return; }
                if (what.StartsWith("card:")) { oneId = what.Substring(5); oneStart = now; SelectTab(0); mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30); Wake(); return; }
                if (what == "reopen") { SelectTab(1); tabKnown = 1; tabPos.Snap(1); reopenStart = now; mode = Mode.Panel; panelWasOpen = true; lastHover = DateTime.Now.AddSeconds(30); Wake(); return; }
                if (what == "popups") { popStart = now; popStep = 0; return; }
                if (what == "icons") { SaveIconSheet(Path.Combine(DemoDir, "island-icons.png")); return; }
                if (what == "clicks") { clickProbe = true; probeStart = now; probeAt = now + 1.5; probeCard = probePhase = 0; SelectTab(0); mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30); Wake(); return; }
#if SELFTEST
                if (what == "swiperow") { StartRowTest(now); return; }
#endif
                demoStart = now; demoStage = 0; demo = true;
                SelectTab(0); mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30);
                Wake();
                return;
            }
            double t = now - demoStart;
            lastHover = DateTime.Now.AddSeconds(2);
            if (mode != Mode.Panel) { demoStart = -1; demo = false; demoDs = 0; return; }
            // stages 1..6: three swipes there and back through the real gesture path, 0.9 s apart, 0.3 s each
            if (demoStage == 0 && demoShots == 0 && t > 1.2) { DemoShot("card0"); StackGo(1); demoShots = 1; }
            if (demoStage == 0 && demoShots == 1 && t > 1.28) { DemoShot("cardmid"); demoShots = 2; }
            if (demoStage == 0 && demoShots == 2 && t > 1.75) { StackGo(-1); demoShots = 3; }
            if (demoStage == 0 && t > 2.0) { DemoShot("tab0"); demoStage = 1; demoShots = 0; }
            if (demoStage == 8 && demoShots != 9 && t > 8.1) { DemoShot("editin"); demoShots = 9; }
            if (demoStage >= 1 && demoStage <= 6)
            {
                double s = t - 2.2 - (demoStage - 1) * 0.9;
                float dir = demoStage % 2 == 1 ? -1 : 1;
                if (s >= 0 && s < 0.3)
                {
                    if (gesture != Gesture.Tabs) { BeginTabDrag(); gesture = Gesture.Tabs; gestureVertical = false; gx = 0; gestureFrom = (float)tabPos.Value; }
                    gx = dir * (float)(s / 0.3) * 200; gestureV = dir * 700; gestureT = now;
                    StartFrames();
                    if (demoStage == 1 && demoShots == 0 && s > 0.18) { demoShots = 1; DemoShot("tabmid"); }
                }
                else if (s > 0.75) { if (demoStage == 1) DemoShot("tab1"); demoStage++; }
                else if (gesture == Gesture.Tabs) StartFrames();
            }
            if (demoStage == 7 && t > 8.0) { stackDragY = 0; if (drawnCards != null) { EnterEdit(); editDrag = null; } demoStage = 8; }
            if (demoStage == 8 && editing && editCards.Count > 1)
            {
                double d = t - 10.0; // jiggle until here, then carry the first card down one place and back
                if (d >= 0 && d < 1.6)
                {
                    if (editDrag == null) { editDrag = editLifted = editCards[0]; }
                    editDragY = editTop + 4 + (float)(Math.Sin(Math.Min(1, d / 1.6) * Math.PI) * EditPitch * 1.2);
                    StartFrames();
                }
                else if (d >= 1.6 && editDrag != null) EditDrop();
                if (d < 2.6) return;
            }
            if (demoStage == 8 && t > 12.6) { DemoShot("edit"); if (editing) OpenGallery(); demoStage = 9; }
            if (demoStage == 9 && t > 14.2) { DemoShot("gallery"); ScrollEdit(200); StartFrames(); demoStage = 10; }
            if (demoStage == 10 && t > 15.2) { DemoShot("gallery2"); if (gallery) CloseGallery(editScrollKept); demoStage = 11; }
            if (demoStage == 11 && t > 16.4) { CloseEdit(); demoStage = 12; }
            if (demoStage == 12 && t > 17.6) { mode = Mode.Idle; lastHover = DateTime.MinValue; demoStart = -1; demo = false; demoDs = 0; Wake(); }
        }
    }
}
