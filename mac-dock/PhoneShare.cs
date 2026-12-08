using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace MacDock
{
    // "File Share": a small web page on this PC that any phone or computer (iPhone, Android, Mac, PC) opens in its browser (QR or typed address), to download the chosen files or
    // upload its own. (Real AirDrop needs Apple's AWDL radio protocol, which Windows Wi-Fi drivers do not provide.)
    // Off until the user turns it on; it listens only while the Control Center card is open, only on the LAN address, only answers
    // private addresses, and every request must carry the random key from the QR code.
    sealed partial class PhoneShareServer : IDisposable
    {
        public const string Key = "phone-share";
        public static bool Enabled { get { return SetCfg.GetBool(Key, false); } set { SetCfg.SetBool(Key, value); } }

        // Where received files go: the folder chosen in Settings (any drive), else Downloads\Device Share. Files already saved stay where they are.
        public const string FolderKey = "share-folder";
        public static string DefaultDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Device Share"); } }
        public static string ChosenDir { get { string d = SetCfg.Get(FolderKey); return string.IsNullOrWhiteSpace(d) ? DefaultDir : d; } }
        public static string ChooseDir(string folder) { string why = ShotFolder.Problem(folder); if (why == null) SetCfg.Set(FolderKey, folder, true); return why; }
        public static void ResetDir() { SetCfg.Set(FolderKey, null, true); }

        const int MaxClients = 8;
        readonly object gate = new object();
        readonly List<KeyValuePair<string, string>> files = new List<KeyValuePair<string, string>>(); // shown name, full path
        readonly List<TcpClient> clients = new List<TcpClient>();
        TcpListener listener;
        string token;
        volatile bool stopped;
        int active;

        public string SaveDir { get { return ChosenDir; } }
        public string Url { get; private set; }
        public volatile string Status = "Waiting for the other device";
        readonly TransferMeter meter = new TransferMeter();
        public int Progress { get { return meter.Percent; } } // of the running transfers, -1 = none
        volatile string doing = ""; // what is being transferred now
        public string Headline { get { return Progress < 0 ? Summary : doing; } }
        public string Note { get { return Progress < 0 ? Status : meter.Detail; } } // while transferring: percent, speed, amount
        public string Address { get; private set; } // short form to type; asks for Code
        public string Code { get; private set; }
        int wrong;
        public DateTime LastUse = DateTime.UtcNow;
        public bool Busy { get { return active > 0; } }

        public int Count { get { lock (gate) return files.Count; } }
        public string Summary
        {
            get
            {
                lock (gate)
                    return files.Count == 0 ? "No files yet: add some to send"
                        : files.Count == 1 ? Path.GetFileName(files[0].Value) : files.Count + " files ready to download";
            }
        }

        public void Add(string[] paths)
        {
            var more = LocalSendNode.Expand(paths).Select(f => new KeyValuePair<string, string>(f.Value, f.Key)).ToList(); // folders become their files; Expand gives (path, name)
            lock (gate)
                foreach (var f in more)
                    if (!files.Any(x => string.Equals(x.Value, f.Value, StringComparison.OrdinalIgnoreCase))) files.Add(f);
        }

        // The LAN address the iPhone can reach: Wi-Fi first, then wired; adapters with a gateway before ones without (hotspot).
        static IPAddress LanAddress()
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || n.NetworkInterfaceType == NetworkInterfaceType.Ethernet))
                .Select(n => new { n, p = n.GetIPProperties() })
                .OrderByDescending(x => x.p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .ThenByDescending(x => x.n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .SelectMany(x => x.p.UnicastAddresses.Select(u => u.Address))
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && Private(a) && a.GetAddressBytes()[0] != 169);
        }

        static bool Private(IPAddress a)
        {
            byte[] b = a.GetAddressBytes();
            return b.Length == 4 && (b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
        }

        // False (with Status set) when there is no local network or no free port.
        public bool Start()
        {
            IPAddress ip = LanAddress();
            if (ip == null) { Status = "Connect this PC to the same Wi-Fi as the other device"; return false; }
            var random = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                var four = new byte[4]; rng.GetBytes(four);
                Code = (100000 + BitConverter.ToUInt32(four, 0) % 900000).ToString();
                rng.GetBytes(random);
            }
            token = Convert.ToBase64String(random).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            for (int port = 53330; port < 53340 && listener == null; port++)
            {
                try { var l = new TcpListener(ip, port); l.Start(); listener = l; Address = ip + ":" + port; Url = "http://" + Address + "/" + token + "/"; }
                catch (SocketException ex) { Program.Log("phoneshare port " + port + ": " + ex.Message); }
            }
            if (listener == null) { Status = "No free network port"; return false; }
            new Thread(Accept) { IsBackground = true, Name = "phone-share" }.Start();
            Program.Log("phoneshare listening on " + ip);
            return true;
        }

        public void Dispose()
        {
            stopped = true;
            try { if (listener != null) listener.Stop(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            lock (gate) foreach (TcpClient c in clients.ToArray()) c.Close();
        }

        void Accept()
        {
            while (!stopped)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch (Exception ex) { if (!stopped) Program.Log("phoneshare accept: " + ex.Message); return; }
                var from = c.Client.RemoteEndPoint as IPEndPoint;
                lock (gate)
                {
                    if (from == null || !Private(from.Address) || clients.Count >= MaxClients) { c.Close(); continue; }
                    clients.Add(c);
                }
                new Thread(() => Serve(c)) { IsBackground = true, Name = "phone-share-client" }.Start();
            }
        }

        void Serve(TcpClient c)
        {
            try
            {
                c.ReceiveTimeout = c.SendTimeout = 30000;
                c.SendBufferSize = 1 << 20; // the 64 KB default holds Wi-Fi downloads back; receiving is left to Windows auto-tuning
                using (NetworkStream s = c.GetStream()) Handle(s);
            }
            catch (Exception ex) { if (!stopped) Program.Log("phoneshare request: " + ex.Message); }
            finally { lock (gate) clients.Remove(c); c.Close(); }
        }

        void Handle(NetworkStream s)
        {
            // Headers: at most 8 KB within 15 s; bytes read past them belong to the body.
            var buf = new byte[8192];
            int have = 0, end = -1;
            DateTime until = DateTime.UtcNow.AddSeconds(15);
            while (end < 0)
            {
                int n = have < buf.Length && DateTime.UtcNow < until ? s.Read(buf, have, buf.Length - have) : 0;
                if (n <= 0) return;
                have += n;
                for (int i = 0; i + 3 < have && end < 0; i++)
                    if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10) end = i + 4;
            }
            string[] head = Encoding.ASCII.GetString(buf, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            string[] first = head[0].Split(' ');
            if (first.Length >= 2 && first[0] == "GET" && (first[1] == "/" || first[1].StartsWith("/?c=", StringComparison.Ordinal))) { Enter(s, first[1]); return; }
            if (first.Length < 2 || !first[1].StartsWith("/" + token + "/", StringComparison.Ordinal)) { Reply(s, "404 Not Found", "text/plain", "Not found"); return; }
            string method = first[0], path = first[1].Substring(token.Length + 2);
            if (path != "stat") LastUse = DateTime.UtcNow; // an open page polls "stat": that alone is idle

            if (method == "GET" && path == "") Reply(s, "200 OK", "text/html; charset=utf-8", Page());
            else if (method == "GET" && path == "stat") Reply(s, "200 OK", "application/json; charset=utf-8", Stat());
            else if (method == "GET" && path.StartsWith("f/", StringComparison.Ordinal)) Download(s, path.Substring(2));
            else if (method == "POST" && path.StartsWith("u?n=", StringComparison.Ordinal))
            {
                long length = -1;
                foreach (string h in head)
                    if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) long.TryParse(h.Substring(15).Trim(), out length);
                if (length < 0) { Reply(s, "411 Length Required", "text/plain", "Length required"); return; }
                Upload(s, Uri.UnescapeDataString(path.Substring(4)), length, buf, end, have - end);
            }
            else Reply(s, "404 Not Found", "text/plain", "Not found");
        }

        // The typed address: the code shown on the PC leads to the keyed page. Five wrong codes end it for this session.
        void Enter(Stream s, string asked)
        {
            bool locked, right = false;
            lock (gate)
            {
                locked = wrong >= 5;
                if (!locked && asked.Length > 4) { right = asked.Substring(4) == Code; if (!right) wrong++; }
            }
            if (right) { Header(s, "303 See Other", "text/plain", 0, "Location: /" + token + "/\r\n"); return; }
            Reply(s, "200 OK", "text/html; charset=utf-8", CodePage(locked, asked.Length > 4));
        }

        // What the open page polls: file count, percent, status line, speed line.
        string Stat()
        {
            int percent = Progress;
            return new JavaScriptSerializer().Serialize(new { n = Count, p = percent, s = percent < 0 ? Status : doing, d = percent < 0 ? "" : meter.Detail });
        }

        static void Header(Stream s, string status, string type, long length, string extra)
        {
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + length
                + "\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n" + extra + "\r\n");
            s.Write(h, 0, h.Length);
        }

        static void Reply(Stream s, string status, string type, string body)
        {
            byte[] b = Encoding.UTF8.GetBytes(body);
            Header(s, status, type, b.Length, "");
            s.Write(b, 0, b.Length);
        }

        void Download(Stream s, string index)
        {
            int i;
            string path = null;
            lock (gate) if (int.TryParse(index, out i) && i >= 0 && i < files.Count) path = files[i].Value;
            if (path == null || !File.Exists(path)) { Reply(s, "404 Not Found", "text/plain", "Not found"); return; }
            string name = Path.GetFileName(path);
            Interlocked.Increment(ref active);
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan))
                {
                    Header(s, "200 OK", "application/octet-stream", f.Length, "Content-Disposition: attachment; filename*=UTF-8''" + Uri.EscapeDataString(name) + "\r\n");
                    var time = Stopwatch.StartNew();
                    long length = f.Length;
                    Copy(f, s, length, "Sending " + name);
                    Status = "Sent " + name + Average(length, time);
                }
            }
            catch { Status = "Sending stopped: " + name; throw; }
            finally { Interlocked.Decrement(ref active); LastUse = DateTime.UtcNow; }
        }

        static string Average(long bytes, Stopwatch time)
        {
            double secs = time.Elapsed.TotalSeconds;
            return secs < 0.5 ? "" : " · " + TransferMeter.Size((long)(bytes / secs)) + "/s";
        }

        // Reads on a second thread while this one writes, so the disk and the network work at the same time.
        void Copy(Stream from, Stream to, long total, string what)
        {
            const int Block = 1 << 20, Enough = 1 << 18;
            var free = new BlockingCollection<byte[]>();
            var full = new BlockingCollection<KeyValuePair<byte[], int>>();
            var cancel = new CancellationTokenSource();
            Exception failed = null;
            for (int i = total > Block ? 4 : 1; i > 0; i--) free.Add(new byte[(int)Math.Max(1, Math.Min(Block, total))]);
            var reader = new Thread(() =>
            {
                try
                {
                    long left = total;
                    while (left > 0)
                    {
                        byte[] b = free.Take(cancel.Token);
                        int have = 0;
                        while (have < Enough && have < b.Length && left > 0)
                        {
                            int n = from.Read(b, have, (int)Math.Min(b.Length - have, left));
                            if (n <= 0) throw new IOException("connection closed early");
                            have += n; left -= n;
                        }
                        full.Add(new KeyValuePair<byte[], int>(b, have));
                    }
                }
                catch (Exception ex) { failed = ex; }
                finally { full.CompleteAdding(); }
            }) { IsBackground = true, Name = "phone-share-read" };
            long done = 0;
            doing = what;
            meter.Begin(total);
            try
            {
                reader.Start();
                try
                {
                    foreach (var part in full.GetConsumingEnumerable())
                    {
                        to.Write(part.Key, 0, part.Value);
                        done += part.Value;
                        meter.Add(part.Value);
                        free.Add(part.Key);
                        LastUse = DateTime.UtcNow;
                    }
                }
                finally { cancel.Cancel(); reader.Join(2000); }
                if (failed != null) throw new IOException(failed.Message, failed);
            }
            finally { meter.End(total - done); }
        }

        static string SafeName(string name)
        {
            foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
            name = name.Trim().TrimEnd('.', ' ').TrimStart('.');
            if (name.Length > 150) name = name.Substring(name.Length - 150);
            if (name.Length == 0) return "file";
            string stem = name.Split('.')[0].Trim().ToUpperInvariant();
            bool device = stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL"
                || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
            return device ? "_" + name : name;
        }

        void Upload(Stream s, string asked, long length, byte[] buf, int offset, int extra)
        {
            string name = SafeName(asked);
            string dir = SaveDir, fell = "";
            string why = ShotFolder.Problem(dir);
            if (why != null) { Program.Log("phoneshare folder " + dir + ": " + why); dir = DefaultDir; fell = " (saved to Downloads)"; }
            Directory.CreateDirectory(dir);
            string root = Path.GetPathRoot(dir);
            if (!root.StartsWith(@"\\") && length > new DriveInfo(root).AvailableFreeSpace - (200L << 20)) { Reply(s, "507 Insufficient Storage", "text/plain", "Not enough space"); return; }
            string part = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".part");
            Interlocked.Increment(ref active);
            try
            {
                var time = Stopwatch.StartNew();
                using (var f = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.SequentialScan))
                {
                    f.SetLength(length); // one allocation instead of growing block by block
                    int head = (int)Math.Min(extra, length);
                    f.Write(buf, offset, head);
                    if (length > head) Copy(s, f, length - head, "Receiving " + name);
                }
                string target;
                lock (gate)
                {
                    target = Path.Combine(dir, name);
                    for (int i = 2; File.Exists(target) || Directory.Exists(target); i++)
                        target = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name));
                    File.Move(part, target);
                }
                MarkOfTheWeb.Apply(target, "File Share upload from a phone");
                Status = "Received " + Path.GetFileName(target) + (fell.Length > 0 ? fell : Average(length, time));
                Program.Log("phoneshare received a file, " + length + " bytes");
                Reply(s, "200 OK", "text/plain", "OK");
            }
            catch { Status = "Receiving stopped: " + name; throw; }
            finally
            {
                if (File.Exists(part)) try { File.Delete(part); } catch (Exception ex) { Program.Log("phoneshare cleanup: " + ex.Message); }
                Interlocked.Decrement(ref active); LastUse = DateTime.UtcNow;
            }
        }
    }
}
