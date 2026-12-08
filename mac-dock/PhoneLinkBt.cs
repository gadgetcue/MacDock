// Android calls and texts over classic Bluetooth, with no app on the phone: the PC opens the services the phone
// already offers to car kits. Calls: Hands-Free (caller ID). SMS: Message Access Profile (inbox listing, polled).
// Only the phone chosen in Settings is contacted. Nothing is written to disk or logged from messages or calls.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Foundation;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace MacDock
{
    static class PhoneLinkBt
    {
        const uint CallService = 0x111F, SmsService = 0x1132;

        static readonly object gate = new object();
        static Session session;
        static string status = "Not connected";

        public static string Status { get { return status; } }
        public static string Address { get { return SetCfg.Get("phone-notifs-android-addr"); } }
        public static string DeviceName { get { return SetCfg.Get("phone-notifs-android-name"); } }

        static void Say(string text) { if (status == text) return; status = text; Program.Log("android: " + text); PhoneLink.RaiseChanged(); }

        public static void Start()
        {
            lock (gate)
            {
                if (session != null || Address == null) return;
                ulong address;
                if (!ulong.TryParse(Address, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address)) return;
                session = new Session { Address = address, Name = DeviceName ?? "Android" };
                Say("Connecting...");
                Session s = session;
                new Thread(() => Run(s, Calls)) { IsBackground = true, Name = "MacDock Android calls" }.Start();
                new Thread(() => Run(s, Texts)) { IsBackground = true, Name = "MacDock Android SMS" }.Start();
            }
        }

        public static void Stop()
        {
            lock (gate)
            {
                if (session != null) session.Close();
                session = null;
            }
            Say("Not connected");
        }

        // One Start..Stop: closing it ends both threads, also in the middle of a read.
        sealed class Session
        {
            public ulong Address;
            public string Name;
            public readonly ManualResetEvent Stopped = new ManualResetEvent(false);
            public bool CallsUp, SmsUp, CallsTried, SmsTried;
            readonly List<StreamSocket> sockets = new List<StreamSocket>();

            public bool Done { get { return Stopped.WaitOne(0); } }
            public void Add(StreamSocket s) { lock (sockets) { if (Done) { s.Dispose(); throw new OperationCanceledException(); } sockets.Add(s); } }
            public void Drop(StreamSocket s) { lock (sockets) sockets.Remove(s); try { s.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
            public void Close()
            {
                lock (sockets)
                {
                    Stopped.Set();
                    foreach (StreamSocket s in sockets) try { s.Dispose(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    sockets.Clear();
                }
            }
        }

        static void Report(Session s)
        {
            lock (gate)
            {
                if (s != session || !s.CallsTried || !s.SmsTried) return;
                Say(s.CallsUp && s.SmsUp ? "Connected: calls and SMS" : s.CallsUp ? "Calls only: allow Message access" : s.SmsUp ? "Connected: SMS only" : "Phone not reachable");
            }
        }

        // Keeps one service connected until the session is closed, backing off up to a minute.
        static void Run(Session s, Func<Session, StreamSocket, int> serve)
        {
            bool calls = serve == (Func<Session, StreamSocket, int>)Calls;
            int wait = 5;
            string lastError = null;
            while (!s.Done)
            {
                StreamSocket socket = null;
                int pause = 0;
                try
                {
                    socket = Connect(s, calls ? CallService : SmsService);
                    pause = serve(s, socket);
                }
                catch (Exception ex)
                {
                    if (!s.Done && lastError != ex.Message) { lastError = ex.Message; Program.Log("android " + (calls ? "calls: " : "sms: ") + ex.Message.Trim()); }
                }
                if (socket != null) s.Drop(socket);
                if (s.Done) return;
                if (pause == 0)
                {
                    if (calls) { s.CallsUp = false; s.CallsTried = true; } else { s.SmsUp = false; s.SmsTried = true; }
                    Report(s);
                    pause = wait;
                    wait = Math.Min(wait * 2, 60);
                }
                else wait = 5; // left on purpose (a call): still counts as connected
                if (s.Stopped.WaitOne(pause * 1000)) return;
            }
        }

        static void Finish(IAsyncInfo op, Session s, int seconds)
        {
            for (int i = 0; op.Status == AsyncStatus.Started; i++)
            {
                if (s.Stopped.WaitOne(20) || (seconds > 0 && i > seconds * 50)) { op.Cancel(); throw new TimeoutException("no answer from the phone"); }
            }
            if (op.Status != AsyncStatus.Completed) throw new IOException(op.ErrorCode == null ? "cancelled" : op.ErrorCode.Message);
        }

        static StreamSocket Connect(Session s, uint id)
        {
            var find = BluetoothDevice.FromBluetoothAddressAsync(s.Address);
            Finish(find, s, 30);
            BluetoothDevice device = find.GetResults();
            if (device == null) throw new IOException("the phone is not paired");
            using (device)
            {
                var query = device.GetRfcommServicesForIdAsync(RfcommServiceId.FromShortId(id), BluetoothCacheMode.Uncached);
                Finish(query, s, 30);
                var found = query.GetResults();
                if (found.Services.Count == 0) throw new IOException("the phone is out of reach or does not offer this");
                var socket = new StreamSocket();
                s.Add(socket);
                var connect = socket.ConnectAsync(found.Services[0].ConnectionHostName, found.Services[0].ConnectionServiceName, SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication);
                try { Finish(connect, s, 30); }
                catch { s.Drop(socket); throw; }
                return socket;
            }
        }

        static void Write(Session s, DataWriter w, byte[] bytes)
        {
            w.WriteBytes(bytes);
            var store = w.StoreAsync();
            Finish(store, s, 20);
        }

        // ---- calls (Hands-Free) ----

        // The link is dropped as soon as the caller is known, so the phone never has this PC as a headset
        // to send the call's sound to. Returns the seconds to stay away (0: the link failed).
        static int Calls(Session s, StreamSocket socket)
        {
            var w = new DataWriter(socket.OutputStream);
            var r = new DataReader(socket.InputStream) { InputStreamOptions = InputStreamOptions.Partial };
            var pending = new StringBuilder();
            Func<int, string> next = seconds =>
            {
                while (true)
                {
                    string all = pending.ToString();
                    int end = all.IndexOfAny(new[] { '\r', '\n' });
                    if (end >= 0) { pending.Remove(0, end + 1); if (end > 0) return all.Substring(0, end); continue; }
                    if (pending.Length > 4096) throw new IOException("bad data from the phone");
                    var load = r.LoadAsync(512);
                    Finish(load, s, seconds);
                    if (load.GetResults() == 0) throw new IOException("the phone closed the link");
                    var bytes = new byte[r.UnconsumedBufferLength];
                    r.ReadBytes(bytes);
                    pending.Append(Encoding.UTF8.GetString(bytes));
                }
            };
            var seen = new List<string>();
            Func<string, string> ask = command =>
            {
                Write(s, w, Encoding.ASCII.GetBytes(command + "\r"));
                string info = "";
                while (true)
                {
                    string line = next(20);
                    if (line == "OK") return info;
                    if (line == "ERROR") throw new IOException("the phone refused " + command);
                    if (line.StartsWith("+") && !line.StartsWith("+CIEV")) info = line;
                    else seen.Add(line);
                }
            };
            ask("AT+BRSF=4"); // caller ID only
            string[] indicators = Regex.Matches(ask("AT+CIND=?"), "\\(\"([a-z]+)\"").Cast<Match>().Select(m => m.Groups[1].Value).ToArray();
            string[] values = ask("AT+CIND?").Replace("+CIND:", "").Split(',');
            ask("AT+CMER=3,0,0,1");
            ask("AT+CLIP=1");
            s.CallsUp = true; s.CallsTried = true; Report(s);
            // Already in a call: leave at once.
            int call = Array.IndexOf(indicators, "call");
            if (call >= 0 && call < values.Length && values[call].Trim() == "1") return 30;
            bool ringing = false;
            while (true)
            {
                string line;
                if (seen.Count > 0) { line = seen[0]; seen.RemoveAt(0); }
                else line = next(ringing ? 8 : 0);
                if (line.StartsWith("+CLIP:")) { Ring(s, line); return 60; }
                if (line == "RING") { if (ringing) { Ring(s, ""); return 60; } ringing = true; }
            }
        }

        // +CLIP: "number",type[,subaddress,type[,"name"]]
        static string[] Caller(string clip)
        {
            var m = Regex.Match(clip, "^\\+CLIP:\\s*\"([^\"]*)\"(?:,[^,]*(?:,[^,]*,[^,]*,\"([^\"]*)\")?)?");
            return new[] { m.Groups[1].Value, m.Groups[2].Value };
        }

        static void Ring(Session s, string clip)
        {
            string[] c = Caller(clip);
            string who = c[1].Length > 0 ? c[1] : c[0].Length > 0 ? c[0] : "Unknown caller";
            PhoneLink.Post("bt:call:" + DateTime.Now.Ticks, "Phone", s.Name, who, "Incoming call", DateTime.Now, true);
        }

        // ---- SMS (Message Access Profile over OBEX) ----

        static readonly byte[] MapTarget = { 0xbb, 0x58, 0x2b, 0x40, 0x42, 0x0c, 0x11, 0xdb, 0xb0, 0xde, 0x08, 0x00, 0x20, 0x0c, 0x9a, 0x66 };

        static byte[] Header(byte id, byte[] value)
        {
            int n = value.Length + 3;
            return new[] { id, (byte)(n >> 8), (byte)n }.Concat(value).ToArray();
        }

        static byte[] NameHeader(string name) { return Header(0x01, Encoding.BigEndianUnicode.GetBytes(name + "\0")); }

        // Value of the header with this id (null if absent), starting at offset.
        static byte[] Find(byte[] packet, int offset, byte id)
        {
            for (int i = offset; i < packet.Length; )
            {
                int kind = packet[i] & 0xC0;
                int length = kind == 0xC0 ? 5 : kind == 0x80 ? 2 : i + 2 < packet.Length ? packet[i + 1] << 8 | packet[i + 2] : 0;
                if (length < 2 || i + length > packet.Length) return null;
                int head = kind >= 0x80 ? 1 : 3;
                if (packet[i] == id) return packet.Skip(i + head).Take(length - head).ToArray();
                i += length;
            }
            return null;
        }

        static byte[] Load(Session s, DataReader r, int count)
        {
            var load = r.LoadAsync((uint)count);
            Finish(load, s, 40);
            if (load.GetResults() < count) throw new IOException("the phone closed the link");
            var bytes = new byte[count];
            r.ReadBytes(bytes);
            return bytes;
        }

        // Sends one OBEX request; returns the response code followed by its data.
        static byte[] Obex(Session s, DataWriter w, DataReader r, byte op, byte[] body)
        {
            int length = body.Length + 3;
            Write(s, w, new[] { op, (byte)(length >> 8), (byte)length }.Concat(body).ToArray());
            byte[] head = Load(s, r, 3);
            int rest = (head[1] << 8 | head[2]) - 3;
            return new[] { head[0] }.Concat(rest > 0 ? Load(s, r, rest) : new byte[0]).ToArray();
        }

        static int Texts(Session s, StreamSocket socket)
        {
            var w = new DataWriter(socket.OutputStream);
            var r = new DataReader(socket.InputStream);
            // Version 1.0, no flags, 8 KB packets. The phone stays silent until "Message access" is allowed.
            byte[] res = Obex(s, w, r, 0x80, new byte[] { 0x10, 0, 0x20, 0 }.Concat(Header(0x46, MapTarget)).ToArray());
            byte[] id = res[0] == 0xA0 ? Find(res, 5, 0xCB) : null;
            if (id == null) throw new IOException("Message access was refused");
            byte[] connection = new byte[] { 0xCB }.Concat(id).ToArray();
            foreach (string folder in new[] { "telecom", "msg" })
                if (Obex(s, w, r, 0x85, new byte[] { 2, 0 }.Concat(connection).Concat(NameHeader(folder)).ToArray())[0] != 0xA0)
                    throw new IOException("the phone has no message folder");
            // MaxListCount 10, SubjectLength 255.
            byte[] list = connection.Concat(Header(0x42, Encoding.ASCII.GetBytes("x-bt/MAP-msg-listing\0"))).Concat(NameHeader("inbox"))
                .Concat(Header(0x4C, new byte[] { 0x01, 2, 0, 10, 0x13, 1, 255 })).ToArray();
            HashSet<string> known = null;
            do
            {
                var xml = new MemoryStream();
                res = Obex(s, w, r, 0x83, list);
                while (true)
                {
                    byte[] part = Find(res, 1, 0x48) ?? Find(res, 1, 0x49);
                    if (part != null) xml.Write(part, 0, part.Length);
                    if (res[0] != 0x90) break;
                    if (xml.Length > 262144) throw new IOException("message list too large");
                    res = Obex(s, w, r, 0x83, connection);
                }
                if (res[0] != 0xA0) throw new IOException("the phone would not list messages");
                List<Text> texts = Listing(xml.ToArray());
                if (!s.SmsUp) { s.SmsUp = true; s.SmsTried = true; Report(s); }
                // The first list is what was already there.
                if (known != null)
                    foreach (Text t in texts.AsEnumerable().Reverse())
                        if (!t.Read && !known.Contains(t.Handle))
                            PhoneLink.Post("bt:sms:" + t.Handle, "Messages", s.Name, t.From, t.Body, t.Time, true);
                if (known == null) known = new HashSet<string>();
                foreach (Text t in texts) known.Add(t.Handle);
            }
            while (!s.Stopped.WaitOne(15000));
            return 0;
        }

        sealed class Text { public string Handle, From, Body; public DateTime Time; public bool Read; }

        static List<Text> Listing(byte[] xml)
        {
            var result = new List<Text>();
            if (xml.Length == 0) return result;
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false }))
                doc.Load(reader);
            foreach (XmlElement m in doc.GetElementsByTagName("msg"))
            {
                string from = m.GetAttribute("sender_name");
                if (from.Length == 0) from = m.GetAttribute("sender_addressing");
                DateTime time;
                string stamp = m.GetAttribute("datetime");
                if (stamp.Length < 15 || !DateTime.TryParseExact(stamp.Substring(0, 15), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) time = DateTime.Now;
                result.Add(new Text { Handle = m.GetAttribute("handle"), From = from.Length > 0 ? from : "Message", Body = m.GetAttribute("subject"), Time = time, Read = m.GetAttribute("read") == "yes" });
            }
            return result;
        }

        public static IEnumerable<string> SelfTest()
        {
            var r = new List<string>();
            Action<string, bool> check = (name, ok) => r.Add((ok ? "ok   " : "FAIL ") + name);
            string[] c = Caller("+CLIP: \"+15550100\",145,,,\"Sam\"");
            check("android caller id", c[0] == "+15550100" && c[1] == "Sam" && Caller("+CLIP: \"123\",129")[0] == "123");
            List<Text> t = Listing(Encoding.UTF8.GetBytes("<MAP-msg-listing version=\"1.0\"><msg handle=\"A1\" subject=\"hi\" datetime=\"20261204T101500\" sender_name=\"Sam\" read=\"no\"/></MAP-msg-listing>"));
            check("android message list", t.Count == 1 && t[0].Handle == "A1" && t[0].From == "Sam" && t[0].Body == "hi" && !t[0].Read && t[0].Time.Hour == 10);
            byte[] packet = new byte[] { 0xA0, 0xCB, 0, 0, 0, 7 }.Concat(Header(0x49, new byte[] { 65 })).ToArray();
            check("android obex headers", Find(packet, 1, 0xCB)[3] == 7 && Find(packet, 1, 0x49)[0] == 65 && Find(packet, 1, 0x48) == null);
            return r;
        }
    }
}
