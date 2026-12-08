// Per-display brightness: the built-in panel through WMI (see Brightness), external monitors through DDC/CI
// (dxva2). One background thread owns every DDC handle; drags only record the newest value, so the UI never
// waits for a monitor. Switches: ext-brightness (on), brightness-link (off).

using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace MacDock
{
    sealed class DisplayInfo
    {
        public string Id;        // monitor device path (EDID code + instance), safe as a dock.txt key
        public string Name;
        public bool Internal;
        public bool Supported;   // false: the monitor does not answer DDC/CI
        public int Percent;      // 0..100, or -1 when unknown
        public DisplayInfo Copy() { return (DisplayInfo)MemberwiseClone(); }
    }

    static class Displays
    {
        public const string EnabledKey = "ext-brightness", LinkKey = "brightness-link", PerDisplayKey = "brightness-per-display";
        public static bool PerDisplay { get { return SetCfg.GetBool(PerDisplayKey, false); } }
        public const int Min = 10; // an external monitor is never driven darker than this, so it can't go black

        public static bool Enabled { get { return SetCfg.GetBool(EnabledKey, true); } }
        public static bool Linked { get { return SetCfg.GetBool(LinkKey, false); } }
        public static event Action Changed; // the monitor list was re-read (raised on the worker thread)

        sealed class Ddc { public IntPtr Handle; public uint Min, Max; }

        static readonly object gate = new object();
        static readonly ManualResetEvent ready = new ManualResetEvent(false);
        static List<DisplayInfo> list = new List<DisplayInfo>();
        static readonly Dictionary<string, int> pending = new Dictionary<string, int>();
        static readonly Dictionary<string, int> unsaved = new Dictionary<string, int>();
        static readonly Dictionary<string, Ddc> handles = new Dictionary<string, Ddc>(); // worker thread only
        static bool started, rescan;
        static int ownWriteAt;

        public static void Start()
        {
            lock (gate)
            {
                if (started) return;
                started = true; rescan = true;
                var t = new Thread(Work) { IsBackground = true, Name = "monitor-brightness" };
                t.Start();
            }
            SystemEvents.DisplaySettingsChanged += (s, e) => Refresh();
            SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == PowerModes.Resume) Refresh(); };
        }

        public static void Refresh()
        {
            Start();
            lock (gate) { rescan = true; Monitor.PulseAll(gate); }
        }

        // Snapshot of the cached list; never touches a monitor.
        public static List<DisplayInfo> List()
        {
            Start();
            lock (gate) return list.ConvertAll(d => d.Copy());
        }

        // What the brightness UIs draw: every display, or only the main one (see PerDisplay).
        public static List<DisplayInfo> Shown()
        {
            List<DisplayInfo> all = List();
            if (PerDisplay || all.Count < 2) return all;
            DisplayInfo main = all.Find(d => d.Internal) ?? all.Find(d => d.Supported) ?? all[0];
            return new List<DisplayInfo> { main };
        }

        // Background callers only: waits for the first enumeration.
        public static List<DisplayInfo> WaitList(int ms)
        {
            Start();
            ready.WaitOne(ms);
            return List();
        }

        public static int PercentOf(string id)
        {
            lock (gate) { DisplayInfo d = list.Find(x => x.Id == id); return d == null ? -1 : d.Percent; }
        }

        public static void Set(string id, int percent)
        {
            Start();
            lock (gate)
            {
                bool link = Linked;
                foreach (DisplayInfo d in list)
                    if (d.Supported && (link || d.Id == id)) Queue(d, percent);
                Monitor.PulseAll(gate);
            }
        }

        // The single brightness sliders (island, widget): the built-in panel, else the first adjustable monitor.
        public static void SetMain(int percent)
        {
            DisplayInfo main;
            lock (gate) main = list.Find(d => d.Internal) ?? list.Find(d => d.Supported);
            if (main == null || main.Internal) Brightness.SetInternal(percent);
            if (main != null) Set(main.Id, percent);
        }

        public static int MainExternal()
        {
            foreach (DisplayInfo d in WaitList(3000))
                if (!d.Internal && d.Supported) return d.Percent;
            return -1;
        }

        // Level and counter of panel changes made outside MacDock's sliders; the island watches the counter.
        public static volatile int PanelLevel, PanelSerial;
        static ManagementEventWatcher watcher;

        // A change made by scrolling: raises the island's brightness pop-up.
        public static void Announce(int percent) { PanelLevel = percent; PanelSerial++; }

        // Windows' own brightness event: no keyboard hook, no polling, and it runs whether or not the island does.
        static void Watch()
        {
            try
            {
                watcher = new ManagementEventWatcher(new ManagementScope(@"root\WMI"), new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent"));
                watcher.EventArrived += (s, e) => { try { InternalChanged(Convert.ToInt32(e.NewEvent["Brightness"])); } catch (Exception ex) { Program.Log(ex); } };
                watcher.Start();
            }
            catch (Exception ex) { Program.Log(ex); } // desktops have no panel to watch
        }

        // Windows changed the panel (brightness keys, auto brightness): remember it and, when linked, follow it.
        static void InternalChanged(int percent)
        {
            lock (gate)
            {
                if (unchecked(Environment.TickCount - ownWriteAt) < 2000) return; // echo of our own slider
                PanelLevel = percent;
                PanelSerial++;
                DisplayInfo panel = list.Find(d => d.Internal);
                if (panel == null) return;
                bool moved = panel.Percent != percent;
                panel.Percent = percent;
                if (!Linked || !moved) return;
                foreach (DisplayInfo d in list) if (d.Supported && !d.Internal) Queue(d, percent);
                Monitor.PulseAll(gate);
            }
        }

        static void Queue(DisplayInfo d, int percent) // under gate
        {
            int v = Math.Max(d.Internal ? 0 : Min, Math.Min(100, percent));
            d.Percent = v;
            unsaved[d.Id] = v;
            if (d.Internal) { ownWriteAt = Environment.TickCount; Brightness.SetInternal(v); }
            else pending[d.Id] = v;
        }

        static void Work()
        {
            Watch();
            while (true)
            {
                string id = null; int value = 0; bool scan = false;
                Dictionary<string, int> save = null;
                lock (gate)
                {
                    while (!rescan && pending.Count == 0)
                    {
                        // Values are written to dock.txt once the slider has been still for a moment.
                        if (unsaved.Count == 0) Monitor.Wait(gate);
                        else if (!Monitor.Wait(gate, 800)) { save = new Dictionary<string, int>(unsaved); unsaved.Clear(); break; }
                    }
                    if (save == null)
                    {
                        if (rescan) { rescan = false; scan = true; }
                        else
                            foreach (var p in pending) { id = p.Key; value = p.Value; break; }
                        if (id != null) pending.Remove(id);
                    }
                }
                try
                {
                    if (save != null) { foreach (var p in save) SetCfg.Set(Key(p.Key), p.Value.ToString(), false); }
                    else if (scan)
                    {
                        Thread.Sleep(700); // display changes arrive in bursts, and a new monitor needs a moment
                        lock (gate) rescan = false;
                        Scan();
                    }
                    else
                    {
                        Ddc d;
                        if (Enabled && handles.TryGetValue(id, out d)) { Write(d, value); Thread.Sleep(40); } // DDC/CI needs a gap between writes
                    }
                }
                catch (Exception ex) { Program.Log(ex); ready.Set(); }
            }
        }

        static string Key(string id) { return "monbright-" + id; }

        static void Write(Ddc d, int percent)
        {
            uint v = d.Min + (uint)Math.Round((d.Max - d.Min) * Math.Max(Min, Math.Min(100, percent)) / 100.0);
            SetMonitorBrightness(d.Handle, v);
        }

        static void Release()
        {
            foreach (Ddc d in handles.Values) DestroyPhysicalMonitor(d.Handle);
            handles.Clear();
        }

        static void Scan()
        {
            Release();
            var found = new List<DisplayInfo>();
            var internalCodes = new List<string>();
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness"))
                foreach (ManagementObject o in s.Get())
                {
                    string inst = Convert.ToString(o["InstanceName"]);
                    string[] part = inst.Split('\\');
                    if (part.Length > 1) internalCodes.Add(part[1].ToUpperInvariant());
                    if (found.Count == 0) // WmiSetBrightness addresses all built-in panels together
                        found.Add(new DisplayInfo { Id = "internal", Name = "Built-in Display", Internal = true, Supported = true, Percent = Convert.ToInt32(o["CurrentBrightness"]) });
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }

            if (Enabled)
            {
                var monitors = new List<IntPtr>();
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate (IntPtr h, IntPtr dc, IntPtr rc, IntPtr p) { monitors.Add(h); return true; }, IntPtr.Zero);
                foreach (IntPtr h in monitors)
                {
                    var mi = new MONITORINFOEX { Size = Marshal.SizeOf(typeof(MONITORINFOEX)) };
                    if (!GetMonitorInfo(h, ref mi)) continue;
                    // Device path: \\?\DISPLAY#<EDID code>#<instance>#{interface guid}
                    var dd = new DISPLAY_DEVICE { Size = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
                    string[] path = EnumDisplayDevices(mi.Device, 0, ref dd, 1) ? (dd.DeviceID ?? "").Split('#') : new string[0];
                    string code = path.Length > 2 ? path[1] : "", instance = path.Length > 2 ? path[2] : "";
                    if (code.Length > 0 && internalCodes.Contains(code.ToUpperInvariant())) continue; // the built-in panel

                    uint n;
                    if (!GetNumberOfPhysicalMonitorsFromHMONITOR(h, out n) || n == 0) continue;
                    var phys = new PHYSICAL_MONITOR[n];
                    if (!GetPhysicalMonitorsFromHMONITOR(h, n, phys)) continue;
                    for (int i = 0; i < phys.Length; i++)
                    {
                        string id = Clean(code.Length > 0 ? code + "-" + instance : mi.Device) + (i > 0 ? "-" + i : "");
                        var info = new DisplayInfo { Id = id, Name = EdidName(code, instance) ?? "External Display", Percent = -1 };
                        Ddc d = Probe(phys[i].Handle, out info.Percent);
                        if (d != null) { info.Supported = true; handles[id] = d; }
                        else DestroyPhysicalMonitor(phys[i].Handle);
                        found.Add(info);
                    }
                }
            }
            // Number monitors that share a name.
            var total = new Dictionary<string, int>();
            foreach (DisplayInfo d in found) { int c; total.TryGetValue(d.Name, out c); total[d.Name] = c + 1; }
            var seen = new Dictionary<string, int>();
            foreach (DisplayInfo d in found)
            {
                string name = d.Name;
                if (total[name] < 2) continue;
                int c; seen.TryGetValue(name, out c); seen[name] = ++c;
                d.Name = name + " (" + c + ")";
            }

            lock (gate)
            {
                // Put back the level chosen here last time (monitors can forget it when unplugged or powered off).
                foreach (DisplayInfo d in found)
                {
                    int v;
                    if (!d.Internal && d.Supported && int.TryParse(SetCfg.Get(Key(d.Id)), out v))
                    {
                        v = Math.Max(Min, Math.Min(100, v));
                        if (v != d.Percent) { d.Percent = v; pending[d.Id] = v; }
                    }
                }
                list = found;
            }
            ready.Set();
            var changed = Changed;
            if (changed != null) changed();
        }

        static Ddc Probe(IntPtr handle, out int percent)
        {
            percent = -1;
            uint min, cur, max;
            bool ok = GetMonitorBrightness(handle, out min, out cur, out max);
            if (!ok)
            {
                uint caps, temps;
                if (!GetMonitorCapabilities(handle, out caps, out temps) || (caps & 2) == 0) return null; // MC_CAPS_BRIGHTNESS
                Thread.Sleep(80);
                ok = GetMonitorBrightness(handle, out min, out cur, out max);
            }
            if (!ok || max <= min) return null;
            percent = (int)Math.Round((Math.Max(cur, min) - min) * 100.0 / (max - min));
            return new Ddc { Handle = handle, Min = min, Max = max };
        }

        static string Clean(string s)
        {
            var b = new StringBuilder();
            foreach (char c in s) if (char.IsLetterOrDigit(c) || c == '-') b.Append(c); else if (c == '&') b.Append('-');
            return b.ToString();
        }

        // The monitor's own name from its EDID (descriptor 0xFC).
        static string EdidName(string code, string instance)
        {
            if (code.Length == 0) return null;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + code + "\\" + instance + @"\Device Parameters"))
                {
                    var edid = k == null ? null : k.GetValue("EDID") as byte[];
                    if (edid == null || edid.Length < 128) return null;
                    for (int off = 54; off <= 108; off += 18)
                    {
                        if (edid[off] != 0 || edid[off + 1] != 0 || edid[off + 3] != 0xFC) continue;
                        string name = Encoding.ASCII.GetString(edid, off + 5, 13).Split('\n', '\0')[0].Trim();
                        if (name.Length > 0) return name;
                    }
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return null;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        struct PHYSICAL_MONITOR { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int Size;
            public int L, T, R, B, WL, WT, WR, WB;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        delegate bool MonitorProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string device, uint index, ref DISPLAY_DEVICE info, uint flags);
        [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
        [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitor(IntPtr monitor);
        [DllImport("dxva2.dll")] static extern bool GetMonitorCapabilities(IntPtr monitor, out uint capabilities, out uint colorTemperatures);
        [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint current, out uint max);
        [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr monitor, uint value);
    }
}
