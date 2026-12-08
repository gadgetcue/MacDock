// Offline dictation with a whisper.cpp model on this PC. While dictating, whisper-server.exe keeps the model loaded and
// listens on 127.0.0.1 only (a pass then takes about 0.3 s instead of 1 s); whisper-cli.exe is the fallback. The microphone is
// cut into phrases at the pauses, and the phrase being spoken is transcribed several times a second for the live words.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace MacDock
{
    sealed class WhisperDictation
    {
        static string LocalData { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }

        // The chosen model, else one another app already downloaded. Null: none.
        public static string Model
        {
            get
            {
                string own = SetCfg.Get("dictation-whisper");
                if (!string.IsNullOrEmpty(own) && File.Exists(own)) return own;
                foreach (string dir in new[] { Path.Combine(LocalData, @"MacDock\whisper"), Path.Combine(LocalData, @"EditCue\whisper") })
                    foreach (string name in new[] { "ggml-small.bin", "ggml-base.bin", "ggml-tiny.bin" })
                        if (File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
                return null;
            }
        }

        // The whisper.cpp program is on this PC (with or without a model).
        public static bool EngineFound { get { return FindCli(null) != null; } }

        static string Cli { get { string model = Model; return model == null ? null : FindCli(Path.GetDirectoryName(model)); } }

        static string FindCli(string beside)
        {
                // Only MacDock's own, hash-checked copy: another app's whisper-cli.exe (it used to look in EditCue's folders first)
                // would run unverified with the microphone's audio. A model found in another app's folder is still used: it is data, not code.
                foreach (string dir in new[] { Path.Combine(LocalData, @"MacDock\whisper") })
                    if (File.Exists(Path.Combine(dir, "whisper-cli.exe"))) return Path.Combine(dir, "whisper-cli.exe");
                return null;
        }

        public static bool Available { get { return Cli != null || SherpaDictation.Installed; } }

        // ---------- the engine ----------

        static readonly object serverGate = new object();
        static Process server;
        static string serverModel;
        static int port;
        static Timer idle;
        static IntPtr job;

        internal static int ThreadCap = 4;
        static int Threads { get { return Math.Max(2, Math.Min(ThreadCap, Environment.ProcessorCount / 2)); } }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int kind, IntPtr info, int length);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        // The server ends with MacDock, however MacDock ends.
        static void TieToDock(Process p)
        {
            if (job == IntPtr.Zero)
            {
                job = CreateJobObject(IntPtr.Zero, null);
                int size = IntPtr.Size == 8 ? 144 : 112; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                IntPtr info = Marshal.AllocHGlobal(size);
                for (int i = 0; i < size; i++) Marshal.WriteByte(info, i, 0);
                Marshal.WriteInt32(info, 16, 0x2000); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                SetInformationJobObject(job, 9, info, size);
                Marshal.FreeHGlobal(info);
            }
            AssignProcessToJobObject(job, p.Handle);
        }

        // Starts the server (or reuses it) and waits until it answers. False: use whisper-cli instead.
        static bool Serve(string cli, string model)
        {
            lock (serverGate)
            {
                Touch();
                if (server != null && !server.HasExited && serverModel == model) return true;
                StopServer();
                string exe = Path.Combine(Path.GetDirectoryName(cli), "whisper-server.exe");
                if (!File.Exists(exe)) return false;
                try
                {
                    var free = new TcpListener(IPAddress.Loopback, 0);
                    free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; free.Stop();
                    server = Process.Start(new ProcessStartInfo(exe, "-m \"" + model + "\" --host 127.0.0.1 --port " + port + " -t " + Threads + " -bs 1 -bo 1 -nf -sns")
                    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) });
                    TieToDock(server);
                    serverModel = model;
                    for (var wait = Stopwatch.StartNew(); wait.ElapsedMilliseconds < 8000 && !server.HasExited; Thread.Sleep(40))
                        try { using (var c = new TcpClient()) { c.Connect(IPAddress.Loopback, port); } return true; }
                        catch (SocketException) { }
                    Program.Log("Dictation: whisper-server did not start");
                }
                catch (Exception e) { Program.Log("Dictation server: " + e.Message); }
                StopServer();
                return false;
            }
        }

        // Unloaded after ten idle minutes.
        static void Touch()
        {
            if (idle == null) idle = new Timer(_ => { lock (serverGate) StopServer(); });
            idle.Change(600000, Timeout.Infinite);
        }

        static void StopServer()
        {
            if (server == null) return;
            try { if (!server.HasExited) server.Kill(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            server.Dispose(); server = null;
        }

        // ---------- microphone ----------

        [StructLayout(LayoutKind.Sequential)] struct FORMAT { public ushort tag, channels; public uint rate, bytesPerSec; public ushort align, bits, extra; }
        [StructLayout(LayoutKind.Sequential)] struct HDR { public IntPtr data; public uint length, recorded; public IntPtr user; public uint flags, loops; public IntPtr next, reserved; }
        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, int device, ref FORMAT f, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

        const int Rate = 16000, Chunk = Rate / 20 * 2; // 50 ms of 16-bit mono

        internal static byte[] TestAudio; // test harness: this 16 kHz mono PCM is "spoken" instead of the microphone

        readonly Action<int> level;      // 0..100
        readonly Action<string> partial; // words so far of the phrase being spoken; null: speech is being heard
        readonly Action<string, int> final; // text, and the tick at which that speech ended
        readonly Action done, failed;    // everything delivered; Whisper cannot work here
        readonly bool live;
        readonly string cli = Cli, model = Model, language, prompt;
        readonly object gate = new object();
        readonly Queue<byte[]> phrases = new Queue<byte[]>();
        readonly Queue<int> ends = new Queue<int>(), starts = new Queue<int>();
        readonly bool fast = SetCfg.Get("dictation-speed") != "careful";
        int phraseStart; // tick at which the phrase now being collected began (guarded by gate)
        byte[] preview;
        bool recording = true, cancelled, useServer;
        double loudest;
        int sent;

        // the phrase being collected (microphone thread only)
        readonly MemoryStream phrase = new MemoryStream();
        readonly Queue<byte[]> before = new Queue<byte[]>(); // the moment before speech, so first syllables aren't cut
        readonly Queue<double> recent = new Queue<double>(); // the last 3 s of levels: their minimum is the room's noise
        int quiet, voiced, sincePreview;
        SherpaDictation stream; // the streaming engine: its words are shown while Whisper only re-reads finished phrases
        string streamed = "";
        readonly Queue<string> drafts = new Queue<string>();
        bool correct;
        volatile bool streaming;
        int streamPeak; // loudest sample of the phrase so far: the streaming engine gets the same lift Whisper does

        public WhisperDictation(string culture, bool live, Action<int> level, Action<string> partial, Action<string, int> final, Action done, Action failed)
        {
            this.live = live; this.level = level; this.partial = partial; this.final = final; this.done = done; this.failed = failed;
            language = (string.IsNullOrEmpty(culture) ? System.Globalization.CultureInfo.CurrentUICulture.Name : culture).Split('-')[0];
            prompt = "Hello, how are you? I am fine."; // sets punctuation only: names here were echoed into short phrases
        }

        static Timer warming;

        // Loads the model in the background (a cold load has taken 7 s), so the first words of a dictation don't wait for it.
        public static void Prewarm()
        {
            if (!Available || warming != null) return;
            warming = new Timer(_ =>
            {
                try
                {
                    if (SherpaDictation.Selected) SherpaDictation.Load();
                    var w = new WhisperDictation(SetCfg.Get("dictation-language"), true, null, null, null, null, null);
                    if (w.cli != null && Serve(w.cli, w.model)) w.Ask(Wave(new byte[Rate]), 256);
                }
                catch (Exception e) { Program.Log("Dictation warm-up: " + e.Message); }
            }, null, 20000, Timeout.Infinite);
        }

        // Opens the microphone; throws when it can't.
        public void Start()
        {
            streaming = SherpaDictation.Selected;
            if (streaming) SherpaDictation.LoadSoon(e => streaming = false);
            correct = cli != null && SetCfg.GetBool("dictation-correct", true);
            if (!streaming && cli == null) throw new InvalidOperationException("no speech model");
            if (TestAudio != null) new Thread(Play) { IsBackground = true }.Start();
            else
            {
                var f = new FORMAT { tag = 1, channels = 1, rate = Rate, bytesPerSec = Rate * 2, align = 2, bits = 16 };
                IntPtr h;
                if (waveInOpen(out h, -1, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0) throw new InvalidOperationException("no microphone");
                new Thread(() => Record(h)) { IsBackground = true, Name = "dictation-mic" }.Start();
            }
            new Thread(Transcribe) { IsBackground = true, Name = "dictation-whisper" }.Start();
        }

        public void Stop() { lock (gate) { recording = false; Monitor.PulseAll(gate); } }

        public void Cancel()
        {
            lock (gate) { cancelled = true; recording = false; phrases.Clear(); preview = null; Monitor.PulseAll(gate); }
        }

        bool Recording { get { lock (gate) return recording; } }

        void Play()
        {
            var clock = Stopwatch.StartNew();
            for (int at = 0, n = 0; Recording && at < TestAudio.Length; at += Chunk, n++)
            {
                while (clock.ElapsedMilliseconds < (n + 1) * 50) Thread.Sleep(2);
                var bytes = new byte[Math.Min(Chunk, TestAudio.Length - at)];
                Array.Copy(TestAudio, at, bytes, 0, bytes.Length);
                Hear(bytes);
            }
            End();
        }

        void Record(IntPtr h)
        {
            var headers = new IntPtr[8];
            int size = Marshal.SizeOf(typeof(HDR));
            try
            {
                for (int i = 0; i < headers.Length; i++)
                {
                    var d = new HDR { data = Marshal.AllocHGlobal(Chunk), length = Chunk };
                    headers[i] = Marshal.AllocHGlobal(size);
                    Marshal.StructureToPtr(d, headers[i], false);
                    waveInPrepareHeader(h, headers[i], size);
                    waveInAddBuffer(h, headers[i], size);
                }
                waveInStart(h);
                int next = 0;
                while (Recording)
                {
                    var d = (HDR)Marshal.PtrToStructure(headers[next], typeof(HDR));
                    if ((d.flags & 1) == 0) { Thread.Sleep(10); continue; } // WHDR_DONE
                    var bytes = new byte[d.recorded];
                    Marshal.Copy(d.data, bytes, 0, bytes.Length);
                    waveInAddBuffer(h, headers[next], size);
                    next = (next + 1) % headers.Length;
                    if (bytes.Length >= 2) Hear(bytes);
                }
            }
            catch (Exception e) { Program.Log("Dictation microphone: " + e.Message); }
            finally
            {
                waveInReset(h);
                foreach (IntPtr p in headers)
                {
                    if (p == IntPtr.Zero) continue;
                    waveInUnprepareHeader(h, p, size);
                    Marshal.FreeHGlobal(((HDR)Marshal.PtrToStructure(p, typeof(HDR))).data);
                    Marshal.FreeHGlobal(p);
                }
                waveInClose(h);
                End();
            }
        }

        // Voice activity: a phrase starts when the level rises well over the room's noise and ends after a pause.
        void Hear(byte[] bytes)
        {
            double sum = 0;
            for (int i = 0; i + 1 < bytes.Length; i += 2) { double v = BitConverter.ToInt16(bytes, i); sum += v * v; }
            double rms = Math.Sqrt(sum / (bytes.Length / 2));
            loudest = Math.Max(loudest, rms);
            level((int)Math.Min(100, Math.Sqrt(rms / 32768) * 220));
            // A fan or other steady noise raises the bar instead of counting as endless speech.
            recent.Enqueue(rms);
            if (recent.Count > 60) recent.Dequeue();
            double noise = recent.Count < 10 ? 100 : recent.Min();
            bool speech = rms > Math.Max(90, Math.Min(1200, noise * 2.5));
            if (phrase.Length == 0)
            {
                before.Enqueue(bytes);
                if (before.Count > 6) before.Dequeue();
                if (!speech) return;
                foreach (byte[] b in before) phrase.Write(b, 0, b.Length);
                before.Clear();
                voiced = 1; quiet = 0; sincePreview = 0;
                lock (gate) phraseStart = Environment.TickCount;
                partial(null);
                streamed = ""; streamPeak = 0;
                Stream(null);
                return;
            }
            phrase.Write(bytes, 0, bytes.Length);
            Stream(bytes);
            if (speech) { voiced++; quiet = 0; partial(null); } else quiet++;
            if (quiet >= (live ? 16 : 18) || phrase.Length > Rate * 2 * 12) // a 0.8 s (real-time) or 0.9 s pause: shorter cuts split sentences into guesses, or 12 s
                Close();
            else if (!streaming && ++sincePreview >= (live ? 5 : 30) && voiced >= (live ? 4 : 8))
            {
                sincePreview = 0;
                lock (gate) { preview = phrase.ToArray(); Monitor.PulseAll(gate); }
            }
        }

        // A phrase's stream is opened as soon as the model is loaded, and then hears the phrase from its start.
        void Stream(byte[] bytes)
        {
            if (!streaming) return;
            if (stream == null)
            {
                if (!SherpaDictation.Ready) return;
                stream = new SherpaDictation();
                bytes = phrase.ToArray();
            }
            else if (bytes == null) return;
            streamPeak = Math.Max(streamPeak, Peak(bytes));
            Live(stream.Hear(Lift(bytes, Math.Max(1, Math.Min(20, 26000.0 / Math.Max(1300, streamPeak))))));
        }

        // The streaming engine's words go straight out.
        void Live(string text)
        {
            if (text.Length == 0 || text == streamed) return;
            if (streamed.Length == 0) lock (gate) Program.Log("Dictation: first words " + (Environment.TickCount - phraseStart) + " ms after you started (streaming)");
            streamed = text;
            if (live) partial(text);
        }

        void Close()
        {
            string draft = "";
            if (streaming && phrase.Length > 0 && stream == null && cli == null) { SherpaDictation.Load(); Stream(null); }
            if (stream != null) { draft = stream.Finish(); if (draft.Length == 0) draft = streamed; stream.Dispose(); stream = null; }
            if (phrase.Length > 0 && (voiced >= 6 || streamed.Length > 0)) // under 0.3 s of sound is a click or a breath, which Whisper turns into words
                lock (gate)
                {
                    if (!cancelled) { phrases.Enqueue(phrase.ToArray()); ends.Enqueue(Environment.TickCount); starts.Enqueue(phraseStart); drafts.Enqueue(draft); preview = null; sent++; Monitor.PulseAll(gate); }
                }
            phrase.SetLength(0); voiced = 0; streamed = "";
        }

        void End()
        {
            Close();
            if (sent == 0) Program.Log("Dictation: no speech picked up (loudest level " + (int)loudest + " of 32767)");
            lock (gate) { recording = false; phrases.Enqueue(null); Monitor.PulseAll(gate); } // null: the end
        }

        // ---------- transcription ----------

        void Transcribe()
        {
            int errors = 0;
            string[] last = new string[0];
            int shown = 0, passes = 0, passTime = 0, firstWords = -1;
            try
            {
                var starting = Stopwatch.StartNew();
                bool fresh = server == null;
                useServer = cli != null && (!streaming || correct) && Serve(cli, model);
                if (useServer && fresh) try { Ask(Wave(new byte[Rate]), 256); } catch (Exception e) { Program.Log("Dictation warm-up: " + e.Message); }
                Program.Log("Dictation: engine ready in " + starting.ElapsedMilliseconds + " ms (" + (useServer ? "server" : "cli") + ")");
                while (true)
                {
                    byte[] pcm; bool isPreview; int ended = 0, started = 0; string draft = "";
                    lock (gate)
                    {
                        while (phrases.Count == 0 && preview == null && !cancelled) Monitor.Wait(gate);
                        if (cancelled) break;
                        isPreview = phrases.Count == 0;
                        if (isPreview) { pcm = preview; preview = null; started = phraseStart; }
                        else { pcm = phrases.Dequeue(); if (pcm != null) { ended = ends.Dequeue(); started = starts.Dequeue(); draft = drafts.Dequeue(); } }
                    }
                    if (pcm == null) break;
                    string text;
                    var watch = Stopwatch.StartNew();
                    if (cli == null || (streaming && !correct && draft.Length > 0)) text = draft;
                    else
                    try { text = Run(pcm); errors = 0; if (text.Length == 0) text = draft; }
                    catch (Exception e)
                    {
                        Program.Log("Dictation whisper: " + e.Message);
                        if (useServer) { useServer = false; lock (serverGate) StopServer(); }
                        else if (++errors >= 2) { failed(); break; }
                        if (isPreview) continue;
                        try { text = Run(pcm); }
                        catch (Exception again) { Program.Log("Dictation whisper: " + again.Message); failed(); break; }
                    }
                    text = Sane(text, pcm.Length / (Rate * 2 / 1000), draft);
                    lock (gate) if (cancelled || (isPreview && phrases.Count > 0)) continue;
                    if (!isPreview)
                    {
                        Program.Log("Dictation: phrase of " + pcm.Length / (Rate * 2 / 1000) + " ms; first words " + (streaming ? "streamed" : firstWords < 0 ? "only at the end" : firstWords + " ms after you started") + (streaming ? "" : "; " + passes + " live passes, average " + (passes > 0 ? passTime / passes : 0) + " ms") + "; final " + (Environment.TickCount - ended) + " ms after the pause (" + watch.ElapsedMilliseconds + " ms to read), " + text.Length + " characters; started " + (Environment.TickCount - started) + " ms ago; peak level " + Peak(pcm) + " of 32767, language " + language);
                        passes = 0; passTime = 0; firstWords = -1;
                        last = new string[0]; shown = 0;
                        final(text, ended); // even when empty: it clears the unfinished words
                    }
                    else if (live)
                    {
                        // Fast: each pass is typed, less its last (often half-heard) word. Careful: only words two passes agree on.
                        passes++; passTime += (int)watch.ElapsedMilliseconds;
                        string[] words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        int same = 0;
                        while (same < words.Length && same < last.Length && Bare(words[same]) == Bare(last[same])) same++;
                        last = words;
                        if (fast) same = words.Length > 1 ? words.Length - 1 : words.Length;
                        if (same > 0 && (fast || same > shown))
                        {
                            shown = same;
                            if (firstWords < 0) firstWords = Environment.TickCount - started;
                            partial(string.Join(" ", words, 0, same).TrimEnd('.', ',', '?', '!'));
                        }
                    }
                    else if (text.Length > 0) partial(text);
                }
            }
            catch (Exception e) { Program.Log("Dictation whisper: " + e.Message); failed(); }
            lock (serverGate) if (server != null) Touch();
            done();
        }

        // On quiet or short audio Whisper can say one sentence over and over, or far more than there was time to say.
        internal static string Sane(string text, int ms, string draft)
        {
            var words = new List<string>(text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            bool cut = false;
            for (int n = words.Count / 2; n >= 1; n--)
                for (int i = 0; i + 2 * n <= words.Count; i++)
                {
                    int times = 1;
                    while (i + (times + 1) * n <= words.Count && Enumerable.Range(0, n).All(k => Bare(words[i + k]) == Bare(words[i + times * n + k]))) times++;
                    // three words or more said twice running, or anything said three times
                    if (times >= (n >= 3 ? 2 : 3)) { words.RemoveRange(i + n, (times - 1) * n); cut = true; }
                }
            if (cut) { Program.Log("Dictation: repeated words dropped"); text = string.Join(" ", words); }
            if (text.Length > ms * 25 / 1000 + 20 || (draft.Length > 0 && text.Length > draft.Length * 2 + 20))
            {
                Program.Log("Dictation: " + text.Length + " characters from " + ms + " ms of sound ignored");
                return draft;
            }
            return text;
        }

        static string Bare(string word) { return word.Trim('.', ',', '?', '!', ';', ':', '"').ToLowerInvariant(); }

        // The laptop's microphone array is quiet: bring the loudest sound near full scale before Whisper hears it.
        static byte[] Louder(byte[] pcm)
        {
            return Lift(pcm, Math.Max(1, Math.Min(20, 26000.0 / Math.Max(1, Peak(pcm)))));
        }

        static byte[] Lift(byte[] pcm, double gain)
        {
            if (gain < 1.2) return pcm;
            var louder = new byte[pcm.Length];
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                short v = (short)Math.Max(-32768, Math.Min(32767, BitConverter.ToInt16(pcm, i) * gain));
                louder[i] = (byte)v; louder[i + 1] = (byte)(v >> 8);
            }
            return louder;
        }

        static int Peak(byte[] pcm)
        {
            int peak = 0;
            for (int i = 0; i + 1 < pcm.Length; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(pcm, i)));
            return peak;
        }

        static byte[] Wave(byte[] pcm)
        {
            pcm = Louder(pcm);
            int length = Math.Max(pcm.Length, Rate * 2 * 11 / 10); // Whisper wants at least a second
            var m = new MemoryStream();
            var w = new BinaryWriter(m);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + length); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(length); w.Write(pcm); w.Write(new byte[length - pcm.Length]);
            w.Flush();
            return m.ToArray();
        }

        // Throws when Whisper can't be run at all.
        string Run(byte[] pcm)
        {
            // Only as much of Whisper's 30 s window as the audio needs: several times faster.
            int context = Math.Max(256, Math.Min(1500, pcm.Length / (Rate * 2 / 50) + 128));
            string text = useServer ? Ask(Wave(pcm), context) : RunCli(Wave(pcm), context);
            // Sound descriptions such as [BLANK_AUDIO] or (music) are not words.
            text = Regex.Replace(text, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            // Spoken commands: drop the punctuation Whisper puts around the word itself.
            return Regex.Replace(text, @"[,.]?\s*\b(new paragraph|new line|full stop|period|comma|question mark|exclamation mark)\b[,.]?", " $1", RegexOptions.IgnoreCase).Trim();
        }

        string Ask(byte[] wav, int context)
        {
            lock (serverGate) Touch();
            string mark = "----MacDock" + Guid.NewGuid().ToString("N");
            var body = new MemoryStream();
            Action<string> put = s => { byte[] b = Encoding.UTF8.GetBytes(s); body.Write(b, 0, b.Length); };
            foreach (var field in new[] { new[] { "response_format", "text" }, new[] { "temperature", "0" }, new[] { "language", language }, new[] { "audio_ctx", context.ToString() }, new[] { "prompt", prompt } })
                put("--" + mark + "\r\nContent-Disposition: form-data; name=\"" + field[0] + "\"\r\n\r\n" + field[1] + "\r\n");
            put("--" + mark + "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.wav\"\r\nContent-Type: audio/wav\r\n\r\n");
            body.Write(wav, 0, wav.Length);
            put("\r\n--" + mark + "--\r\n");
            var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/inference");
            request.Proxy = null; request.Method = "POST"; request.Timeout = 15000;
            request.ContentType = "multipart/form-data; boundary=" + mark;
            request.ServicePoint.Expect100Continue = false;
            request.ContentLength = body.Length;
            using (var to = request.GetRequestStream()) body.WriteTo(to);
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                string text = reader.ReadToEnd();
                if (text.TrimStart().StartsWith("{\"error")) throw new InvalidOperationException(text.Trim());
                return text;
            }
        }

        string RunCli(byte[] audio, int context)
        {
            string wav = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch", "dictation.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(wav));
            try
            {
                File.WriteAllBytes(wav, audio);
                var start = new ProcessStartInfo(cli, "-m \"" + model + "\" -f \"" + wav + "\" -nt -np -l " + language + " -t " + Threads + " -bs 1 -bo 1 -nf -sns -ac " + context + " --prompt \"" + prompt + "\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(cli) };
                using (var p = Process.Start(start))
                {
                    var output = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(40000)) p.Kill();
                    p.WaitForExit();
                    if (p.ExitCode != 0) throw new InvalidOperationException("whisper-cli exited with " + p.ExitCode);
                    return output.Result;
                }
            }
            finally { try { File.Delete(wav); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
        }
    }
}
