// The user's tab bar: which tabs show and in what order, the default one, and the tabs that show stack cards.
// Settings (dock.txt): island-tabbar, island-tabs (keys in order, "-" = hidden), island-tab-default, island-tab-labels.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;

namespace MacDock
{
    static class IslandTabCfg
    {
        const string ListKey = "island-tabs";
        public static readonly string[] Keys = { "alerts", "clipboard", "timer", "files", "apps", "nowplaying", "weather", "calendar", "stopwatch", "activity", "battery", "note", "controls", "worldclock" };
        static readonly string[] Names = { "Alerts", "Clipboard", "Focus", "Files", "Apps", "Playing", "Weather", "Calendar", "Timers", "Activity", "Battery", "Note", "Controls", "Clock" };
        const int Standard = 5; // the first ones show until the user chooses

        public static bool BarOn { get { return SetCfg.GetBool("island-tabbar", true); } }
        public static bool Labels { get { return SetCfg.GetBool("island-tab-labels", true); } }
        public static string Name(string key) { int i = Array.IndexOf(Keys, key); return i < 0 ? key : Names[i]; }

        // Every tab in the saved order; ones the saved list doesn't name go to the end, hidden.
        public static List<KeyValuePair<string, bool>> All()
        {
            var l = new List<KeyValuePair<string, bool>>();
            string saved = SetCfg.Get(ListKey);
            if (saved != null)
                foreach (string raw in saved.Split(','))
                {
                    string t = raw.Trim(), key = t.TrimStart('-');
                    if (Array.IndexOf(Keys, key) >= 0 && !l.Exists(p => p.Key == key)) l.Add(new KeyValuePair<string, bool>(key, t == key));
                }
            for (int i = 0; i < Keys.Length; i++)
                if (!l.Exists(p => p.Key == Keys[i])) l.Add(new KeyValuePair<string, bool>(Keys[i], saved == null && i < Standard));
            return l;
        }

        static void Put(IEnumerable<KeyValuePair<string, bool>> l)
        {
            SetCfg.Set(ListKey, string.Join(",", l.Select(p => (p.Value ? "" : "-") + p.Key).ToArray()), false);
        }

        public static bool Shown(string key) { return All().Exists(p => p.Key == key && p.Value); }
        public static void SetShown(string key, bool on) { Put(All().Select(p => p.Key == key ? new KeyValuePair<string, bool>(key, on) : p).ToList()); }
        public static void Save(List<string> order) { var all = All(); Put(order.Select(k => new KeyValuePair<string, bool>(k, all.Exists(p => p.Key == k && p.Value))).ToList()); }
        public static void Reset() { SetCfg.Set(ListKey, null, false); SetCfg.Set("island-tab-default", null, false); }

        // The tab a newly opened panel starts on; null: whichever was used last.
        public static string Default { get { return BarOn && !SetCfg.GetBool("island-open-alerts", true) ? null : SetCfg.Get("island-tab-default") ?? "alerts"; } }

        public static void SetDefault(string key)
        {
            SetCfg.SetBool("island-open-alerts", key != null);
            SetCfg.Set("island-tab-default", key, false);
        }
    }

    sealed partial class IslandForm
    {
        string cardTab;         // a tab made of stack cards, when none of the four older tab flags is set
        string strayTab;        // on screen without being in the bar (files being dropped, a hidden default)
        List<string> tabList;
        string tabListKey;

        string CurrentTab { get { return clipTab ? "clipboard" : focusTab ? "timer" : shelfTab ? "files" : appsTab && AppsTabOn ? "apps" : cardTab ?? "alerts"; } }

        bool TabAvailable(string key) { return key == "files" ? ShelfOn : key != "apps" || AppsTabOn; }

        // The tabs the bar offers (the default tab alone while the bar is off).
        List<string> ListedTabs()
        {
            string key = SetCfg.Version + "|" + SetCfg.Get("island-tabs") + "|" + IslandTabCfg.BarOn + SetCfg.Get("island-tab-default") + "|" + ShelfOn + AppsTabOn;
            if (key == tabListKey) return tabList;
            var l = new List<string>();
            if (IslandTabCfg.BarOn) { foreach (var p in IslandTabCfg.All()) if (p.Value && TabAvailable(p.Key)) l.Add(p.Key); }
            else { string d = IslandTabCfg.Default; if (d != null && TabAvailable(d)) l.Add(d); }
            if (l.Count == 0) l.Add("alerts");
            tabListKey = key;
            return tabList = l;
        }

        List<string> BarTabs()
        {
            List<string> l = ListedTabs();
            if (!pageLayer && !tabMoving) strayTab = l.Contains(CurrentTab) ? null : CurrentTab;
            if (strayTab == null || l.Contains(strayTab)) return l;
            return new List<string>(l) { strayTab };
        }

        void SelectKey(string key)
        {
            clipTab = key == "clipboard"; focusTab = key == "timer"; shelfTab = key == "files"; appsTab = key == "apps";
            cardTab = key == "alerts" || clipTab || focusTab || shelfTab || appsTab ? null : key;
        }

        // A stack card that is in view, on the stack or on its own tab.
        bool CardOnScreen(string id) { return (HomeTab && CardCurrent(id)) || (cardTab != null && CurrentTab == cardTab && TabCards(cardTab).Contains(id)); }

        static string[] TabCards(string tab)
        {
            switch (tab)
            {
                case "nowplaying": return new[] { "media" };
                case "weather": return new[] { "weather", "sun" };
                case "calendar": return new[] { "calendar", "month" };
                case "stopwatch": return new[] { "multitimer", "liveactivity" };
                case "activity": return new[] { "system", "network" };
                case "battery": return new[] { "battery", "screentime" };
                case "note": return new[] { "note", "reminders" };
                case "worldclock": return new[] { "worldclock", "multitimer" };
                default: return new[] { "controls", "tools" };
            }
        }

        // A card tab's body: its cards share the room, one tile each.
        void DrawCardTab(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha)
        {
            EnsureCards();
            thumbRect = scrubRect = stackRect = Rectangle.Empty;
            List<IIslandCard> all = IslandStack.Registered(), l = new List<IIslandCard>();
            foreach (string id in TabCards(cardTab))
            {
                IIslandCard card = all.Find(c => c.Id == id);
                try { if (card != null && card.Visible) l.Add(card); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            // The tab's main card is missing: say why, with the way to get it.
            string says = null, button = null; Action act = null;
            if (cardTab == "nowplaying" && !MediaCardOn) { says = "Now Playing is off"; button = "Turn on"; act = () => SetCfg.SetBool("island-media", true); }
            else if (cardTab == "nowplaying" && Feed.Media == null) { l.Clear(); says = "Nothing is playing"; button = "Play music"; act = MediaFeed.TogglePlayPause; }
            else if (cardTab == "calendar" && (!CalendarOn || !CalendarFeed.HasSource)) { says = CalendarOn ? "No calendar added yet" : "Next meeting is off"; button = "Set up"; act = () => { mode = Mode.Idle; SettingsForm.ShowSettings("island-widgets"); }; }
            else if (cardTab == "stopwatch" && !MultiTimerOn) { says = "Timers are off"; button = "Turn on"; act = () => { SetCfg.SetBool("island-timer", true); SetCfg.SetBool("island-multitimer", true); }; }
            else if (cardTab == "weather" && !WeatherOn) { says = "Weather is off"; button = "Turn on"; act = () => SetCfg.SetBool("island-weather", true); }
            else if (cardTab == "controls" && !ControlsOn) { says = "Controls are off"; button = "Turn on"; act = () => SetCfg.SetBool("island-controls", true); }
            else if (cardTab == "activity") { button = "Open Task Manager"; act = () => { mode = Mode.Idle; LaunchData.Open("taskmgr.exe"); }; }

            int gap = IslandTheme.CardInset, foot = button == null ? 0 : (int)(34 * Ds) + gap, parts = l.Count + (says != null ? 1 : 0);
            float left = pill.Left + gap - (float)gestureX.Value, w = pill.Width - 2 * gap, top = pill.Top + y;
            float h = (BodyH - 2 - foot - gap * (Math.Max(1, parts) - 1)) / (float)Math.Max(1, parts);
            if (parts > 1 && h > IslandCfg.CardSlot(Ds)) // two cards keep the stack's tile shape, centred
            {
                top += (h - IslandCfg.CardSlot(Ds)) * parts / 2f;
                h = IslandCfg.CardSlot(Ds);
            }
            Point cur = PointToClient(System.Windows.Forms.Cursor.Position);
            var mid = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            if (says != null)
            {
                var tile = new RectangleF(left, top, w, h);
                DrawTile(g, tile, alpha);
                g.DrawStringAA(says, bodyFont, gray, tile, mid);
                top += h + gap;
            }
            foreach (IIslandCard card in l)
            {
                var tile = new RectangleF(left, top, w, h);
                DrawTile(g, tile, alpha);
                DrawTint(g, tile, card.Id, alpha);
                if (card == l[0]) cardTile = tile;
                inTile = true;
                using (var wb = new SolidBrush(A(Color.White, alpha)))
                using (var gb = new SolidBrush(A(Color.FromArgb(150, 255, 255, 255), alpha)))
                {
                    var c = new IslandCardContext { G = g, Scale = Ds, Alpha = alpha, White = wb, Gray = gb, Cursor = cur, AddHit = (rc, click) => hits.Add(new Hit { Rect = rc, Click = click }) };
                    try { DrawOnTile(card, c, tile, 0); }
                    catch (Exception ex) { Program.Log("Island tab card " + card.Id + ": " + ex.Message); }
                }
                inTile = false;
                ExpandTap(card.Id, tile);
                top += h + gap;
            }
            if (button == null) return;
            float bw = g.MeasureString(button, nameFont).Width + 32 * Ds, bh = 30 * Ds;
            var on = new Rectangle((int)(pill.Left + (pill.Width - bw) / 2), (int)(pill.Top + y + BodyH - 2 - bh - 2), (int)bw, (int)bh);
            hits.Add(new Hit { Rect = on, Click = act });
            using (var path = Layered.RoundedRect(on, on.Height / 2))
            using (var fill = new SolidBrush(A(!PressFx.On && on.Contains(cur) ? IslandTheme.PillActive : IslandTheme.PillFill, alpha)))
            using (var hair = new Pen(A(IslandTheme.Rim, alpha), 1f))
            { g.FillPath(fill, path); if (!GlassRim.Around(g, on, on.Height / 2f, alpha / 255f * GlassRim.Soft)) g.DrawPath(hair, path); }
            g.DrawStringAA(button, nameFont, white, on, mid);
        }
    }

    sealed partial class SettingsForm
    {
        void IslandTabBarSettings()
        {
            Head("Tab bar");
            SetCard c = NewCard();
            Action<string, bool> flag = (key, v) => { SetCfg.SetBool(key, v); IslandForm.RefreshSize(); };
            Toggle(c, "Show the tab bar", IslandTabCfg.BarOn, v => flag("island-tabbar", v));
            Toggle(c, "Label on the selected tab", IslandTabCfg.Labels, v => flag("island-tab-labels", v));
            Toggle(c, "Clock card in the Smart Stack", IslandCardOrder.Shown("worldclock"), v => { IslandCardOrder.SetShown("worldclock", v); IslandForm.RefreshSize(); });
            Toggle(c, "Quick note button", SetCfg.GetBool("island-note-pill", true), v => flag("island-note-pill", v));
            var keys = new List<string> { null };
            var names = new List<string> { "Last used" };
            foreach (var p in IslandTabCfg.All()) { keys.Add(p.Key); names.Add(IslandTabCfg.Name(p.Key)); }
            string d = SetCfg.GetBool("island-open-alerts", true) ? SetCfg.Get("island-tab-default") ?? "alerts" : null;
            PickerRow(c, "Open on", names.ToArray(), Math.Max(0, keys.IndexOf(d)), i => { IslandTabCfg.SetDefault(keys[i]); return true; }, "Couldn't save");
            var list = new CardOrderList(IslandTabCfg.All().Select(p => p.Key).ToList(), IslandTabCfg.Name, IslandTabCfg.Shown,
                (key, v) => { IslandTabCfg.SetShown(key, v); IslandForm.RefreshSize(); },
                order => { IslandTabCfg.Save(order); IslandForm.RefreshSize(); }) { Tag = "card-order" };
            Add(list);
            c = NewCard();
            Link(c, "Reset tabs", null, () => { IslandTabCfg.Reset(); IslandForm.RefreshSize(); BuildPage(current); });
            Note("Drag tabs or use the arrows; a switch hides a tab.");
        }
    }
}
