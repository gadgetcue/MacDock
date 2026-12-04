// Hardware readings for the Sensors desktop widget (DeskSensors.cs). Three sources, best first:
//  1. HWiNFO, while it runs: its shared memory (Settings > Shared Memory Support) or, failing that, the values it
//     writes for gadgets under HKCU\Software\HWiNFO64\VSB (what Rainmeter skins read).
//  2. LibreHardwareMonitor / OpenHardwareMonitor, while they run: their WMI namespace.
//  3. What Windows gives a normal user: CPU and memory load, system drive space, GPU load, GPU temperature and fan
//     (the D3DKMT query Task Manager uses) and NVMe drive temperatures (IOCTL_STORAGE_QUERY_PROPERTY).
// Nothing here needs administrator rights, a driver or the network. The CPU temperature exists only through 1 or 2:
// without a driver Windows has no reading for it. Sampling runs on one low-priority worker thread, only while a
// Sensors widget is on the desktop (DeskArt.Feed calls Ensure once a second; it stops 15 s after the last call), as
// often as the most eager widget asks (2 s by default), and reads only what the widgets show: no GPU counters, WMI
// query or drive scan for a reading nobody looks at. A widget set to the least work samples every 10 s or slower,
// runs the costly sources at most once a minute and keeps no graph history.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MacDock
{
    sealed class SensorValue
    {
        public string Id, Label, Unit, Group;
        public double Value;
        public int Kind; // 1 temperature, 2 fan, 3 power, 4 clock, 5 load, 0 other
    }

    static class Sensors
    {
        public const int Points = 60;

        // id, label, short label (tile rows), unit
        public static readonly string[][] Standard =
        {
            new[] { "cpu", "CPU", "CPU", "%" },
            new[] { "cputemp", "CPU temperature", "CPU temp", "°C" },
            new[] { "ram", "Memory", "RAM", "%" },
            new[] { "ramgb", "Memory used", "RAM used", "GB" },
            new[] { "disk", "Disk", "Disk", "%" },
            new[] { "disktemp", "Disk temperature (warmest)", "Disk temp", "°C" },
            new[] { "systemp", "System temperature", "System", "°C" },
            new[] { "gpu", "GPU", "GPU", "%" },
            new[] { "gputemp", "GPU temperature", "GPU temp", "°C" },
            new[] { "gpufan", "GPU fan", "GPU fan", "rpm" },
            // averages over every sensor of a kind
            new[] { "diskavg", "Disk temperature (average)", "Disks avg", "°C" },
            new[] { "cpuavg", "CPU cores (average)", "Cores avg", "°C" },
            new[] { "ramtemp", "Memory temperature (average)", "RAM temp", "°C" },
            new[] { "fanavg", "Fans (average)", "Fans avg", "rpm" },
        };

        // The rows of a new widget: the same as the BigSur "System" Rainmeter skin.
        public const string Defaults = "cpu,cputemp,ram,ramgb,disk,disktemp,systemp";

        sealed class Snapshot
        {
            public readonly Dictionary<string, SensorValue> Values = new Dictionary<string, SensorValue>();
            public List<SensorValue> Extra = new List<SensorValue>(); // every reading of HWiNFO / LibreHardwareMonitor
            public readonly List<KeyValuePair<string, double>> Drives = new List<KeyValuePair<string, double>>(); // model, °C, from Windows
            public string Source = "Windows";
            public int Count;
        }

        static volatile Snapshot now = new Snapshot();
        static readonly Dictionary<string, float[]> history = new Dictionary<string, float[]>();
        static readonly object gate = new object();
        static bool running;
        static int wantedAt;

        public static int Count { get { return now.Count; } }
        public static string Source { get { return now.Source; } }
        public static bool External { get { return now.Source != "Windows"; } }

        public const int DefaultInterval = 2000, LowInterval = 10000, LowCostly = 60000;

        // One widget's request: its readings, how often, and whether it asks for the least work.
        sealed class Want { public readonly HashSet<string> Ids = new HashSet<string>(); public bool All, Low; public int Interval, At; }
        static readonly Dictionary<string, Want> wants = new Dictionary<string, Want>();

        // What the sampler does this round: the union of what the widgets on the desktop want.
        sealed class Plan
        {
            public readonly HashSet<string> Ids = new HashSet<string>();
            public bool All, Low = true;
            public int Interval = int.MaxValue;
            public bool Wants(string id) { return All || Ids.Contains(id); }
            public bool WantsAny(params string[] ids) { foreach (string id in ids) if (Wants(id)) return true; return false; }
            // readings only HWiNFO / LibreHardwareMonitor give, or make better: without one of these, they are not read at all
            public bool External
            {
                get
                {
                    if (All || WantsAny("cputemp", "systemp", "cpuavg", "ramtemp", "fanavg", "disktemp", "diskavg", "gputemp", "gpufan")) return true;
                    foreach (string id in Ids) if (id.StartsWith("x:")) return true;
                    return false;
                }
            }
        }

        public static void Ensure(string ids) { Ensure(ids, DefaultInterval, false); }

        // Keeps the sampler going for 15 s. ids: the widget's chosen readings ("*" = all, for the large view);
        // interval: how often it wants them; low: the least work (see Current).
        public static void Ensure(string ids, int interval, bool low)
        {
            int t = Environment.TickCount;
            string key = ids + "|" + interval + "|" + low;
            lock (wants)
            {
                Want w;
                if (!wants.TryGetValue(key, out w))
                {
                    w = new Want { All = ids == "*", Interval = Math.Max(1000, interval), Low = low };
                    foreach (string id in ids.Split(',')) if (id.Length > 0 && id[0] != '@') w.Ids.Add(id);
                    wants[key] = w;
                }
                w.At = t;
            }
            wantedAt = t;
            lock (gate)
            {
                if (running) return;
                running = true;
            }
            new Thread(Loop) { IsBackground = true, Name = "MacDock sensors", Priority = ThreadPriority.Lowest }.Start();
        }

        // Requests older than 15 s are gone (their widget closed). Low counts only when every widget asks for it:
        // then sampling is every 10 s or slower, the costly sources at most once a minute, and no history is kept.
        static Plan Current()
        {
            var p = new Plan();
            int t = Environment.TickCount;
            lock (wants)
            {
                var gone = new List<string>();
                foreach (KeyValuePair<string, Want> kv in wants)
                {
                    Want w = kv.Value;
                    if (unchecked(t - w.At) > 15000) { gone.Add(kv.Key); continue; }
                    p.All |= w.All;
                    p.Ids.UnionWith(w.Ids);
                    p.Interval = Math.Min(p.Interval, w.Interval);
                    p.Low &= w.Low;
                }
                foreach (string k in gone) wants.Remove(k);
            }
            if (p.Interval == int.MaxValue) p.Interval = DefaultInterval;
            if (p.Low) p.Interval = Math.Max(p.Interval, LowInterval);
            return p;
        }

        static void Loop()
        {
            try
            {
                int last = unchecked(Environment.TickCount - 1000000);
                while (unchecked(Environment.TickCount - wantedAt) < 15000)
                {
                    Plan p = Current();
                    if (unchecked(Environment.TickCount - last) >= p.Interval)
                    {
                        last = Environment.TickCount;
                        try { Sample(p); } catch (Exception e) { Program.Log(e); }
                    }
                    // a short nap, so a shorter interval (the large view opening) or the end is seen soon
                    Thread.Sleep(500);
                }
            }
            finally { lock (gate) running = false; }
        }

        // When a costly source (GPU load counters, WMI, a drive scan) last ran, by name.
        static readonly Dictionary<string, int> costlyAt = new Dictionary<string, int>();

        static bool Due(Plan p, string source)
        {
            if (!p.Low) return true;
            int at, t = Environment.TickCount;
            if (costlyAt.TryGetValue(source, out at) && unchecked(t - at) < LowCostly) return false;
            costlyAt[source] = t;
            return true;
        }

        public static SensorValue Get(string id)
        {
            SensorValue v;
            if (id != null && id.StartsWith("x:"))
                return now.Extra.Find(x => x.Id == id);
            return now.Values.TryGetValue(id ?? "", out v) ? v : null;
        }

        // Standard readings this PC has, then the extra ones of HWiNFO / LibreHardwareMonitor (temperatures and fans first).
        public static List<SensorValue> Available()
        {
            Snapshot s = now;
            var list = new List<SensorValue>();
            foreach (string[] d in Standard) { SensorValue v; if (s.Values.TryGetValue(d[0], out v)) list.Add(v); }
            var extra = new List<SensorValue>(s.Extra);
            extra.Sort((a, b) => Order(a.Kind).CompareTo(Order(b.Kind)));
            list.AddRange(extra);
            return list;
        }

        static int Order(int kind) { return kind == 1 ? 0 : kind == 2 ? 1 : kind == 3 ? 2 : kind == 5 ? 3 : 4; }

        public static string Label(string id, bool shortName)
        {
            foreach (string[] d in Standard) if (d[0] == id) return shortName ? d[2] : d[1];
            SensorValue v = Get(id);
            return v != null ? v.Label : id.StartsWith("x:") ? id.Substring(2) : id;
        }

        public static string Format(SensorValue v)
        {
            if (v == null || double.IsNaN(v.Value)) return "—";
            switch (v.Unit)
            {
                case "%": return Math.Round(v.Value) + "%";
                case "°C": case "°F": return Math.Round(v.Value) + "°" + v.Unit.Substring(1);
                case "GB": return v.Value.ToString(v.Value >= 10 ? "0" : "0.0", CultureInfo.CurrentCulture) + " GB";
                case "rpm": case "RPM": return Math.Round(v.Value) + " rpm";
                default: return v.Value.ToString(Math.Abs(v.Value) >= 100 ? "0" : "0.#", CultureInfo.CurrentCulture) + (string.IsNullOrEmpty(v.Unit) ? "" : " " + v.Unit);
            }
        }

        // Last Points samples (oldest first, NaN where there was none), or null.
        public static float[] History(string id)
        {
            lock (history)
            {
                float[] h;
                return history.TryGetValue(id, out h) ? (float[])h.Clone() : null;
            }
        }

        // ---------- sampling ----------

        static List<SensorValue> lastWmi;
        static string lastWmiSource;

        static void Sample(Plan p)
        {
            var s = new Snapshot();
            Builtin(s, p);
            List<SensorValue> ext = null;
            string source = null;
            if (p.External)
            {
                // HWiNFO's shared memory and gadget values are cheap reads; a WMI query is not
                try { ext = HwInfoShared(); } catch (Exception e) { Program.Log("sensors hwinfo: " + e.Message); }
                if (ext == null) ext = HwInfoGadget();
                if (ext != null) source = "HWiNFO";
                else if (Due(p, "wmi"))
                {
                    foreach (string ns in new[] { "LibreHardwareMonitor", "OpenHardwareMonitor" })
                    {
                        ext = Wmi(ns);
                        if (ext != null) { source = ns; break; }
                    }
                    lastWmi = ext; lastWmiSource = source;
                }
                else { ext = lastWmi; source = lastWmiSource; }
            }
            if (ext != null)
            {
                Unique(ext);
                s.Extra = ext;
                s.Source = source;
                Map(s, ext);
            }
            if (!p.Low) lock (history) // the graph's points: not kept when the least work is asked for
            {
                foreach (SensorValue v in s.Values.Values) Push(v.Id, v.Value);
                foreach (SensorValue v in s.Extra) Push(v.Id, v.Value);
            }
            s.Count = now.Count + 1;
            now = s;
        }

        static void Push(string id, double value)
        {
            float[] h;
            if (!history.TryGetValue(id, out h))
            {
                h = new float[Points];
                for (int i = 0; i < Points; i++) h[i] = float.NaN;
                history[id] = h;
            }
            Array.Copy(h, 1, h, 0, Points - 1);
            h[Points - 1] = (float)value;
        }

        static void Put(Snapshot s, string id, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return;
            string[] d = Array.Find(Standard, x => x[0] == id);
            s.Values[id] = new SensorValue { Id = id, Label = d[1], Unit = d[3], Value = value, Group = "Windows", Kind = d[3] == "°C" ? 1 : d[3] == "rpm" ? 2 : 5 };
        }

        // ---------- Windows ----------

        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)] struct MemStat { public uint Len, Load; public ulong TotPhys, AvailPhys, TotPage, AvailPage, TotVirt, AvailVirt, AvailExt; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStat m);
        static long lastIdle, lastBusy;

        static int lastGpu = -1;

        // CPU and memory are two cheap calls and always read; the rest only when a widget shows it.
        static void Builtin(Snapshot s, Plan p)
        {
            long idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                long busy = kernel + user - idle, dIdle = idle - lastIdle, dBusy = busy - lastBusy;
                if (lastBusy != 0 && dIdle + dBusy > 0) Put(s, "cpu", 100.0 * dBusy / (dIdle + dBusy));
                lastIdle = idle; lastBusy = busy;
            }
            var m = new MemStat { Len = (uint)Marshal.SizeOf(typeof(MemStat)) };
            if (GlobalMemoryStatusEx(ref m))
            {
                Put(s, "ram", m.Load);
                Put(s, "ramgb", (m.TotPhys - m.AvailPhys) / 1073741824.0);
            }
            if (p.Wants("disk"))
                try
                {
                    var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
                    if (d.IsReady && d.TotalSize > 0) Put(s, "disk", 100.0 * (d.TotalSize - d.TotalFreeSpace) / d.TotalSize);
                }
                catch { }
            // GPU load reads hundreds of performance counters: only while someone shows it
            if (p.Wants("gpu"))
            {
                if (lastGpu < 0 || Due(p, "gpuload")) lastGpu = GpuLoad.Read(); // the counters need two reads before the first value
                if (lastGpu >= 0) Put(s, "gpu", lastGpu);
            }
            if (p.WantsAny("gputemp", "gpufan")) GpuPerf(s);
            if (p.WantsAny("disktemp", "diskavg")) DriveTemps(s);
        }

        // GPU temperature, fan and power: KMTQAITYPE_ADAPTERPERFDATA, as Task Manager reads them (WDDM 2.4+).
        [StructLayout(LayoutKind.Sequential)] struct Luid { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] struct AdapterInfo { public uint Adapter; public Luid Id; public uint Sources; public int Precise; }
        [StructLayout(LayoutKind.Sequential)] struct EnumAdapters2 { public uint Count; public IntPtr Adapters; }
        [StructLayout(LayoutKind.Sequential)] struct QueryInfo { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }
        [StructLayout(LayoutKind.Sequential)]
        struct PerfData
        {
            public uint PhysicalAdapterIndex;
            public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth;
            public uint FanRPM, Power, Temperature;
            public byte PowerStateOverride;
        }
        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 e);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QueryInfo q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint adapter);
        static bool noGpuPerf;

        static void GpuPerf(Snapshot s)
        {
            if (noGpuPerf) return;
            var e = new EnumAdapters2();
            try { if (D3DKMTEnumAdapters2(ref e) != 0 || e.Count == 0) return; }
            catch (EntryPointNotFoundException) { noGpuPerf = true; return; }
            int size = Marshal.SizeOf(typeof(AdapterInfo));
            e.Adapters = Marshal.AllocHGlobal(size * (int)e.Count);
            IntPtr data = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(PerfData)));
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0) return;
                double temp = 0, fan = 0;
                for (int i = 0; i < e.Count; i++)
                {
                    var a = (AdapterInfo)Marshal.PtrToStructure(new IntPtr(e.Adapters.ToInt64() + i * size), typeof(AdapterInfo));
                    Marshal.StructureToPtr(new PerfData(), data, false);
                    var q = new QueryInfo { Adapter = a.Adapter, Type = 62, Data = data, Size = (uint)Marshal.SizeOf(typeof(PerfData)) };
                    if (D3DKMTQueryAdapterInfo(ref q) == 0)
                    {
                        var p = (PerfData)Marshal.PtrToStructure(data, typeof(PerfData));
                        // the busiest card: the one that is warmest
                        if (p.Temperature / 10.0 > temp) { temp = p.Temperature / 10.0; fan = p.FanRPM; }
                    }
                    uint h = a.Adapter;
                    D3DKMTCloseAdapter(ref h);
                }
                if (temp > 0 && temp < 150) Put(s, "gputemp", temp);
                if (temp > 0) Put(s, "gpufan", fan);
            }
            finally { Marshal.FreeHGlobal(e.Adapters); Marshal.FreeHGlobal(data); }
        }

        // NVMe (and some SATA) drives report their temperature to a normal user; the warmest one is shown.
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
        static List<int> drives;
        static int drivesAt;

        static void DriveTemps(Snapshot s)
        {
            bool rescan = drives == null || unchecked(Environment.TickCount - drivesAt) > 60000;
            if (rescan) { drivesAt = Environment.TickCount; }
            var found = rescan ? new List<int>() : null;
            for (int i = 0; i < 16; i++)
            {
                if (!rescan && !drives.Contains(i)) continue;
                string model;
                double t = DriveTemp(i, out model);
                if (t > 0 && t < 120) { s.Drives.Add(new KeyValuePair<string, double>(model, t)); if (found != null) found.Add(i); }
            }
            if (found != null) drives = found;
            PutDrives(s, s.Drives);
        }

        // The warmest drive and the average over the drives.
        static void PutDrives(Snapshot s, List<KeyValuePair<string, double>> list)
        {
            if (list.Count == 0) return;
            double warmest = 0, sum = 0;
            foreach (KeyValuePair<string, double> d in list) { warmest = Math.Max(warmest, d.Value); sum += d.Value; }
            Put(s, "disktemp", warmest);
            Put(s, "diskavg", sum / list.Count);
        }

        static readonly Dictionary<int, string> driveModels = new Dictionary<int, string>();

        // The drive's temperature and model ("Samsung SSD 980 PRO 1TB"), to tell it from the same drive in HWiNFO.
        static double DriveTemp(int index, out string model)
        {
            model = "";
            // no read or write access is asked for: property queries work without administrator rights
            using (SafeFileHandle h = CreateFile(@"\\.\PhysicalDrive" + index, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return 0;
                if (!driveModels.TryGetValue(index, out model)) driveModels[index] = model = DriveModel(h);
                byte[] query = new byte[12];
                BitConverter.GetBytes(52).CopyTo(query, 0); // StorageDeviceTemperatureProperty, PropertyStandardQuery
                byte[] result = new byte[512];
                int got;
                if (!DeviceIoControl(h, 0x2D1400, query, query.Length, result, result.Length, out got, IntPtr.Zero) || got < 28) return 0;
                // STORAGE_TEMPERATURE_DATA_DESCRIPTOR: InfoCount at 12, the first STORAGE_TEMPERATURE_INFO at 24
                if (BitConverter.ToUInt16(result, 12) == 0) return 0;
                return BitConverter.ToInt16(result, 26);
            }
        }

        static string DriveModel(SafeFileHandle h)
        {
            byte[] query = new byte[12]; // StorageDeviceProperty (0), PropertyStandardQuery
            byte[] result = new byte[1024];
            int got;
            if (!DeviceIoControl(h, 0x2D1400, query, query.Length, result, result.Length, out got, IntPtr.Zero) || got < 16) return "";
            // STORAGE_DEVICE_DESCRIPTOR: ProductIdOffset at 12, a zero-ended ANSI string
            int at = BitConverter.ToInt32(result, 12), end = at;
            if (at <= 0 || at >= got) return "";
            while (end < got && result[end] != 0) end++;
            return System.Text.Encoding.ASCII.GetString(result, at, end - at).Trim();
        }

        // ---------- HWiNFO ----------

        static List<SensorValue> HwInfoShared()
        {
            MemoryMappedFile map;
            try { map = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read); }
            catch (FileNotFoundException) { return null; }
            using (map)
            using (MemoryMappedViewAccessor v = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
            {
                if (v.ReadUInt32(0) != 0x53695748) return null; // "HWiS"; it reads "DEAD" once HWiNFO has quit
                // HWiNFO_SENSORS_SHARED_MEM2, packed: offsets, element sizes and counts of the sensor and reading sections
                long sensorAt = v.ReadUInt32(20), sensorSize = v.ReadUInt32(24), sensorCount = v.ReadUInt32(28);
                long readingAt = v.ReadUInt32(32), readingSize = v.ReadUInt32(36), readingCount = v.ReadUInt32(40);
                if (sensorCount > 1000 || readingCount > 20000) return null;
                var groups = new string[sensorCount];
                for (long i = 0; i < sensorCount; i++)
                {
                    long b = sensorAt + i * sensorSize;
                    groups[i] = Ansi(v, b + 136, 128);
                    if (groups[i].Length == 0) groups[i] = Ansi(v, b + 8, 128);
                }
                var list = new List<SensorValue>();
                for (long i = 0; i < readingCount; i++)
                {
                    long b = readingAt + i * readingSize;
                    int kind = HwKind(v.ReadInt32(b));
                    if (kind == 0) continue;
                    int group = v.ReadInt32(b + 4);
                    string label = Ansi(v, b + 140, 128);
                    if (label.Length == 0) label = Ansi(v, b + 12, 128);
                    list.Add(new SensorValue
                    {
                        Kind = kind, Label = label, Unit = Ansi(v, b + 268, 16), Value = v.ReadDouble(b + 284),
                        Group = group >= 0 && group < groups.Length ? groups[group] : "",
                    });
                }
                return list.Count > 0 ? list : null;
            }
        }

        // SENSOR_READING_TYPE: 1 temperature, 2 voltage, 3 fan, 4 current, 5 power, 6 clock, 7 usage, 8 other
        static int HwKind(int t) { return t == 1 ? 1 : t == 3 ? 2 : t == 5 ? 3 : t == 6 ? 4 : t == 7 ? 5 : 0; }

        static string Ansi(MemoryMappedViewAccessor v, long at, int length)
        {
            var b = new byte[length];
            v.ReadArray(at, b, 0, length);
            int end = Array.IndexOf(b, (byte)0);
            return Encoding.Default.GetString(b, 0, end < 0 ? length : end).Trim();
        }

        // The values HWiNFO keeps for gadgets (Sensor settings > HWiNFO Gadget > Report value in Gadget).
        static List<SensorValue> HwInfoGadget()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\HWiNFO64\VSB"))
                {
                    if (k == null) return null;
                    var list = new List<SensorValue>();
                    for (int i = 0; i < 2000; i++)
                    {
                        string label = k.GetValue("Label" + i) as string;
                        if (label == null) break;
                        string raw = k.GetValue("ValueRaw" + i) as string, shown = k.GetValue("Value" + i) as string ?? "";
                        double value;
                        if (raw == null || !double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) continue;
                        int space = shown.LastIndexOf(' ');
                        string unit = space >= 0 ? shown.Substring(space + 1) : "";
                        list.Add(new SensorValue { Kind = UnitKind(unit), Label = label.Trim(), Unit = unit, Value = value, Group = (k.GetValue("Sensor" + i) as string ?? "").Trim() });
                    }
                    return list.Count > 0 ? list : null;
                }
            }
            catch (Exception e) { Program.Log("sensors vsb: " + e.Message); return null; }
        }

        static int UnitKind(string unit)
        {
            string u = unit.ToUpperInvariant();
            return u == "°C" || u == "°F" ? 1 : u == "RPM" ? 2 : u == "W" ? 3 : u == "MHZ" ? 4 : u == "%" ? 5 : 0;
        }

        // ---------- LibreHardwareMonitor / OpenHardwareMonitor ----------

        static readonly Dictionary<string, int> wmiRetryAt = new Dictionary<string, int>();

        static List<SensorValue> Wmi(string name)
        {
            int at;
            if (wmiRetryAt.TryGetValue(name, out at) && unchecked(Environment.TickCount - at) < 0) return null;
            try
            {
                var list = new List<SensorValue>();
                using (var q = new System.Management.ManagementObjectSearcher(@"root\" + name, "SELECT Name, Identifier, SensorType, Value FROM Sensor"))
                    foreach (System.Management.ManagementBaseObject o in q.Get())
                    {
                        string type = o["SensorType"] as string;
                        int kind = type == "Temperature" ? 1 : type == "Fan" ? 2 : type == "Power" ? 3 : type == "Clock" ? 4 : type == "Load" ? 5 : 0;
                        if (kind == 0 || o["Value"] == null) continue;
                        string id = o["Identifier"] as string ?? "";
                        int cut = id.LastIndexOf('/', Math.Max(0, id.LastIndexOf('/') - 1));
                        list.Add(new SensorValue
                        {
                            Kind = kind, Label = (o["Name"] as string ?? "").Trim(), Value = Convert.ToDouble(o["Value"], CultureInfo.InvariantCulture),
                            Unit = kind == 1 ? "°C" : kind == 2 ? "rpm" : kind == 3 ? "W" : kind == 4 ? "MHz" : "%", Group = cut > 0 ? id.Substring(0, cut) : id,
                        });
                    }
                if (list.Count > 0) return list;
            }
            catch { }
            wmiRetryAt[name] = unchecked(Environment.TickCount + 30000); // not running: look again in 30 s
            return null;
        }

        // ---------- matching outside readings to the standard ones ----------

        // Ids for the extra readings; a label that appears twice gets its group in brackets.
        static void Unique(List<SensorValue> list)
        {
            var seen = new Dictionary<string, int>();
            foreach (SensorValue v in list) { int n; seen.TryGetValue(v.Label, out n); seen[v.Label] = n + 1; }
            var ids = new HashSet<string>();
            foreach (SensorValue v in list)
            {
                if (seen[v.Label] > 1 && v.Group.Length > 0) v.Label += " (" + Short(v.Group) + ")";
                string id = "x:" + v.Label;
                for (int n = 2; !ids.Add(id); n++) id = "x:" + v.Label + " " + n;
                v.Id = id;
            }
        }

        // "S.M.A.R.T.: WDC WD10EZEX-60M2NA0 (WD-WCC3F0RFSE79) [B:]" -> "WDC WD10EZEX-60M2NA0 B:"; "/nvme/0" -> "nvme 0".
        static string Short(string group)
        {
            string s = group;
            int colon = s.IndexOf(": ");
            if (colon > 0) s = s.Substring(colon + 2);
            if (s.StartsWith("/")) return s.Trim('/').Replace('/', ' ');
            string drive = "";
            int open = s.LastIndexOf('['), close = s.LastIndexOf(']');
            if (open >= 0 && close > open) { drive = " " + s.Substring(open + 1, close - open - 1); s = s.Substring(0, open); }
            int paren = s.IndexOf(" (");
            if (paren > 0) s = s.Substring(0, paren);
            s = s.Trim();
            if (s.Length > 24) s = s.Substring(0, 24).Trim();
            return s + drive;
        }

        // English labels first (LibreHardwareMonitor and HWiNFO's shared memory are always English); the
        // gadget values in the registry use HWiNFO's own language, so the sensor group decides after that.
        static readonly string[] CpuTemps = { "CPU (Tctl/Tdie)", "Core (Tctl/Tdie)", "CPU Package", "CPU Die (average)", "Core Max", "Core Average" };
        static readonly string[] BoardTemps = { "Motherboard", "Mainboard", "System", "System 1", "System1", "SYSTIN" };
        static readonly string[] SuperIo = { "NUVOTON", "NCT6", "NCT5", "ITE ", "IT86", "IT87", "FINTEK", "WINBOND", "/LPC/" };

        static bool CpuGroup(string g) { return g.StartsWith("CPU [") || g.Contains("/INTELCPU/") || g.Contains("/AMDCPU/"); }
        static bool GpuGroup(string g) { return g.StartsWith("GPU [") || g.StartsWith("DGPU [") || g.Contains("/GPU-") || g.Contains("/GPU/"); }
        static bool DriveGroup(string g) { return g.StartsWith("S.M.A.R.T.") || g.StartsWith("DRIVE:") || g.Contains("/NVME/") || g.Contains("/HDD/") || g.Contains("/SSD/") || g.Contains("/STORAGE/"); }
        static bool BoardGroup(string g) { foreach (string s in SuperIo) if (g.Contains(s)) return true; return false; }

        static void Map(Snapshot s, List<SensorValue> ext)
        {
            SensorValue cpu = Best(ext, CpuTemps, v => !GpuGroup(v.Group.ToUpperInvariant()));
            if (cpu == null) // a CPU sensor's package (or Tctl/Tdie) reading, in any language; else its warmest one
            {
                foreach (SensorValue v in ext)
                {
                    if (v.Kind != 1 || v.Value <= 0 || !CpuGroup(v.Group.ToUpperInvariant())) continue;
                    string label = v.Label.ToUpperInvariant();
                    bool package = label.Contains("PACKAGE") || label.Contains("TCTL") || label.Contains("TDIE");
                    if (cpu == null || package && !CpuPackage(cpu) || package == CpuPackage(cpu) && !package && v.Value > cpu.Value) cpu = v;
                }
            }
            if (cpu != null) Put(s, "cputemp", cpu.Value);
            SensorValue board = Best(ext, BoardTemps, v => true);
            if (board == null) // the first temperature of the motherboard's sensor chip that isn't the CPU's
                board = ext.Find(v => v.Kind == 1 && v.Value > 0 && BoardGroup(v.Group.ToUpperInvariant()) && !v.Label.ToUpperInvariant().Contains("CPU"));
            if (board != null) Put(s, "systemp", board.Value);
            double gpu = 0, fan = -1;
            var drives = new Dictionary<string, double>(); // drive (its sensor group) -> its warmest reading
            var cores = new List<double>();
            var dimms = new List<double>();
            var fans = new List<double>();
            foreach (SensorValue v in ext)
            {
                string label = v.Label.ToUpperInvariant(), group = v.Group.ToUpperInvariant();
                bool temp = v.Kind == 1 && v.Value > 0 && v.Value < 120;
                if (temp && (label.StartsWith("DRIVE TEMPERATURE") || DriveGroup(group)))
                {
                    double was;
                    drives[group] = drives.TryGetValue(group, out was) ? Math.Max(was, v.Value) : v.Value;
                }
                if (temp && gpu == 0 && GpuGroup(group) && !label.Contains("MEMORY") && !label.Contains("MEMORIA") && !label.Contains("HOT")) gpu = v.Value;
                if (temp && CpuGroup(group) && CoreTemp(label)) cores.Add(v.Value);
                if (temp && (label.Contains("DIMM") || group.Contains("DIMM") || group.Contains("/MEMORY"))) dimms.Add(v.Value);
                if (v.Kind == 2 && fan < 0 && GpuGroup(group)) fan = v.Value;
                if (v.Kind == 2 && v.Value > 0 && !GpuGroup(group)) fans.Add(v.Value);
            }
            // drives seen only by Windows (often NVMe, missing from HWiNFO's gadget values) join the ones the tool sees
            var all = new List<KeyValuePair<string, double>>();
            foreach (KeyValuePair<string, double> d in drives) all.Add(d);
            foreach (KeyValuePair<string, double> d in s.Drives)
            {
                string model = d.Key.ToUpperInvariant();
                bool seen = false;
                foreach (string group in drives.Keys) if (model.Length > 3 && group.Contains(model)) seen = true;
                if (!seen) all.Add(d);
            }
            PutDrives(s, all);
            if (gpu > 0) Put(s, "gputemp", gpu);
            if (fan >= 0) Put(s, "gpufan", fan);
            if (cores.Count > 0) Put(s, "cpuavg", Average(cores));
            if (dimms.Count > 0) Put(s, "ramtemp", Average(dimms));
            if (fans.Count > 0) Put(s, "fanavg", Average(fans));
        }

        static double Average(List<double> list) { double sum = 0; foreach (double d in list) sum += d; return sum / list.Count; }

        // "Core #0", "P-core 3", "Core 2 (CCD1)": one core's temperature, not a summary or a distance to TjMax.
        static bool CoreTemp(string label)
        {
            if (!label.Contains("CORE")) return false;
            foreach (string not in new[] { "MAX", "AVERAGE", "MEDIA", "TJMAX", "DISTAN", "PACKAGE", "TCTL", "TDIE", "MIN" })
                if (label.Contains(not)) return false;
            return true;
        }

        static bool CpuPackage(SensorValue v)
        {
            string label = v.Label.ToUpperInvariant();
            return label.Contains("PACKAGE") || label.Contains("TCTL") || label.Contains("TDIE");
        }

        // The first temperature, in order of preference, whose label is one of these.
        static SensorValue Best(List<SensorValue> ext, string[] labels, Predicate<SensorValue> also)
        {
            foreach (string want in labels)
                foreach (SensorValue v in ext)
                    if (v.Kind == 1 && v.Value > 0 && also(v) && (string.Equals(v.Label, want, StringComparison.OrdinalIgnoreCase) || v.Label.StartsWith(want + " (", StringComparison.OrdinalIgnoreCase)))
                        return v;
            return null;
        }
    }
}
