// Settings > Touchpad Gestures. MacDock only reads Windows' touchpad settings; it never changes them.

using System;
using System.Collections.Generic;

namespace MacDock
{
    sealed partial class SettingsForm
    {
        // Windows' own multi-finger gestures that are switched on and would react at the same time.
        static string WindowsGestureConflicts()
        {
            var on = new List<string>();
            foreach (string[] g in new[] { new[] { "ThreeFingerSlideEnabled", "three-finger swipes" }, new[] { "FourFingerSlideEnabled", "four-finger swipes" }, new[] { "ThreeFingerTapEnabled", "the three-finger tap" } })
            {
                try
                {
                    object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", g[0], null);
                    if (v == null || (v is int && (int)v != 0)) on.Add(g[1]);
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            return string.Join(" and ", on);
        }

        void TouchpadGesturesPage()
        {
            bool pad = TouchpadReader.Present();
            Head("Touchpad gestures");
            var c = NewCard();
            Toggle(c, "macOS-style gestures", GestureActions.Enabled, v => SetCfg.SetBool("mac-gestures", v));
            Note(pad ? "Precision touchpad found. Changes apply at once."
                     : "No precision touchpad found, so gestures will not work here.");

            Head("Mission Control and desktops");
            c = NewCard();
            Switch(c, "Swipe up: Mission Control", "up");
            Switch(c, "Swipe down: App Expose", "down");
            Switch(c, "Swipe sideways: switch desktops", "sides");
            Switch(c, "Natural desktop direction", "natural");
            Switch(c, "Five fingers up: Stage Manager", "five-up");
            Note("Swipes use three or four fingers. Desktops use the count that apps below don't.");

            Head("Launchpad and desktop");
            c = NewCard();
            FingerRow(c, "Pinch: Launchpad", "pinch", "five-pinch");
            FingerRow(c, "Spread: show desktop", "spread", "five-spread");
            Note("Thumb + 3 means your thumb and three fingers.");

            Head("Swipe between apps");
            c = NewCard();
            Switch(c, "Swipe sideways between apps", "apps");
            Choice(c, "Fingers", "gesture-apps-fingers", new[] { "3", "4", "3 or 4" }, new[] { "three", "four", "both" }, 1);
            Switch(c, "Natural direction", "apps-natural");
            Switch(c, "Start again past the last app", "apps-wrap");
            Note("Apps slide with your fingers. Natural direction: they follow your fingers.");

            Head("Edge swipes");
            c = NewCard();
            int edge = !SetCfg.GetBool("gesture-edge", true) ? 0 : SetCfg.Get("gesture-edge-opens") == "control" ? 2 : 1;
            PickerRow(c, "From the right edge", new[] { "Off", "Notifications", "Control Center" }, edge, i =>
            {
                SetCfg.SetBool("gesture-edge", i != 0);
                if (i != 0) SetCfg.Set("gesture-edge-opens", i == 2 ? "control" : "notifications", false);
                return true;
            }, "Couldn't save");
            Switch(c, "From the left edge: Widgets", "edge-left");
            Note("Swipe in with two fingers.");

            Head("Point and click");
            c = NewCard();
            Switch(c, "Three-finger tap: Look up", "lookup");

            Head("Zoom and rotate");
            c = NewCard();
            Switch(c, "Zoom", "zoom");
            Switch(c, "Rotate with two fingers", "rotate");
            Note("Zoom: pinch, Ctrl+scroll or two-finger double-tap, in Quick Look pictures and Notes. Rotate: Quick Look.");

            Head("Three-finger drag");
            c = NewCard();
            Toggle(c, "Three-finger drag", SetCfg.GetBool("gesture-drag", false), v => SetCfg.SetBool("gesture-drag", v));
            Choice(c, "Pointer speed while dragging", "gesture-drag-speed", new[] { "Slow", "Normal", "Fast", "Faster" }, new[] { "slow", "normal", "fast", "faster" }, 1);
            Choice(c, "Keep dragging after lifting", "gesture-drag-hold", new[] { "Off", "0.3 s", "0.6 s", "1 s" }, new[] { "off", "short", "medium", "long" }, 1);
            Choice(c, "Drag start distance", "gesture-drag-start", new[] { "Short", "Normal", "Long" }, new[] { "short", "normal", "long" }, 1);
            Note("Drag moves windows and selects text. While on, swipes need four fingers.");

            Head("Feel");
            c = NewCard();
            string s = SetCfg.Get("gesture-sensitivity");
            PickerRow(c, "Sensitivity", new[] { "Low", "Medium", "High" }, s == "low" ? 0 : s == "high" ? 2 : 1,
                i => { SetCfg.Set("gesture-sensitivity", i == 0 ? "low" : i == 2 ? "high" : "medium", false); return true; }, "Couldn't save");

            Head("Windows gestures");
            c = NewCard();
            Link(c, "Open Windows touchpad settings", null, () => { try { System.Diagnostics.Process.Start("ms-settings:devices-touchpad"); } catch (Exception ex) { Program.Log(ex); } });
            string clash = WindowsGestureConflicts();
            Note(clash.Length == 0 ? "Only MacDock reacts to three- and four-finger gestures."
                : "Windows also reacts to " + clash + ". Set these to Nothing there.");
        }

        // One picker over two saved switches (thumb + 3 fingers, and five fingers); every combination stays reachable.
        void FingerRow(SetCard c, string label, string four, string five)
        {
            int at = (SetCfg.GetBool("gesture-" + four, true) ? 1 : 0) + (SetCfg.GetBool("gesture-" + five, true) ? 2 : 0);
            PickerRow(c, label, new[] { "Off", "Thumb + 3", "Five fingers", "Either" }, at, i =>
            {
                SetCfg.SetBool("gesture-" + four, (i & 1) != 0);
                SetCfg.SetBool("gesture-" + five, (i & 2) != 0);
                return true;
            }, "Couldn't save");
        }

        void Choice(SetCard c, string label, string key, string[] names, string[] values, int fallback)
        {
            int at = Array.IndexOf(values, SetCfg.Get(key));
            PickerRow(c, label, names, at < 0 ? fallback : at, i => { SetCfg.Set(key, values[i], false); return true; }, "Couldn't save");
        }

        void Switch(SetCard c, string label, string key)
        {
            Toggle(c, label, SetCfg.GetBool("gesture-" + key, true), v => SetCfg.SetBool("gesture-" + key, v));
        }
    }
}
