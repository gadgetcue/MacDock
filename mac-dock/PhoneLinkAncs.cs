// iPhone notifications over Bluetooth LE: Apple Notification Center Service (ANCS). The iPhone is paired in
// Windows' Bluetooth settings; we subscribe to its notification source and ask for each one's text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace MacDock
{
    static class PhoneLinkAncs
    {
        static readonly Guid ServiceId = new Guid("7905F431-B5CE-4E99-A40F-4B1E122D00D0");
        static readonly Guid SourceId = new Guid("9FBF120D-6301-42D9-8C58-25E699A21DBD");
        static readonly Guid DataId = new Guid("22EAC6E9-24D6-4BB5-BE44-B36ACE7C7BFB");
        static readonly Guid ControlId = new Guid("69D1D8F3-45E1-49A8-9821-9BBDFDAAD9D9");

        static volatile int generation;
        static bool running;
        static readonly object gate = new object();
        static readonly Queue<byte[]> events = new Queue<byte[]>();
        static readonly List<byte> data = new List<byte>();
        static readonly AutoResetEvent wake = new AutoResetEvent(false);
        static string status = "Not connected";

        public static string Status { get { return status; } }
        public static string DeviceId { get { return SetCfg.Get("phone-notifs-ios-id"); } }
        public static string DeviceName { get { return SetCfg.Get("phone-notifs-ios-name"); } }

        static void Say(string text) { if (status == text) return; status = text; PhoneLink.RaiseChanged(); }

        // Paired Bluetooth LE devices as (id, name). Blocks: call off the UI thread.
        public static List<KeyValuePair<string, string>> Paired()
        {
            var found = WinRt.Wait(DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)));
            return found.Where(d => !string.IsNullOrWhiteSpace(d.Name)).Select(d => new KeyValuePair<string, string>(d.Id, d.Name)).ToList();
        }

        public static void Start()
        {
            lock (gate)
            {
                if (running || DeviceId == null) return;
                running = true;
                int gen = ++generation;
                new Thread(() => Loop(gen)) { IsBackground = true, Name = "MacDock iPhone" }.Start();
            }
        }

        public static void Stop()
        {
            lock (gate)
            {
                if (!running) return;
                running = false;
                generation++;
                wake.Set();
            }
            Say("Not connected");
        }

        // One connection attempt after another for as long as the switch is on.
        static void Loop(int gen)
        {
            while (gen == generation)
            {
                BluetoothLEDevice device = null;
                var services = new List<GattDeviceService>();
                try
                {
                    Say("Connecting...");
                    device = WinRt.Wait(BluetoothLEDevice.FromIdAsync(DeviceId));
                    if (device == null) throw new InvalidOperationException("iPhone not found");
                    Session(gen, device, services);
                }
                catch (Exception ex) { Program.Log("iphone: " + ex.Message); if (gen == generation) Say("Not reachable, retrying"); }
                finally
                {
                    foreach (GattDeviceService s in services) try { s.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    if (device != null) device.Dispose();
                }
                for (int i = 0; i < 150 && gen == generation; i++) Thread.Sleep(100);
            }
        }

        static void Session(int gen, BluetoothLEDevice device, List<GattDeviceService> services)
        {
            // Keeps the LE link up: an iPhone paired mainly for audio otherwise drops it between requests.
            using (GattSession keep = WinRt.Wait(GattSession.FromDeviceIdAsync(device.BluetoothDeviceId)))
            {
                keep.MaintainConnection = true;
                Listen(gen, device, services);
            }
        }

        static void Listen(int gen, BluetoothLEDevice device, List<GattDeviceService> services)
        {
            var found = WinRt.Wait(device.GetGattServicesForUuidAsync(ServiceId, BluetoothCacheMode.Uncached));
            services.AddRange(found.Services);
            if (found.Status != GattCommunicationStatus.Success || services.Count == 0)
            {
                Program.Log("iphone: no ANCS service (" + found.Status + ", link " + device.ConnectionStatus + ")");
                Say("No notification service. Unlock the iPhone, or pair it again");
                return;
            }
            GattDeviceService ancs = services[0];
            var access = WinRt.Wait(ancs.RequestAccessAsync());
            var opened = WinRt.Wait(ancs.OpenAsync(GattSharingMode.SharedReadAndWrite));
            var all = WinRt.Wait(ancs.GetCharacteristicsAsync(BluetoothCacheMode.Uncached));
            GattCharacteristic source = all.Characteristics.FirstOrDefault(c => c.Uuid == SourceId),
                dataSource = all.Characteristics.FirstOrDefault(c => c.Uuid == DataId), control = all.Characteristics.FirstOrDefault(c => c.Uuid == ControlId);
            if (source == null || dataSource == null || control == null)
            {
                Program.Log("iphone: ANCS incomplete: access " + access + ", open " + opened + ", read " + all.Status + " " + all.ProtocolError + ", link " + device.ConnectionStatus
                    + ", characteristics [" + string.Join(" ", all.Characteristics.Select(c => c.Uuid.ToString().Substring(0, 8))) + "]");
                Say("Turn on Share System Notifications on the iPhone");
                return;
            }
            lock (events) { events.Clear(); data.Clear(); }
            Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> onSource = (c, e) => { lock (events) { if (events.Count < 100) events.Enqueue(Bytes(e.CharacteristicValue)); } wake.Set(); };
            Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> onData = (c, e) => { lock (events) { if (data.Count < 65536) data.AddRange(Bytes(e.CharacteristicValue)); } wake.Set(); };
            dataSource.ValueChanged += onData;
            source.ValueChanged += onSource;
            try
            {
                Subscribe(dataSource);
                Subscribe(source);
                Program.Log("iphone: subscribed to notifications");
                Say("Connected");
                int quiet = 0;
                while (gen == generation)
                {
                    byte[] e = null;
                    lock (events) if (events.Count > 0) e = events.Dequeue();
                    if (e != null) { Handle(gen, control, e); continue; }
                    wake.WaitOne(1000);
                    if (device.ConnectionStatus == BluetoothConnectionStatus.Connected) quiet = 0;
                    else if (++quiet > 5) { Say("Disconnected, retrying"); return; }
                }
            }
            finally
            {
                try { source.ValueChanged -= onSource; dataSource.ValueChanged -= onData; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        static void Subscribe(GattCharacteristic c)
        {
            var r = WinRt.Wait(c.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify));
            if (r != GattCommunicationStatus.Success) throw new InvalidOperationException("Could not subscribe (" + r + ")");
        }

        static byte[] Bytes(IBuffer b)
        {
            var a = new byte[b.Length];
            using (DataReader r = DataReader.FromBuffer(b)) r.ReadBytes(a);
            return a;
        }

        // Notification Source: event, flags, category, count, 4-byte uid.
        static void Handle(int gen, GattCharacteristic control, byte[] e)
        {
            if (e.Length < 8) return;
            uint uid = BitConverter.ToUInt32(e, 4);
            if (e[0] == 2) { PhoneLink.Gone("ancs:" + uid); return; }
            bool quietly = (e[1] & (1 | 4)) != 0; // silent, or already there before we connected

            // No names or text in the log: only what arrived and whether its details could be read.
            Program.Log("iphone: event " + e[0] + ", flags " + e[1] + ", category " + e[2]);
            lock (events) data.Clear();
            var w = new DataWriter();
            w.WriteBytes(Request(uid));
            var asked = WinRt.Wait(control.WriteValueWithResultAsync(w.DetachBuffer()));
            if (asked.Status != GattCommunicationStatus.Success) { Program.Log("iphone: details request failed (" + asked.Status + " " + asked.ProtocolError + ")"); return; }
            var until = DateTime.UtcNow.AddSeconds(5);
            while (gen == generation && DateTime.UtcNow < until)
            {
                Dictionary<int, string> a;
                lock (events) a = ParseAttributes(data.ToArray(), uid);
                if (a == null) { wake.WaitOne(100); continue; }
                string app = a[0].Length == 0 ? DeviceName ?? "iPhone" : AppName(a[0]), title = a[1], body = a[3];
                if (e[2] == 1 && body.Length == 0) body = "Incoming call";
                if (title.Length == 0 && body.Length == 0) { Program.Log("iphone: empty notification"); return; }
                Program.Log("iphone: showing one from " + app);
                PhoneLink.Post("ancs:" + uid, app, DeviceName ?? "iPhone", title, body, ParseDate(a[5]), !quietly);
                return;
            }
            Program.Log("iphone: no details within 5 s (" + data.Count + " bytes)");
        }

        // Get Notification Attributes: app id, title (max 200), message (max 2000), date.
        static byte[] Request(uint uid)
        {
            var b = new List<byte> { 0 };
            b.AddRange(BitConverter.GetBytes(uid));
            b.AddRange(new byte[] { 0, 1, 200, 0, 3, 0xD0, 0x07, 5 });
            return b.ToArray();
        }

        // The answer may arrive in pieces: null until all four attributes are complete.
        static Dictionary<int, string> ParseAttributes(byte[] d, uint uid)
        {
            if (d.Length < 5 || d[0] != 0 || BitConverter.ToUInt32(d, 1) != uid) return null;
            var a = new Dictionary<int, string>();
            for (int at = 5; at + 3 <= d.Length; )
            {
                int id = d[at], len = d[at + 1] | (d[at + 2] << 8);
                at += 3;
                if (at + len > d.Length) return null;
                a[id] = Encoding.UTF8.GetString(d, at, len);
                at += len;
            }
            return a.ContainsKey(0) && a.ContainsKey(1) && a.ContainsKey(3) && a.ContainsKey(5) ? a : null;
        }

        static DateTime ParseDate(string s)
        {
            DateTime t;
            return DateTime.TryParseExact(s, "yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t) ? t : DateTime.Now;
        }

        static string AppName(string bundle)
        {
            switch (bundle)
            {
                case "com.apple.MobileSMS": return "Messages";
                case "com.apple.mobilephone": return "Phone";
                case "com.apple.facetime": return "FaceTime";
                case "com.apple.mobilemail": return "Mail";
                case "com.apple.mobilecal": return "Calendar";
                case "com.apple.reminders": return "Reminders";
                case "net.whatsapp.WhatsApp": return "WhatsApp";
                case "ph.telegra.Telegraph": return "Telegram";
                case "com.burbn.instagram": return "Instagram";
                case "com.google.Gmail": return "Gmail";
                case "com.google.ios.youtube": return "YouTube";
                case "com.facebook.Messenger": return "Messenger";
                case "com.facebook.Facebook": return "Facebook";
                case "com.toyopagroup.picaboo": return "Snapchat";
                case "com.atebits.Tweetie2": return "X";
                case "com.hammerandchisel.discord": return "Discord";
                case "com.tinyspeck.chatlyio": return "Slack";
                case "com.microsoft.Office.Outlook": return "Outlook";
                case "com.microsoft.skype.teams": return "Teams";
            }
            string tail = (bundle ?? "").Split('.').Last();
            return tail.Length == 0 ? "iPhone" : char.ToUpperInvariant(tail[0]) + tail.Substring(1);
        }

        public static IEnumerable<string> SelfTest()
        {
            var r = new List<string>();
            Action<string, bool> check = (name, ok) => r.Add((ok ? "ok   " : "FAIL ") + name);
            var b = new List<byte> { 0, 7, 0, 0, 0 };
            Action<byte, string> add = (id, text) => { byte[] t = Encoding.UTF8.GetBytes(text); b.Add(id); b.Add((byte)t.Length); b.Add(0); b.AddRange(t); };
            add(0, "net.whatsapp.WhatsApp"); add(1, "Sam"); add(3, "héllo"); add(5, "20261202T101500");
            var a = ParseAttributes(b.ToArray(), 7);
            check("ancs attributes", a != null && AppName(a[0]) == "WhatsApp" && a[1] == "Sam" && a[3] == "héllo" && ParseDate(a[5]).Hour == 10);
            check("ancs partial", ParseAttributes(b.Take(b.Count - 3).ToArray(), 7) == null);
            check("ancs other uid", ParseAttributes(b.ToArray(), 8) == null);
            check("ancs request", Request(7).Length == 13 && Request(7)[1] == 7);
            return r;
        }
    }
}
