// Control Center helpers: brightness (WMI, laptop panels) and dark mode (registry + broadcast).
// Wi-Fi and Bluetooth radios live in DeviceFeed (Devices.cs).

using System;
using System.Management;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    static class Brightness
    {
        static readonly object gate = new object();
        static int wanted = -1;
        static bool running;

        // Main brightness 0..100: the built-in panel, else the first DDC/CI monitor, else -1. Background callers only.
        public static int Get()
        {
            int panel = GetInternal();
            return panel >= 0 ? panel : Displays.MainExternal();
        }

        public static void SetLatest(int percent) { Displays.SetMain(percent); }

        // Built-in panel brightness, or -1 when Windows exposes none (most desktop monitors).
        public static int GetInternal()
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                foreach (ManagementObject o in s.Get())
                    return Convert.ToInt32(o["CurrentBrightness"]);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return -1;
        }

        static void Set(int percent)
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods"))
                foreach (ManagementObject o in s.Get())
                    o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)percent });
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Drags arrive faster than WMI answers, so only the newest value is kept and sent.
        public static void SetInternal(int percent)
        {
            lock (gate)
            {
                wanted = percent;
                if (running) return;
                running = true;
            }
            Task.Run(() =>
            {
                while (true)
                {
                    int v;
                    lock (gate)
                    {
                        v = wanted;
                        wanted = -1;
                        if (v < 0) { running = false; return; }
                    }
                    Set(v);
                }
            });
        }
    }

    // Night Light has no public API. Its switch is read from an undocumented registry value: a 43-byte blob with
    // byte 18 = 0x15 when on, a 41-byte blob with byte 18 = 0x13 when off. Changes go through SettingHandler. A
    // Windows update could change that format; IsOn() then returns null and the tile falls back to opening Settings.
    static class NightLight
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

        static byte[] Read()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                    return k == null ? null : k.GetValue("Data") as byte[];
            }
            catch { return null; }
        }

        public static bool? IsOn()
        {
            byte[] d = Read();
            if (d == null || d.Length < 41) return null;
            if (d[18] == 0x15 && d.Length >= 43) return true;
            if (d[18] == 0x13) return false;
            return null;
        }

        // Strength lives in the settings blob as a varint-like colour temperature after the 0xCF 0x28 marker:
        // kelvin = (b0 - 0x80) / 2 + b1 * 64. Returns 0..100 (6500 K = 0, 1200 K = 100) or -1 when the blob isn't recognised.
        const string CurrentKey = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\";
        // Fallback for display only: the Strength slider writes the default copy; the per-device copy can lag behind.
        static readonly string[] SettingsPaths =
        {
            CurrentKey + @"default$windows.data.bluelightreduction.settings\windows.data.bluelightreduction.settings",
            CurrentKey + @"{31b4860e-ad92-48c8-929d-2808e44c7525}$windows.data.bluelightreduction.settingsperdevice\windows.data.bluelightreduction.settingsperdevice"
        };

        static int TempIndex(byte[] d)
        {
            if (d == null) return -1;
            for (int i = 0; i + 3 < d.Length; i++)
                if (d[i] == 0xCF && d[i + 1] == 0x28 && (d[i + 2] & 0x80) != 0 && d[i + 3] < 0x80) return i + 2;
            return -1;
        }

        public static int Strength()
        {
            return lastSet >= 0 ? lastSet : StrengthFromRegistry();
        }

        // The real value is re-read from Windows, in the background, each time the panel opens (not during a drag).
        public static bool NeedsRead { get { lock (sGate) return !sRunning; } }
        public static void ReadActual()
        {
            lock (hGate)
            {
                try
                {
                    int v = SettingHandler.Strength.GetNumber();
                    lock (sGate) if (!sRunning) lastSet = v;
                }
                catch (Exception e) { Log("read: " + e.Message); SettingHandler.Strength.Reset(); }
            }
        }

        static int StrengthFromRegistry()
        {
            try
            {
                byte[] d;
                d = null;
                int i = -1;
                foreach (string path in SettingsPaths)
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(path)) d = k == null ? null : k.GetValue("Data") as byte[];
                    i = TempIndex(d);
                    if (i >= 0) break;
                }
                if (i < 0) return -1;
                int kelvin = (d[i] - 0x80) / 2 + d[i + 1] * 64;
                kelvin = Math.Max(1200, Math.Min(6500, kelvin));
                return (int)Math.Round((6500 - kelvin) * 100.0 / 5300);
            }
            catch { return -1; }
        }

        static readonly object sGate = new object();
        static readonly object hGate = new object();
        static int sWanted = -1;
        static bool sRunning;
        static int lastSet = -1;

        // Drags are collapsed: the newest value wins. A value that fails is retried until it sticks or a newer one replaces it.
        // As in Windows Settings, the values are sent with the handler in "dragging" (live preview) mode, which is what makes
        // the screen follow; the mode ends once no new value has arrived for a second, so the last one has been applied.
        public static void SetStrengthLatest(int pct)
        {
            lock (sGate) { lastSet = pct; sWanted = pct; if (sRunning) return; sRunning = true; }
            Task.Run(() =>
            {
                int failed = 0, sent = -1;
                bool dragging = false;
                var quiet = new System.Diagnostics.Stopwatch();
                while (true)
                {
                    int v;
                    lock (sGate)
                    {
                        v = sWanted;
                        sWanted = -1;
                        if (v < 0 && !dragging) { sRunning = false; return; }
                    }
                    if (v < 0)
                    {
                        if (quiet.ElapsedMilliseconds >= 1000)
                        {
                            dragging = false;
                            try { lock (hGate) SettingHandler.Strength.SetDragging(false); Log("set " + sent + " applied"); }
                            catch (Exception e) { Log("end preview failed: " + e.Message); lock (hGate) SettingHandler.Strength.Reset(); }
                        }
                        else System.Threading.Thread.Sleep(30);
                        continue;
                    }
                    try
                    {
                        lock (hGate)
                        {
                            if (!dragging) { SettingHandler.Strength.SetDragging(true); dragging = true; }
                            SettingHandler.Strength.SetNumber(v);
                        }
                        sent = v;
                        quiet.Restart();
                        failed = 0;
                    }
                    catch (Exception e)
                    {
                        Log("set " + v + " failed: " + e.Message);
                        dragging = false;
                        lock (hGate) SettingHandler.Strength.Reset();
                        lock (sGate)
                        {
                            if (++failed < 5) { if (sWanted < 0) sWanted = v; }
                            else { failed = 0; if (sWanted < 0) lastSet = -1; }
                        }
                        System.Threading.Thread.Sleep(200);
                    }
                    System.Threading.Thread.Sleep(30);
                }
            });
        }

        static void Log(string m)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "nightlight.log"), DateTime.Now.ToString("HH:mm:ss ") + m + "\r\n"); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // Switched through Windows' own handler: a hand-written registry blob keeps its old timestamp, so Windows
        // never applies it to the screen. Waits (up to 3 s) for the stored switch to follow.
        public static bool Set(bool on)
        {
            lock (hGate)
            {
                try
                {
                    SettingHandler.Switch.SetBoolean(on);
                    for (int i = 0; i < 60 && IsOn() != on; i++) System.Threading.Thread.Sleep(50);
                    bool done = IsOn() == on;
                    Log("switch " + (on ? "on" : "off") + (done ? "" : " not confirmed"));
                    return done;
                }
                catch (Exception e) { Log("switch failed: " + e.Message); SettingHandler.Switch.Reset(); return false; }
            }
        }
    }

    // Do Not Disturb: Windows 11 stores it as NOC_GLOBAL_SETTING_TOASTS_ENABLED (0 = notification banners off).
    static class DoNotDisturb
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
        const string Name = "NOC_GLOBAL_SETTING_TOASTS_ENABLED";

        public static bool IsOn()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    object v = k == null ? null : k.GetValue(Name);
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                    k.SetValue(Name, on ? 0 : 1, RegistryValueKind.DWord);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }

    static class DarkMode
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        public static bool IsOn()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        // Writes the app and system theme values, then tells running apps the colour set changed.
        public static void Set(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    k.SetValue("AppsUseLightTheme", on ? 0 : 1, RegistryValueKind.DWord);
                    k.SetValue("SystemUsesLightTheme", on ? 0 : 1, RegistryValueKind.DWord);
                }
                // The dock switches first (cross-faded), then other apps are told.
                Form dock = DockForm.Instance;
                if (dock != null && dock.IsHandleCreated) dock.BeginInvoke(new Action(() => ThemeFade.Switch(!on)));
                else Theme.Light = !on;
                UIntPtr ignored;
                SendMessageTimeout((IntPtr)0xffff, 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 1000, out ignored);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
    }
}
