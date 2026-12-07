// Test (scratch\island.trigger containing "swiperow"): two stand-in notifications, one swipe that springs back and one
// that removes the row, with frames saved as scratch\island-row*.png. No input is sent; real notifications are untouched.

using System;
using System.Collections.Generic;

namespace MacDock
{
    sealed partial class IslandForm
    {
        double rowAt;

        void StartRowTest(double now)
        {
            demoRows = new List<NotificationInfo>
            {
                new NotificationInfo { Id = -1, App = "Test", Title = "First test notification", Body = "Swipe me away", Time = DateTime.Now },
                new NotificationInfo { Id = -2, App = "Test2", Title = "Second test notification", Body = "I glide up", Time = DateTime.Now }
            };
            rowStep = 0; rowAt = now; demo = true;
            SelectTab(0); mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30);
            Wake();
        }

        void EndRowTest()
        {
            rowStep = -1; demo = false; demoRows = null; swipeN = null; swipeDown = swipeDragging = false; swipeX.Snap(0);
            Wake();
        }

        // Drags the first row to "to" over 0.3 s, then lets go without a flick.
        bool RowDrag(double t, float to, string shot)
        {
            if (swipeN == null)
            {
                if (rowRects.Count == 0) return false;
                swipeN = rowRects[0].N; swipeIndex = 0; swipeRowW = rowRects[0].Rect.Width;
                swipeDown = swipeDragging = true; swipeOut = swipeWheel = false;
            }
            swipeX.Value = to * Math.Min(1, t / 0.3); swipeX.Velocity = 0; swipeFlick = 0;
            Wake();
            if (t < 0.4) return false;
            DemoShot(shot);
            ReleaseSwipe();
            return true;
        }

        void RowTestTick(double now)
        {
            double t = now - rowAt;
            lastHover = DateTime.Now.AddSeconds(2);
            if (mode != Mode.Panel) { EndRowTest(); return; }
            StartFrames();
            if (rowStep == 0 && t > 1.5) { DemoShot("row0-rest"); rowStep = 1; rowAt = now; }
            else if (rowStep == 1 && RowDrag(t, -90, "row1-drag")) { rowStep = 2; rowAt = now; }
            else if (rowStep == 2 && t > 0.06) { DemoShot("row2-springback"); rowStep = 3; }
            else if (rowStep == 3 && t > 0.8) { DemoShot("row3-home"); rowStep = 4; rowAt = now; }
            else if (rowStep == 4 && RowDrag(t, -260, "row4-past")) { rowStep = 5; rowAt = now; }
            else if (rowStep == 5 && t > 0.05) { DemoShot("row5-leaving"); rowStep = 6; }
            else if (rowStep == 6 && t > 0.2) { DemoShot("row6-glide"); rowStep = 7; }
            else if (rowStep == 7 && t > 1.0) { DemoShot("row7-done"); EndRowTest(); mode = Mode.Idle; gestureShut = true; lastHover = DateTime.MinValue; }
        }
    }
}
