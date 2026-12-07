// More island pop-ups: Wi-Fi, VPN, airplane mode, microphone mute, USB devices, drives, Windows screenshots,
// screen recording, full battery, keyboard layout, Now Playing track change, and a battery ring for Bluetooth devices.
// Public APIs only: window messages, .NET network events, a folder watcher and registry reads. No hooks, no processes.
// Settings keys (dock.txt): island-pop-<name>, all on by default.
// Test hook: write a pop-up name to scratch\popup.trigger; it is shown and saved as scratch\island-more-<name>.png.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    static class MorePopCfg
    {
        public static bool On(string name) { return SetCfg.GetBool("island-pop-" + name, true); }
    }

    // Hidden top-level window: drive broadcasts arrive by themselves, USB devices after registering. UI thread only.
    sealed class DeviceChangeWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, ref Filter filter, int flags);
        [DllImport("user32.dll")] static extern bool UnregisterDeviceNotification(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        struct Filter { public int Size, DeviceType, Reserved; public Guid Class; public short Name; }

        IntPtr cookie;
        public Action Volumes;               // a volume arrived or left
        public Action<int, StorageDrive> Handled;
        public readonly Dictionary<IntPtr, StorageDrive> Watching = new Dictionary<IntPtr, StorageDrive>();

        [StructLayout(LayoutKind.Sequential)]
        struct HandleFilter { public int Size, DeviceType, Reserved; public IntPtr Handle, Notify; public Guid Event; public int NameOffset; public byte Data; }
        [DllImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW")] static extern IntPtr RegisterHandle(IntPtr recipient, ref HandleFilter filter, int flags);

        public IntPtr Watch(IntPtr handle)
        {
            var f = new HandleFilter { DeviceType = 6, Handle = handle };
            f.Size = Marshal.SizeOf(typeof(HandleFilter));
            return RegisterHandle(Handle, ref f, 0);
        }

        public void Unwatch(IntPtr notification) { UnregisterDeviceNotification(notification); }

        public Action<bool, string> Usb;     // arrived, interface path

        public DeviceChangeWindow()
        {
            CreateHandle(new CreateParams { Caption = "MacDockDeviceWatch" });
            var f = new Filter { DeviceType = 5, Class = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED") }; // USB device interface
            f.Size = Marshal.SizeOf(typeof(Filter));
            cookie = RegisterDeviceNotificationW(Handle, ref f, 0);
        }

        protected override void WndProc(ref Message m)
        {
            int e = m.Msg == 0x0219 ? (int)(m.WParam.ToInt64() & 0xFFFF) : 0;
            if (e != 0 && m.LParam != IntPtr.Zero)
                try
                {
                    int type = Marshal.ReadInt32(m.LParam, 4);
                    bool moved = e == 0x8000 || e == 0x8004;
                    if (type == 2 && moved && Volumes != null) Volumes();
                    else if (type == 5 && moved && Usb != null) Usb(e == 0x8000, Marshal.PtrToStringUni(IntPtr.Add(m.LParam, 28)));
                    else if (type == 6 && Handled != null)
                    {
                        var f = (HandleFilter)Marshal.PtrToStructure(m.LParam, typeof(HandleFilter));
                        // A custom event matters only when it is the volume lock.
                        if (e == 0x8006 && f.Event != new Guid("50708874-C9AF-11D1-8FEF-00A0C9A06D32")) e = 0;
                        StorageDrive s;
                        if (e != 0 && Watching.TryGetValue(f.Handle, out s)) Handled(e, s);
                        if (e == 0x8001) m.Result = new IntPtr(1); // yes, it may go
                    }
                }
                catch (Exception ex) { Program.Log("Device change: " + ex.Message); }
            if (e == 0x8001) { m.Result = new IntPtr(1); return; }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (cookie != IntPtr.Zero) UnregisterDeviceNotification(cookie);
            cookie = IntPtr.Zero;
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    sealed partial class IslandForm
    {
        const int ToastRing = 42;
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(int thread);

        static readonly Color PopBlue = Color.FromArgb(10, 132, 255), PopGreen = Color.FromArgb(48, 209, 88),
            PopRed = Color.FromArgb(255, 69, 58), PopOrange = Color.FromArgb(255, 159, 10), PopGrey = Color.FromArgb(142, 142, 147);

        bool moreStarted, moreSeen;
        volatile bool netDirty = true;
        string netWifi, netVpn;                 // null: not connected
        int ringPct;
        int lastAir = -1, lastMicMute = -1, lastRec = -1, lastFull = -1;
        long lastLayout;
        string lastTrack;
        DateTime airAt = DateTime.MinValue;
        DeviceChangeWindow deviceWindow;
        readonly List<FileSystemWatcher> shotWatchers = new List<FileSystemWatcher>();
        string pendingBt;
        DateTime pendingBtAt;

        // ---------- polling (hub thread, once a second) ----------

        void MorePopPoll()
        {
            if (!moreStarted) StartMorePops();
            PopTrigger();
            // Each check is isolated: one failing never stops the others.
            try { CheckAirplane(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckNetwork(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckMicMute(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckRecordingPop(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckFull(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckLoad(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }  try { CheckSports(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckLayout(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckTrack(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckPendingBt(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try { CheckDrives(); } catch (Exception e) { Program.Log("Storage scan: " + e.Message); }
            moreSeen = true;
        }

        void StartMorePops()
        {
            moreStarted = true;
            NetworkChange.NetworkAddressChanged += delegate { netDirty = true; };
            NetworkChange.NetworkAvailabilityChanged += delegate { netDirty = true; };
            OnUi(delegate
            {
                deviceWindow = new DeviceChangeWindow { Volumes = delegate { drivesDirty = true; }, Handled = OnDriveHandle, Usb = OnUsb };
                Disposed += delegate { deviceWindow.Dispose(); foreach (var w in shotWatchers) w.Dispose(); };
                WatchScreenshots();
            });
        }

        void OnUi(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // One line: the title and the detail share the pill, so both are trimmed to fit side by side.
        void MorePop(string title, string sub, string glyph, Color color, double seconds = 3, Action click = null)
        {
            sub = Typography.Safe(sub ?? "");
            title = Typography.Safe(title ?? "");
            OnUi(delegate { ShowToast(title, sub, color, ToastAction, -1, seconds, glyph, click); });
        }

        void CheckAirplane()
        {
            int now = -1;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\RadioManagement\SystemRadioState"))
                if (k != null) { object v = k.GetValue(""); if (v is int) now = (int)v; }
            if (now < 0) return;
            if (lastAir >= 0 && now != lastAir)
            {
                airAt = DateTime.Now;
                if (MorePopCfg.On("airplane")) MorePop("Airplane Mode", now == 1 ? "On" : "Off", "airplane", now == 1 ? PopOrange : PopGrey);
            }
            lastAir = now;
        }

        static readonly Regex VpnName = new Regex(@"vpn|wireguard|wintun|tap-windows|openvpn|tailscale|nordlynx|anyconnect|fortinet|cloudflare warp", RegexOptions.IgnoreCase);

        void CheckNetwork()
        {
            if (!netDirty) return;
            netDirty = false;
            string wifi = null, vpn = null;
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (n.NetworkInterfaceType == NetworkInterfaceType.Ppp || VpnName.IsMatch(n.Name + " " + n.Description)) vpn = n.Name;
                else if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && n.Description.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) < 0) wifi = n.Name;
            }
            if (wifi != null)
            {
                string ssid = null;
                foreach (WifiNetwork w in Wifi.Scan()) if (w.Connected) { ssid = w.Name; break; }
                wifi = ssid ?? netWifi ?? "";
            }
            bool quiet = (DateTime.Now - airAt).TotalSeconds < 4; // airplane mode already said it
            if (moreSeen && !quiet)
            {
                if (wifi != netWifi && MorePopCfg.On("wifi"))
                {
                    if (wifi != null) MorePop(wifi.Length == 0 ? "Wi-Fi" : wifi, "Connected", "wifi", PopBlue);
                    else MorePop("Wi-Fi", "Disconnected", "wifi.slash", PopGrey);
                }
                if ((vpn == null) != (netVpn == null) && MorePopCfg.On("vpn"))
                    MorePop(vpn ?? netVpn, vpn != null ? "VPN on" : "VPN off", "vpn", vpn != null ? PopBlue : PopGrey);
            }
            netWifi = wifi; netVpn = vpn;
        }

        void CheckMicMute()
        {
            if (!MorePopCfg.On("micmute")) { lastMicMute = -1; return; }
            bool muted;
            if (!MicMute.Get(out muted)) return;
            int now = muted ? 1 : 0;
            if (lastMicMute >= 0 && now != lastMicMute)
                MorePop("Microphone", muted ? "Muted" : "Unmuted", muted ? "mic.slash.fill" : "mic.fill", muted ? PopRed : PopOrange, 2);
            lastMicMute = now;
        }

        void CheckRecordingPop()
        {
            int now = ScreenCapture.Recording ? 1 : 0;
            if (lastRec >= 0 && now != lastRec && MorePopCfg.On("recording"))
                MorePop("Screen recording", now == 1 ? "Started" : "Stopped", "rec", PopRed, 2.5);
            lastRec = now;
        }

        void CheckFull()
        {
            if (!SystemInfo.HasBattery) return;
            int now = SystemInfo.OnAc && SystemInfo.BatteryPercent >= 100 ? 1 : 0;
            if (lastFull == 0 && now == 1 && MorePopCfg.On("full")) MorePop("Fully charged", PlusCfg.On("battery-10") ? "You can unplug" : "100%", "battery.full", PopGreen);
            lastFull = now;
        }

        void CheckLayout()
        {
            int pid;
            IntPtr w = GetForegroundWindow();
            if (w == IntPtr.Zero) return;
            long now = GetKeyboardLayout(GetWindowThreadProcessId(w, out pid)).ToInt64();
            if (now == 0) return; // console windows report none
            if (lastLayout != 0 && now != lastLayout && MorePopCfg.On("layout"))
            {
                var c = new CultureInfo((int)(now & 0xFFFF));
                MorePop(c.Parent.EnglishName, c.TwoLetterISOLanguageName.ToUpperInvariant(), "keyboard", Color.White, 1.8);
            }
            lastLayout = now;
        }

        void CheckTrack()
        {
            MediaInfo m = Feed.Media;
            if (m == null || !m.Playing || string.IsNullOrEmpty(m.Title)) return;
            string now = m.Title + "\n" + m.Artist;
            if (lastTrack != null && now != lastTrack && MorePopCfg.On("track")) MorePop(m.Title, m.Artist, "music.note", Color.FromArgb(255, 55, 95));
            lastTrack = now;
        }

        // ---------- Bluetooth with a battery ring ----------

        void BtPop(string name, bool connected)
        {
            if (!connected) { DevToast(name, "Disconnected", "bluetooth-off", PopGrey); return; }
            // The battery level shows up a moment after the connection: wait briefly for it.
            pendingBt = name; pendingBtAt = DateTime.Now;
            BatteryWatch.Wanted = true;
        }

        void CheckPendingBt()
        {
            string name = pendingBt;
            if (name == null) return;
            foreach (DeviceBattery d in BatteryWatch.Devices)
                if (d.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf(d.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    pendingBt = null;
                    ShowRing(name, d.Percent);
                    return;
                }
            if ((DateTime.Now - pendingBtAt).TotalSeconds < 3) return;
            pendingBt = null;
            DevToast(name, "Connected", "bluetooth-connected", PopBlue);
        }

        void ShowRing(string name, int pct)
        {
            string sub = pct + "%", title = Typography.Safe(name);
            OnUi(delegate
            {
                ringPct = pct;
                ShowToast(title, sub, PopGreen, ToastRing, -1, 3.5, DeviceKind(name), null);
            });
        }

        // ---------- drives and USB ----------

        void OnUsb(bool arrived, string path)
        {
            if (!MorePopCfg.On("usb")) return;
            // Wait a moment: a USB disk also announces a drive, which says more.
            var t = new Timer { Interval = 1500 };
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                if ((DateTime.Now - driveAt).TotalSeconds < 3) return;
                MorePop(UsbName(path), arrived ? "Plugged in" : "Unplugged", "usb", arrived ? PopBlue : PopGrey);
            };
            t.Start();
        }

        // \\?\USB#VID_x&PID_y#serial#{guid} -> the device's name in the registry.
        static string UsbName(string path)
        {
            try
            {
                string[] p = (path ?? "").Split('#');
                if (p.Length >= 3)
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB\" + p[1] + "\\" + p[2]))
                        if (k != null)
                        {
                            string s = (k.GetValue("FriendlyName") ?? k.GetValue("DeviceDesc")) as string;
                            if (!string.IsNullOrEmpty(s)) return s.Substring(s.LastIndexOf(';') + 1);
                        }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return "USB device";
        }

        // ---------- Windows screenshots (MacDock's own captures already show a preview) ----------

        void WatchScreenshots()
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ShotFolder.Default, ShotFolder.Current };
            foreach (string f in folders)
                try
                {
                    if (!Directory.Exists(f)) continue;
                    var w = new FileSystemWatcher(f, "*.png") { NotifyFilter = NotifyFilters.FileName };
                    FileSystemEventHandler seen = delegate (object s, FileSystemEventArgs e) { OnScreenshotFile(e.FullPath); };
                    w.Created += seen;
                    w.Renamed += delegate (object s, RenamedEventArgs e) { OnScreenshotFile(e.FullPath); };
                    w.EnableRaisingEvents = true;
                    shotWatchers.Add(w);
                }
                catch (Exception ex) { Program.Log("Screenshot watch: " + ex.Message); }
        }

        void OnScreenshotFile(string path)
        {
            if (!MorePopCfg.On("screenshot")) return;
            System.Threading.Thread.Sleep(400); // MacDock's own capture reports itself first
            if ((DateTime.Now - shotAt).TotalSeconds < 3) return;
            MorePop("Screenshot", "Saved", "shot", Color.White, 3, delegate { try { CaptureOpen.Open(path); } catch (Exception ex) { Program.Log(ex); } });
        }

        // ---------- test hook ----------

        static StorageDrive TestDrive()
        {
            return new StorageDrive { Letter = 'X', Name = "Backup SSD", Free = 437L << 30, Total = 1907L << 30, External = true, Watched = true };
        }

        void PopTrigger()
        {
#if !SELFTEST
            return; // test hook: only in -SelfTest builds
#else
            string file = Path.Combine(DemoDir, "popup.trigger");
            if (!File.Exists(file)) return;
            string what;
            try { what = File.ReadAllText(file).Trim(); File.Delete(file); }
            catch { return; }
            switch (what)
            {
                case "wifi-on": MorePop("Home network", "Connected", "wifi", PopBlue); break;
                case "wifi-off": MorePop("Wi-Fi", "Disconnected", "wifi.slash", PopGrey); break;
                case "vpn": MorePop("WireGuard", "VPN on", "vpn", PopBlue); break;
                case "airplane": MorePop("Airplane Mode", "On", "airplane", PopOrange); break;
                case "mic-off": MorePop("Microphone", "Muted", "mic.slash.fill", PopRed); break;
                case "mic-on": MorePop("Microphone", "Unmuted", "mic.fill", PopOrange); break;
                case "recording": MorePop("Screen recording", "Started", "rec", PopRed); break;
                case "full": MorePop("Fully charged", "100%", "battery.full", PopGreen); break;
                case "layout": MorePop("English", "EN", "keyboard", Color.White); break;
                case "track": MorePop("A fairly long song title here", "Artist name", "music.note", Color.FromArgb(255, 55, 95)); break;
                case "bluetooth": ShowRing("AirPods Pro", 80); break;
                case "drive-in": OnUi(delegate { ShowDrive(TestDrive(), false); }); break;
                case "drive-out": OnUi(delegate { ShowDrive(TestDrive(), true); }); break;
                case "shot-live": break;
                case "press-open": OnUi(delegate { if (popDriveOpen != null) popDriveOpen(); }); return;
                case "press-eject": // only ever a disc or disk image, never a real drive
                    OnUi(delegate { if (popDrive != null && popDrive.Optical && popDriveEject != null) popDriveEject(); }); return;
                case "usb": MorePop("USB Input Device", "Plugged in", "usb", PopBlue); break;
                case "screenshot": MorePop("Screenshot", "Saved", "shot", Color.White); break;
                case "sheet": OnUi(SavePopSheet); return;
                default: return;
            }
            OnUi(delegate
            {
                var t = new Timer { Interval = what == "shot-live" ? 50 : 1400 };
                t.Tick += delegate
                {
                    t.Stop(); t.Dispose();
                    Program.Log("popup test " + what + ": mode " + mode);
                    if (mode == Mode.Toast) DemoShot("more-" + what);
                };
                t.Start();
            });
#endif
        }
    }

    sealed partial class SettingsForm
    {
        void MorePopupSettings()
        {
            Head("More pop-ups");
            SetCard c = NewCard();
            HubToggle(c, "Wi-Fi connected and disconnected", "island-pop-wifi", true);
            HubToggle(c, "VPN on and off", "island-pop-vpn", true);
            HubToggle(c, "Airplane mode", "island-pop-airplane", true);
            HubToggle(c, "Microphone muted and unmuted", "island-pop-micmute", true);
            HubToggle(c, "USB device plugged in or out", "island-pop-usb", true);
            HubToggle(c, "External storage connected or removed", "island-pop-drive", true);
            HubToggle(c, "Screenshot saved by Windows", "island-pop-screenshot", true);
            HubToggle(c, "Screen recording started and stopped", "island-pop-recording", true);
            HubToggle(c, "Battery fully charged", "island-pop-full", true);
            HubToggle(c, "Keyboard layout changed", "island-pop-layout", true);
        }
    }

    static partial class CcGlyphs
    {
        static void PaintPopup(Graphics g, string name, SolidBrush b, Pen p)
        {
            switch (name)
            {
                case "wifi.slash":
                    Paint(g, "wifi", b, p);
                    Slash(g, p);
                    break;
                case "mic.slash.fill":
                    Paint(g, "mic.fill", b, p);
                    Slash(g, p);
                    break;
                case "vpn": // lock.shield
                    g.DrawLines(p, Pts(0, -10f, 8f, -7f, 8f, 0, 5f, 6f, 0, 10f, -5f, 6f, -8f, 0, -8f, -7f, 0, -10f));
                    using (var body = Round(-3.6f, -1.5f, 7.2f, 5.8f, 1.4f)) g.FillPath(b, body);
                    g.DrawArc(p, -2.3f, -5f, 4.6f, 5.5f, 180, 180);
                    break;
                case "externaldrive":
                    using (var o = Round(-10f, -2f, 20f, 9f, 2.6f)) g.DrawPath(p, o);
                    g.DrawLines(p, Pts(-9.4f, -1f, -6f, -7f, 6f, -7f, 9.4f, -1f));
                    g.FillEllipse(b, 4f, 1f, 3f, 3f);
                    break;
                case "eject":
                    Solid(g, b, p, 2f, 0, -8f, 8.5f, 2f, -8.5f, 2f);
                    using (var bar = Round(-8.5f, 5.5f, 17f, 3.6f, 1.6f)) g.FillPath(b, bar);
                    break;
                case "sportscourt":
                    using (var o = Round(-10.5f, -7f, 21f, 14f, 2.8f)) g.DrawPath(p, o);
                    g.DrawLine(p, 0, -7f, 0, 7f);
                    g.DrawEllipse(p, -3f, -3f, 6f, 6f);
                    break;
                case "eyedropper":
                    g.DrawLines(p, Pts(1f, -4f, -7f, 4f, -8f, 8f, -4f, 7f, 4f, -1f));
                    g.DrawLine(p, -1f, -6f, 6f, 1f);
                    g.FillEllipse(b, 2f, -10f, 8f, 8f);
                    break;
                case "text.viewfinder":
                    g.DrawLines(p, Pts(-10f, -5f, -10f, -9f, -5f, -9f)); g.DrawLines(p, Pts(5f, -9f, 10f, -9f, 10f, -5f));
                    g.DrawLines(p, Pts(-10f, 5f, -10f, 9f, -5f, 9f)); g.DrawLines(p, Pts(5f, 9f, 10f, 9f, 10f, 5f));
                    for (int row = -1; row <= 1; row++) g.DrawLine(p, -5f, row * 3.8f, row == 1 ? 1f : 5f, row * 3.8f);
                    break;
                case "gpu": // a card with a fan
                    using (var o = Round(-10f, -6.5f, 20f, 13f, 2.6f)) g.DrawPath(p, o);
                    g.DrawEllipse(p, -1.5f, -3.5f, 7f, 7f);
                    g.DrawLine(p, -6f, -2.5f, -6f, 2.5f);
                    break;
                case "usb": // a plug: connector, body and cable
                    using (var tip = Round(-3.8f, -10f, 7.6f, 6f, 1f)) g.DrawPath(p, tip);
                    using (var body = Round(-6f, -4f, 12f, 9f, 2.6f)) g.FillPath(b, body);
                    g.DrawLine(p, 0, 5f, 0, 10f);
                    break;
                case "keyboard":
                    using (var o = Round(-10.5f, -6.5f, 21f, 13f, 2.8f)) g.DrawPath(p, o);
                    for (int row = 0; row < 2; row++)
                        for (int k = -2; k <= 2; k++) g.FillRectangle(b, k * 3.6f - 1f, -3.8f + row * 3.4f, 2f, 2f);
                    g.FillRectangle(b, -4.5f, 3f, 9f, 1.8f);
                    break;
                case "music.note":
                    g.FillEllipse(b, -7.5f, 3f, 8f, 6.5f);
                    g.DrawLine(p, -0.2f, 6f, -0.2f, -8.5f);
                    Solid(g, b, p, 1.4f, -0.2f, -9f, 7f, -6.5f, 7f, -2.8f, -0.2f, -5.2f);
                    break;
                case "battery.full":
                    using (var o = Round(-10.5f, -5.5f, 18.5f, 11f, 3f)) g.DrawPath(p, o);
                    using (var fill = Round(-8.2f, -3.2f, 13.9f, 6.4f, 1.4f)) g.FillPath(b, fill);
                    g.DrawLine(p, 10.6f, -1.8f, 10.6f, 1.8f);
                    break;
            }
        }

        static void Slash(Graphics g, Pen p)
        {
            p.Width = 2.2f;
            g.DrawLine(p, -9f, -9f, 9f, 9f);
        }
    }
}
