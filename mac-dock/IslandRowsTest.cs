// Test ("rows" in scratch\island.trigger): shows two rows for a moment, swipes each row through the island's own mouse
// handlers, checks that only that row moved, taps a card on it open and back, saves a picture and restores the setting.
// No input is sent to Windows.

using System;
using System.Drawing;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        System.Windows.Forms.Timer rowsTimer;
        int rowsStep;
        string rowsWas, rowsBefore, rowsReport;
        string[] rowsFronts;

        void StartRowsTest()
        {
            if (rowsTimer != null && rowsTimer.Enabled) return; // a second start would save the test value as the one to restore
            rowsWas = SetCfg.Get("island-rows");
            rowsStep = 0; rowsReport = "";
            IslandSheet.TestMode = true;
            if (rowsTimer == null) { rowsTimer = new System.Windows.Forms.Timer { Interval = 900 }; rowsTimer.Tick += (s, e) => RowsTestTick(); }
            SettingsForm.ShowSettings("island-widgets");
            rowsTimer.Start();
        }


        // Opens the "Widget rows" picker with a click and chooses an entry in its list, as a user does.
        bool PickRows(int index)
        {
            Control picker = SettingsForm.TestRowPicker();
            if (picker == null) return false;
            InvokeOnClick(picker, EventArgs.Empty);
            SetPopup list = SetPopup.Current;
            if (list == null) return false;
            for (int i = 0; i < IslandStackRows.Max; i++) list.Key(Keys.Up);
            for (int i = 0; i < index; i++) list.Key(Keys.Down);
            return list.Key(Keys.Enter);
        }

        string PickerShows() { Control p = SettingsForm.TestRowPicker(); return p == null ? "none" : (SettingsForm.TestPickerIndex(p) + 1).ToString(); }

        void RowsTestTick()
        {
            try
            {
                int step = rowsStep++;
                if (step == 2) { rowsReport = "picker before=" + PickerShows() + " pick 6=" + (PickRows(5) ? "ok" : "FAIL"); return; }
                if (step == 4)
                {
                    rowsReport += "; saved=" + (SetCfg.Get("island-rows") ?? "none") + " picker shows=" + PickerShows();
                    SettingsForm.CloseForTest();
                    SelectTab(0); mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30); Wake();
                    return;
                }
                if (step < 6) return;
                mode = Mode.Panel; lastHover = DateTime.Now.AddSeconds(30);
                if (step == 6) { Wake(); return; }
                if (step == 7)
                {
                    rowsReport += "; rows fit=" + IslandStackRows.Limit + " filled=" + FilledRows().Count + " panel=" + PanelHeight() + " canvas=" + CanvasH;
                    DemoShot("rows");
                    return;
                }
                int row = (step - 8) / 6, part = (step - 8) % 6;
                if (row < IslandStackRows.Count)
                {
                    if (part == 0)
                    {
                        rowsFronts = new string[IslandStackRows.Count];
                        for (int i = 0; i < rowsFronts.Length; i++) rowsFronts[i] = Front(i);
                        Rectangle r = OnRow(row, () => stackRect);
                        var from = new Point(r.Left + r.Width / 2, r.Top + 8);
                        OnMouseDown(TestMouse(from, MouseButtons.Left));
                        for (int k = 1; k <= 6; k++) OnMouseMove(TestMouse(new Point(from.X, from.Y - 14 * k), MouseButtons.Left));
                        OnMouseUp(TestMouse(new Point(from.X, from.Y - 84), MouseButtons.Left));
                    }
                    else if (part == 1)
                    {
                        bool own = Front(row) != rowsFronts[row], others = true;
                        for (int i = 0; i < rowsFronts.Length; i++) if (i != row && Front(i) != rowsFronts[i]) others = false;
                        rowsReport += "; row " + (row + 1) + " swipe=" + (own && others ? "ok" : "FAIL(own moved " + own + ", others kept " + others + ")");
                    }
                    else if (part == 2)
                    {
                        string id = Front(row);
                        Rectangle r = OnRow(row, () => stackRect);
                        expandHit = null;
                        foreach (Hit h in hits) if (h.Expands == id && r.Contains(h.Rect.Location)) { expandHit = h; break; }
                        rowsReport += " tap " + id + "=" + (TestTap() && IslandSheet.IsOpen ? "ok" : "FAIL");
                        rowsBefore = id;
                    }
                    else if (part == 3 && IslandSheet.IsOpen) IslandSheet.TestEscape(); // parts 4 and 5 let it close and the stack settle
                    else if (part == 5) rowsReport += " back=" + (!IslandSheet.IsOpen && Front(row) == rowsBefore ? "ok" : "FAIL");
                    return;
                }
                // back to what it was, through the same picker
                int end = 8 + 6 * IslandStackRows.Count;
                if (step == end) { mode = Mode.Idle; lastHover = DateTime.MinValue; SettingsForm.ShowSettings("island-widgets"); return; }
                if (step < end + 2) return;
                if (step == end + 2) { int was; PickRows(int.TryParse(rowsWas, out was) ? was - 1 : 0); return; }
                if (step < end + 4) return;
                rowsReport += "; restored via picker=" + (SetCfg.Get("island-rows") ?? "default") + " shows " + PickerShows();
                RowsTestEnd();
            }
            catch (Exception ex) { rowsReport += "; error " + ex.Message; RowsTestEnd(); }
        }

        void RowsTestEnd()
        {
            rowsTimer.Stop();
            IslandSheet.TestMode = false;
            SettingsForm.CloseForTest();
            UseRow(0);
            SetCfg.Set("island-rows", rowsWas, false);
            Program.Log("Island rows test: " + rowsReport);
            mode = Mode.Idle; lastHover = DateTime.MinValue; Wake();
        }
    }
}
