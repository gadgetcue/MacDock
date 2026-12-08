// Island device pop-ups (macOS 27 Dynamic Island: AirPods connect, low battery, audio output switch).
// Bluetooth connect / disconnect, device low battery (20% and under) and a change of the default audio output.
// Settings keys (dock.txt): island-devpop-bt, island-devpop-battery, island-devpop-audio (all on by default).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace MacDock
{
    static class DevPopCfg
    {
        public static bool Bluetooth { get { return SetCfg.GetBool("island-devpop-bt", true); } }
        public static bool Battery { get { return SetCfg.GetBool("island-devpop-battery", true); } }
        public static bool AudioOut { get { return SetCfg.GetBool("island-devpop-audio", true); } }
    }

    sealed partial class IslandForm
    {
        readonly Dictionary<ulong, bool> devBt = new Dictionary<ulong, bool>();
        readonly HashSet<string> devLow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string devAudioId;
        bool devBtSeen, devAudioSeen;
        DateTime devLast = DateTime.MinValue;

        // Called every second from the hub thread; does real work every 2 seconds.
        void DevicePopPoll()
        {
            MorePopPoll();
            if ((DateTime.Now - devLast).TotalSeconds < 2) return;
            devLast = DateTime.Now;

            if (DevPopCfg.Bluetooth)
            {
                var now = new Dictionary<ulong, bool>();
                var names = new Dictionary<ulong, string>();
                foreach (BtDevice d in BtClassic.Paired()) { now[d.Address] = d.Connected; names[d.Address] = d.Name; }
                if (devBtSeen)
                    foreach (var kv in now)
                    {
                        bool was;
                        if (!devBt.TryGetValue(kv.Key, out was)) was = false;
                        if (was == kv.Value) continue;
                        string n = Typography.Safe(names[kv.Key]);
                        BtPop(n, kv.Value);
                    }
                devBt.Clear();
                foreach (var kv in now) devBt[kv.Key] = kv.Value;
                devBtSeen = true;
            }

            if (DevPopCfg.Battery)
                foreach (DeviceBattery d in BatteryWatch.Devices)
                {
                    if (d.Percent <= 20)
                    {
                        if (devLow.Add(d.Name)) DevToast(Typography.Safe(d.Name), "Battery " + d.Percent + "%", "battery.low", Color.FromArgb(255, 69, 58));
                    }
                    else if (d.Percent > 25) devLow.Remove(d.Name);
                }

            if (DevPopCfg.AudioOut)
            {
                string def;
                var outs = Audio.Outputs(out def);
                if (def != null)
                {
                    if (devAudioSeen && devAudioId != null && def != devAudioId)
                        foreach (var kv in outs)
                            if (kv.Key == def) { DevToast(Typography.Safe(kv.Value), "Audio output", "speakerwave", Color.FromArgb(48, 209, 88)); break; }
                    devAudioId = def;
                    devAudioSeen = true;
                }
            }
        }

        void DevToast(string text, string sub, string glyph, Color color)
        {
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                BeginInvoke((Action)delegate { ActionToast(text, sub, glyph, color, 3.5); });
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }

    sealed partial class SettingsForm
    {
        void DevicePopSettings()
        {
            Head("Device pop-ups");
            SetCard c = NewCard();
            HubToggle(c, "Bluetooth connect and disconnect", "island-devpop-bt", true);
            HubToggle(c, "Low battery on devices", "island-devpop-battery", true);
            HubToggle(c, "Audio output switched", "island-devpop-audio", true);
            HubToggle(c, "Bluetooth pairing requests", "island-btpair", true);
            HubToggle(c, "Device battery levels", "island-battery", true);
            Note("Pops open for new devices, low batteries and audio changes.");
            MorePopupSettings();
        }
    }
}
