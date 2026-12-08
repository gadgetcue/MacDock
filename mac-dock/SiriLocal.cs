// Siri's optional on-device model: an open-source GGUF model run by llama.cpp's server, both downloaded only when
// the owner presses Download (pinned address and SHA-256). The server listens on 127.0.0.1 only, runs as its own
// process (so it cannot take the dock down), ends with the dock and after five idle minutes. Nothing typed or said
// leaves this PC. Files: %LOCALAPPDATA%\MacDockModels, outside the install folder so updates, reinstalls and
// uninstalling leave them; only the Delete and Cancel buttons here remove them. The owner may name another folder for
// the models (siri-model-dir); the runtime stays in the default one, and earlier folders are still read, so nothing
// disappears. Settings (dock.txt): siri-model, siri-model-dir, siri-model-old.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    sealed class SiriModel
    {
        public string Id, Name, Needs, File, Url, Sha;
        public long Size;
        public double FreeGb; // memory that should be free to run it
    }

    static class SiriModels
    {
        const string Hf = "https://huggingface.co/unsloth/";
        // All Apache 2.0.
        public static readonly SiriModel[] All =
        {
            new SiriModel { Id = "smart", Name = "Smartest: Qwen3.5 9B", Needs = "16 GB RAM, about 7 GB free", File = "Qwen3.5-9B-Q4_K_M.gguf", Size = 5680522464L, FreeGb = 6,
                Url = Hf + "Qwen3.5-9B-GGUF/resolve/3885219b6810b007914f3a7950a8d1b469d598a5/Qwen3.5-9B-Q4_K_M.gguf", Sha = "03b74727a860a56338e042c4420bb3f04b2fec5734175f4cb9fa853daf52b7e8" },
            new SiriModel { Id = "balanced", Name = "Balanced: Qwen3.5 4B", Needs = "8 GB RAM, about 4 GB free", File = "Qwen3.5-4B-Q4_K_M.gguf", Size = 2740937888L, FreeGb = 3,
                Url = Hf + "Qwen3.5-4B-GGUF/resolve/e87f176479d0855a907a41277aca2f8ee7a09523/Qwen3.5-4B-Q4_K_M.gguf", Sha = "00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4" },
            new SiriModel { Id = "light", Name = "Light: Qwen3.5 2B", Needs = "4 GB RAM, about 2 GB free", File = "Qwen3.5-2B-Q4_K_M.gguf", Size = 1280835840L, FreeGb = 1.6,
                Url = Hf + "Qwen3.5-2B-GGUF/resolve/f6d5376be1edb4d416d56da11e5397a961aca8ae/Qwen3.5-2B-Q4_K_M.gguf", Sha = "aaf42c8b7c3cab2bf3d69c355048d4a0ee9973d48f16c731c0520ee914699223" },
            new SiriModel { Id = "small", Name = "Small: Qwen3.5 0.8B", Needs = "4 GB RAM, about 1 GB free", File = "Qwen3.5-0.8B-Q4_K_M.gguf", Size = 532517120L, FreeGb = 0.9,
                Url = Hf + "Qwen3.5-0.8B-GGUF/resolve/6ab461498e2023f6e3c1baea90a8f0fe38ab64d0/Qwen3.5-0.8B-Q4_K_M.gguf", Sha = "bd258782e35f7f458f8aced1adc053e6e92e89bc735ba3be89d38a06121dc517" },
            new SiriModel { Id = "tiny", Name = "Tiny: SmolLM2 360M (simple answers)", Needs = "2 GB RAM, under 1 GB free", File = "smollm2-360m-instruct-q8_0.gguf", Size = 386404992L, FreeGb = 0.6,
                Url = "https://huggingface.co/HuggingFaceTB/SmolLM2-360M-Instruct-GGUF/resolve/593b5a2e04c8f3e4ee880263f93e0bd2901ad47f/smollm2-360m-instruct-q8_0.gguf", Sha = "48ab3034d0dd401fbc721eb1df3217902fee7dab9078992d66431f09b7750201" },
        };
        const string RuntimeUrl = "https://github.com/ggml-org/llama.cpp/releases/download/b12847/llama-b12847-bin-win-cpu-x64.zip";
        const string RuntimeSha = "46021d98ce4912079b9aadae88ab24b4980dda3df40d07797e0dc7c9818462c2";
        public const long RuntimeSize = 25416071L;

        static string Local { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        public static string DefaultDir { get { return Path.Combine(Local, "MacDockModels"); } }
        // The chosen download folder, or "" for the default one.
        public static string Chosen { get { return SetCfg.Get("siri-model-dir") ?? ""; } }
        public static string Dir { get { string c = Chosen; return c.Length == 0 ? DefaultDir : c; } }
        public static bool DirReachable { get { return WpPlace.Reachable(Path.GetPathRoot(Dir)); } }
        static IEnumerable<string> Earlier { get { return (SetCfg.Get("siri-model-old") ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries); } }
        // Every folder that may hold models: the current one first, then the default and earlier choices.
        static IEnumerable<string> Folders { get { return new[] { Dir, DefaultDir }.Concat(Earlier).Distinct(StringComparer.OrdinalIgnoreCase); } }
        public static string PartOf(SiriModel m) { return Path.Combine(Dir, m.File + ".part"); }

        // Earlier builds kept the files inside the install folder: they are moved out once, never overwriting anything.
        static SiriModels()
        {
            try
            {
                string old = Path.Combine(Local, "MacDock", "ai");
                if (!Directory.Exists(old)) return;
                Directory.CreateDirectory(DefaultDir);
                foreach (string from in Directory.GetFileSystemEntries(old))
                {
                    string to = Path.Combine(DefaultDir, Path.GetFileName(from));
                    if (File.Exists(to) || Directory.Exists(to)) continue;
                    try { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); Program.Log("Siri model files moved: " + Path.GetFileName(from)); }
                    catch (Exception e) { Program.Log("Siri model move " + Path.GetFileName(from) + ": " + e.Message); }
                }
                if (Directory.GetFileSystemEntries(old).Length == 0) Directory.Delete(old);
            }
            catch (Exception e) { Program.Log("Siri model move: " + e.Message); }
        }
        static string RuntimeDir { get { return Path.Combine(DefaultDir, "llama-b12847"); } }
        // The model in the first reachable folder that has it, else where a download would put it.
        public static string PathOf(SiriModel m) { return Find(m.File) ?? Path.Combine(Dir, m.File); }
        public static bool Installed(SiriModel m) { return Find(m.File) != null; }
        static string Find(string name)
        {
            return Folders.Where(d => WpPlace.Reachable(Path.GetPathRoot(d))).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
        }

        // Makes "folder" (empty: the default) the download folder; models already downloaded stay put and stay usable.
        // Null when done, else why not. Call off the UI thread.
        public static string Choose(string folder)
        {
            folder = (folder ?? "").Trim();
            if (folder.Length > 3) folder = folder.TrimEnd('\\');
            if (string.Equals(folder, DefaultDir, StringComparison.OrdinalIgnoreCase)) folder = "";
            if (Downloading != null) return "Wait for the download to finish, or cancel it first.";
            if (folder.Length > 0)
            {
                if (!Path.IsPathRooted(folder) || folder.IndexOf('|') >= 0) return "Choose a full folder path.";
                try
                {
                    Directory.CreateDirectory(folder);
                    string test = Path.Combine(folder, "macdock-write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                    File.WriteAllText(test, "x");
                    File.Delete(test);
                }
                catch (Exception e) { Program.Log("Siri model folder: " + e.Message); return "MacDock can't write to that folder."; }
            }
            var earlier = Earlier.ToList();
            if (Chosen.Length > 0) earlier.Add(Chosen);
            earlier = earlier.Where(e => !string.Equals(e, folder, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            SetCfg.Set("siri-model-old", earlier.Count == 0 ? null : string.Join("|", earlier.ToArray()), true);
            SetCfg.Set("siri-model-dir", folder.Length == 0 ? null : folder, true);
            Program.Log("Siri model download folder: " + (folder.Length == 0 ? "default" : folder));
            return null;
        }

        public static string Server
        {
            get { return Directory.Exists(RuntimeDir) ? Directory.GetFiles(RuntimeDir, "llama-server.exe", SearchOption.AllDirectories).FirstOrDefault() : null; }
        }

        // The chosen model if it is installed, else the best one that is.
        public static SiriModel Active
        {
            get
            {
                string id = SetCfg.Get("siri-model");
                return All.FirstOrDefault(m => m.Id == id && Installed(m)) ?? All.FirstOrDefault(Installed);
            }
        }

        // ---------- download ----------

        public static volatile SiriModel Downloading;
        public static long Done, Total;
        public static volatile string Message = "";
        static volatile bool cancel;
        static HttpWebRequest current;

        public static void Cancel()
        {
            cancel = true;
            HttpWebRequest q = current;
            if (q != null) try { q.Abort(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        public static void Download(SiriModel m)
        {
            if (Downloading != null) return;
            Downloading = m; cancel = false; Message = ""; Done = 0; Total = m.Size;
            var t = new Thread(() =>
            {
                string dir = Dir, zip = Path.Combine(DefaultDir, "runtime.zip.part"), part = Path.Combine(dir, m.File + ".part"), target = Path.Combine(dir, m.File);
                try
                {
                    if (!WpPlace.Reachable(Path.GetPathRoot(dir))) { Message = "The download folder is offline. Reconnect it or choose another."; return; }
                    Directory.CreateDirectory(dir);
                    Directory.CreateDirectory(DefaultDir);
                    long runtime = Server == null ? RuntimeSize * 6 : 0;
                    bool together = string.Equals(Path.GetPathRoot(dir), Path.GetPathRoot(DefaultDir), StringComparison.OrdinalIgnoreCase);
                    long need = m.Size - (File.Exists(part) ? new FileInfo(part).Length : 0) + (together ? runtime : 0) + (1L << 30);
                    if (!WpPlace.Fits(dir, need)) { Message = "Not enough disk space. " + Gb(need) + " must be free."; return; }
                    if (!together && runtime > 0 && !WpPlace.Fits(DefaultDir, runtime + (1L << 30))) { Message = "Not enough disk space on " + Path.GetPathRoot(DefaultDir) + " for the runtime."; return; }
                    if (Server == null)
                    {
                        Total = RuntimeSize; Done = 0;
                        Fetch(RuntimeUrl, zip, RuntimeSha, RuntimeSize);
                        Unpack(zip, RuntimeDir);
                        File.Delete(zip);
                    }
                    Total = m.Size; Done = 0;
                    Fetch(m.Url, part, m.Sha, m.Size);
                    File.Delete(target);
                    File.Move(part, target);
                    SetCfg.Set("siri-model", m.Id, false);
                    Message = m.Name + " is ready.";
                }
                catch (Exception e)
                {
                    if (!cancel) Program.Log("Siri model download: " + e.Message);
                    Message = cancel ? "Download cancelled." : "Download stopped: " + e.Message + " Press Resume to continue.";
                }
                finally
                {
                    // what has arrived is kept for Resume; only Cancel throws it away
                    if (cancel) try { File.Delete(zip); File.Delete(part); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    current = null; Downloading = null;
                }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        static bool TrustedHost(Uri u)
        {
            string h = u.Host.ToLowerInvariant();
            return u.Scheme == "https" && (h == "github.com" || h == "huggingface.co" || h.EndsWith(".githubusercontent.com") || h.EndsWith(".huggingface.co") || h.EndsWith(".hf.co"));
        }

        // Streams to a file, following redirects only between the two publishers' hosts, and checks the hash. A file left
        // half done (the dock restarted, the network dropped) is continued from where it ends.
        static void Fetch(string url, string file, string sha, long size)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var uri = new Uri(url);
            for (int hop = 0; hop < 8; hop++)
            {
                if (cancel) throw new OperationCanceledException();
                if (!TrustedHost(uri)) throw new IOException("Unexpected download address " + uri.Host);
                long have = File.Exists(file) ? new FileInfo(file).Length : 0;
                if (have >= size) { if (HashOf(file) == sha) return; File.Delete(file); have = 0; }
                var q = current = (HttpWebRequest)WebRequest.Create(uri);
                q.UserAgent = "MacDock"; q.AllowAutoRedirect = false; q.Timeout = 30000; q.ReadWriteTimeout = 60000;
                if (have > 0) q.AddRange(have);
                using (var res = (HttpWebResponse)q.GetResponse())
                {
                    int code = (int)res.StatusCode;
                    if (code >= 300 && code < 400) { uri = new Uri(uri, res.Headers["Location"]); continue; }
                    if (code != 200 && !(code == 206 && have > 0)) throw new IOException("Server returned " + code);
                    bool resume = code == 206; // 200: the server sends it all again
                    using (var hash = SHA256.Create())
                    {
                        var buffer = new byte[1 << 20];
                        int n;
                        if (resume)
                            using (var kept = File.OpenRead(file))
                                while ((n = kept.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    if (cancel) { q.Abort(); throw new OperationCanceledException(); }
                                    hash.TransformBlock(buffer, 0, n, null, 0);
                                    Interlocked.Add(ref Done, n);
                                }
                        using (Stream from = res.GetResponseStream())
                        using (var to = new FileStream(file, resume ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                        {
                            while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                if (cancel) { q.Abort(); throw new OperationCanceledException(); }
                                to.Write(buffer, 0, n);
                                hash.TransformBlock(buffer, 0, n, null, 0);
                                Interlocked.Add(ref Done, n);
                            }
                        }
                        hash.TransformFinalBlock(new byte[0], 0, 0);
                        if (Hex(hash.Hash) == sha) return;
                        if (new FileInfo(file).Length < size) throw new IOException("The connection closed early.");
                        File.Delete(file); // complete but wrong: useless
                        throw new IOException("The file did not match its checksum and was removed.");
                    }
                }
            }
            throw new IOException("Too many redirects.");
        }

        static string Hex(byte[] hash) { return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant(); }

        static string HashOf(string file)
        {
            using (var hash = SHA256.Create())
            using (var from = File.OpenRead(file)) return Hex(hash.ComputeHash(from));
        }

        static void Unpack(string zip, string to)
        {
            string temp = to + ".part", root = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            using (var z = ZipFile.OpenRead(zip))
                foreach (var e in z.Entries)
                {
                    string target = Path.GetFullPath(Path.Combine(temp, e.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unsafe path in the runtime archive.");
                    if (e.Name.Length == 0) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    e.ExtractToFile(target, true);
                }
            if (Directory.Exists(to)) Directory.Delete(to, true);
            Directory.Move(temp, to);
        }

        public static void Delete(SiriModel m)
        {
            SiriEngine.Stop();
            try
            {
                foreach (string path in new[] { PathOf(m), PartOf(m) }) if (File.Exists(path)) File.Delete(path);
                Program.Log("Siri model deleted from Settings: " + m.File);
                // the runtime goes only with the last model, and never while another is coming
                // (an unplugged folder may still hold models, so it stays then too)
                if (Active == null && Downloading == null && Folders.All(d => WpPlace.Reachable(Path.GetPathRoot(d))) && !All.Any(x => Find(x.File + ".part") != null) && Directory.Exists(RuntimeDir)) Directory.Delete(RuntimeDir, true);
                Message = m.Name + " was deleted.";
            }
            catch (Exception e) { Program.Log("Siri model delete: " + e.Message); Message = "Could not delete it: " + e.Message; }
        }

        public static string Gb(long bytes) { return (bytes / 1e9).ToString("0.0") + " GB"; }
    }

    static class SiriEngine
    {
        static readonly object gate = new object();
        static Process server;
        static string running, key;
        static int port, busy;
        static DateTime used;
        static System.Threading.Timer idle;
        static IntPtr job;

        public static bool Ready { get { return SiriModels.Active != null && SiriModels.Server != null; } }

        // Blocking; call from a worker thread. "partial" gets the answer so far; "stopped" abandons it.
        public static string Ask(string question, List<SiriTurn> earlier, Action<string> partial, Func<bool> stopped)
        {
            Interlocked.Increment(ref busy);
            try
            {
                SiriModel m = SiriModels.Active;
                if (m == null) return "No on-device model is installed.";
                string problem = Start(m, stopped);
                if (problem != null) return problem;
                if (stopped()) return "";
                var body = new Dictionary<string, object>
                {
                    { "stream", true }, { "max_tokens", 400 },
                    { "chat_template_kwargs", new Dictionary<string, object> { { "enable_thinking", false } } },
                    { "messages", Messages(question, earlier) }
                };
                byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(body));
                var q = Local("/v1/chat/completions");
                q.Method = "POST"; q.ContentType = "application/json"; q.Timeout = q.ReadWriteTimeout = 180000;
                using (Stream s = q.GetRequestStream()) s.Write(data, 0, data.Length);
                var text = new StringBuilder();
                var json = new JavaScriptSerializer();
                using (var res = q.GetResponse())
                using (var reader = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (stopped()) { q.Abort(); break; }
                        if (!line.StartsWith("data: ") || line == "data: [DONE]") continue;
                        var o = json.DeserializeObject(line.Substring(6)) as Dictionary<string, object>;
                        object v;
                        var choices = o != null && o.TryGetValue("choices", out v) ? v as object[] : null;
                        var first = choices != null && choices.Length > 0 ? choices[0] as Dictionary<string, object> : null;
                        var delta = first != null && first.TryGetValue("delta", out v) ? v as Dictionary<string, object> : null;
                        if (delta != null && delta.TryGetValue("content", out v) && v is string && ((string)v).Length > 0)
                        {
                            text.Append((string)v);
                            partial(text.ToString().TrimStart());
                        }
                    }
                }
                return text.Length > 0 ? text.ToString().Trim() : "The model gave no answer.";
            }
            catch (Exception e)
            {
                if (stopped()) return "";
                Program.Log("Siri model: " + e.Message);
                return "The on-device model could not answer.";
            }
            finally { used = DateTime.UtcNow; Interlocked.Decrement(ref busy); }
        }

        static List<object> Messages(string question, List<SiriTurn> earlier)
        {
            Func<string, string, object> say = (role, text) => new Dictionary<string, object> { { "role", role }, { "content", text.Length > 1200 ? text.Substring(0, 1200) : text } };
            var l = new List<object> { say("system", "You are the assistant in a desktop dock, running offline on this Windows PC. Today is " + DateTime.Now.ToString("dddd, d MMMM yyyy, h:mm tt") + ". Answer in plain text without Markdown, in a few short sentences. You cannot browse the internet or control the computer; say so rather than guessing.") };
            // the newest turns that fit: about 6000 characters of history leaves the 4096-token window room to answer
            int from = earlier.Count, chars = 0;
            while (from > 0 && (chars += Math.Min(1200, earlier[from - 1].Q.Length) + Math.Min(1200, earlier[from - 1].A.Length)) <= 6000) from--;
            foreach (SiriTurn t in earlier.Skip(from)) { l.Add(say("user", t.Q)); l.Add(say("assistant", t.A)); }
            l.Add(say("user", question));
            return l;
        }

        static HttpWebRequest Local(string path)
        {
            var q = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
            q.Proxy = null; // never through a proxy: this stays on the PC
            q.Headers["Authorization"] = "Bearer " + key;
            return q;
        }

        // Starts the server for this model (or keeps the running one) and waits until it has loaded. Null when ready.
        static string Start(SiriModel m, Func<bool> stopped)
        {
            lock (gate)
            {
                if (server != null && !server.HasExited && running == m.Id) return null;
                Kill();
                double free = new Microsoft.VisualBasic.Devices.ComputerInfo().AvailablePhysicalMemory / 1073741824.0;
                if (free < m.FreeGb)
                    return "Not enough free memory for " + m.Name + " (" + free.ToString("0.0") + " GB free, about " + m.FreeGb.ToString("0.#") + " GB needed). Close some apps or choose a lighter model in Settings > Siri.";
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
                key = Guid.NewGuid().ToString("N");
                string exe = SiriModels.Server;
                // The server runs in its own minimised window, never hidden. The key goes in the environment, not on the command line.
                Environment.SetEnvironmentVariable("LLAMA_API_KEY", key);
                try { server = Program.StartMinimized(exe, "-m \"" + SiriModels.PathOf(m) + "\" --host 127.0.0.1 --port " + port + " -c 4096 --offline"); }
                finally { Environment.SetEnvironmentVariable("LLAMA_API_KEY", null); }
                if (server == null) return "The on-device model could not start.";
                running = m.Id;
                Tie(server);
                try { server.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                if (idle == null) idle = new System.Threading.Timer(_ => { if (busy == 0 && server != null && (DateTime.UtcNow - used).TotalMinutes >= 5) Stop(); }, null, 60000, 60000);
                for (DateTime until = DateTime.UtcNow.AddMinutes(3); DateTime.UtcNow < until && !stopped(); Thread.Sleep(300))
                {
                    if (server.HasExited) { Program.Log("Siri model: server exited"); Kill(); return "The on-device model could not start."; }
                    try { var q = Local("/health"); q.Timeout = 2000; using (q.GetResponse()) return null; }
                    catch (WebException) { } // still loading
                }
                if (stopped()) return null; // it goes on loading for the next question
                Kill();
                return "The on-device model took too long to load.";
            }
        }

        public static void Stop() { lock (gate) Kill(); }

        static void Kill()
        {
            Process p = server;
            server = null; running = null;
            if (p == null) return;
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); } }
            catch (Exception e) { Program.Log("Siri model stop: " + e.Message); }
            p.Dispose();
        }

        // A job object that ends the server whenever the dock's process ends, however it ends.
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits { public long PerProcessTime, PerJobTime; public uint Flags; public UIntPtr MinSet, MaxSet; public uint ActiveLimit; public UIntPtr Affinity; public uint Priority, Scheduling; }
        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits { public BasicLimits Basic; public ulong R1, R2, R3, R4, R5, R6; public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimits info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static void Tie(Process p)
        {
            if (job == IntPtr.Zero)
            {
                job = CreateJobObject(IntPtr.Zero, null);
                var info = new ExtendedLimits();
                info.Basic.Flags = 0x2000; // kill on job close
                SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(typeof(ExtendedLimits)));
            }
            if (!AssignProcessToJobObject(job, p.Handle)) Program.Log("Siri model: could not tie the server to the dock");
        }
    }

    sealed partial class SettingsForm
    {
        void SiriSettings()
        {
            Head("Siri");
            SetCard c = NewCard();
            Toggle(c, "Siri", SetCfg.GetBool("island-siri", true), v => SetCfg.SetBool("island-siri", v));
            Note("Nothing you type or say to Siri leaves this PC.");
            SetCard talk = NewCard();
            Toggle(talk, "Continue conversations", SiriTalk.On, v => { SetCfg.SetBool("siri-continue", v); if (!v) SiriTalk.Clear(); BuildPage("island-siri"); });
            if (SiriTalk.On)
                Link(talk, "Forget after", SiriTalk.IdleMinutes + (SiriTalk.IdleMinutes == 1 ? " idle minute" : " idle minutes"), () =>
                {
                    int at = Array.IndexOf(SiriTalk.IdleChoices, SiriTalk.IdleMinutes);
                    SetCfg.Set("siri-idle-min", SiriTalk.IdleChoices[(at + 1) % SiriTalk.IdleChoices.Length].ToString(), false);
                    BuildPage("island-siri");
                });
            Note("Follow-ups are kept in memory only, never saved.");
            Head("Keyboard shortcut");
            SetCard keys = NewCard();
            HotkeyRow(keys, "Siri", "hotkey-island-siri", IslandForm.DefaultSiriKey);
            string combo = SetCfg.Get("hotkey-island-siri") ?? IslandForm.DefaultSiriKey;
            bool taken = IslandForm.SiriKeyTaken;
            Note(taken ? "\u26A0 " + combo + " is taken by another app. Pick a different one." : "Press " + combo + " to open Siri, and again to close it.");
            // the island takes up a new shortcut within a second: show the result
            var watch = new System.Windows.Forms.Timer { Interval = 700 };
            watch.Tick += (s, e) =>
            {
                if (IsDisposed || current != "island-siri") { watch.Dispose(); return; }
                if (IslandForm.SiriKeyTaken == taken && (SetCfg.Get("hotkey-island-siri") ?? IslandForm.DefaultSiriKey) == combo) return;
                watch.Dispose(); BuildPage("island-siri");
            };
            if (current == "island-siri") watch.Start(); else watch.Dispose();
            Head("On-device model");
            string chosen = SiriModels.Chosen;
            bool there = SiriModels.DirReachable;
            SetCard place = NewCard();
            SetRow shown = Info(place, chosen.Length == 0 ? "Default folder" : "Chosen folder", null);
            shown.Sub = SiriModels.Dir;
            Info(place, "Space", !there ? "Not reachable" : WpPlace.FreeSpace(SiriModels.Dir) ?? "Unknown");
            Drill(place, RowSymbol.Folder, "Choose folder...", null, () =>
            {
                using (var d = new MacFolderDialog { Description = "Where should downloaded Siri models go?", SelectedPath = SiriModels.Dir })
                    if (d.ShowDialog(this) == DialogResult.OK) ChangeSiriFolder(d.SelectedPath);
            });
            if (chosen.Length > 0) Drill(place, RowSymbol.Folder, "Use the default folder", null, () => ChangeSiriFolder(""));
            Note(!there ? "That drive or share is offline: reconnect it or choose another." : "Earlier downloads stay where they are and still work.");
            if (siriFolderStatus.Length > 0) Note(siriFolderStatus);
            var rows = new Dictionary<SiriModel, SetRow>();
            SiriModel active = SiriModels.Active;
            foreach (SiriModel each in SiriModels.All)
            {
                SiriModel m = each;
                SetCard card = NewCard();
                Info(card, m.Name, SiriModels.Gb(m.Size));
                Info(card, "Needs", m.Needs);
                if (SiriModels.Downloading == m)
                {
                    rows[m] = Info(card, "Downloading", Progress());
                    Link(card, "Cancel download", null, () => SiriModels.Cancel());
                }
                else if (SiriModels.Installed(m))
                {
                    if (active == m) Info(card, "In use", "Installed");
                    else Link(card, "Use this model", "Installed", () => { SiriEngine.Stop(); SetCfg.Set("siri-model", m.Id, false); BuildPage("island-siri"); });
                    Link(card, "Delete from this PC", null, () =>
                    {
                        if (MacBox.Show(this, "Delete " + m.Name + " (" + SiriModels.Gb(m.Size) + ") from this PC?\n\nGetting it back means downloading it again.", "MacDock", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                        SiriModels.Delete(m); BuildPage("island-siri");
                    });
                }
                else if (File.Exists(SiriModels.PartOf(m)) && SiriModels.Downloading == null)
                {
                    long saved = new FileInfo(SiriModels.PartOf(m)).Length;
                    Link(card, "Resume download", (saved * 100 / m.Size) + "% saved", () => { SiriModels.Download(m); BuildPage("island-siri"); });
                    Link(card, "Delete partial download", null, () => { SiriModels.Delete(m); BuildPage("island-siri"); });
                }
                else if (SiriModels.Downloading == null)
                    Link(card, "Download", null, () => { SiriModels.Download(m); BuildPage("island-siri"); });
            }
            if (SiriModels.Message.Length > 0) Note(SiriModels.Message);
            Note("Downloaded models stay until you delete them here.");
            Note("Downloads from huggingface.co and github.com only on request.");
            if (rows.Count == 0) return;
            SiriModel watched = SiriModels.Downloading;
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            t.Tick += (s, e) =>
            {
                SetRow row;
                if (!rows.TryGetValue(watched, out row) || row.IsDisposed || current != "island-siri") { t.Dispose(); return; }
                if (SiriModels.Downloading != watched) { t.Dispose(); BuildPage("island-siri"); return; }
                row.Value = Progress(); row.Invalidate();
            };
            t.Start();
        }

        static string siriFolderStatus = "";

        // A slow drive or share is checked off the UI thread.
        void ChangeSiriFolder(string folder)
        {
            siriFolderStatus = "Checking the folder...";
            BuildPage("island-siri");
            System.Threading.Tasks.Task.Run(() =>
            {
                try { siriFolderStatus = SiriModels.Choose(folder) ?? ""; }
                catch (Exception e) { Program.Log(e); siriFolderStatus = "That didn't work. The folder may be offline."; }
                OnUi(() => { if (current == "island-siri") BuildPage("island-siri"); });
            });
        }

        static string Progress()
        {
            long done = Interlocked.Read(ref SiriModels.Done), total = Math.Max(1, SiriModels.Total);
            return (SiriModels.Total == SiriModels.RuntimeSize ? "Runtime " : "") + (done * 100 / total) + "% of " + SiriModels.Gb(total);
        }
    }
}
