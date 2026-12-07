// macOS-style Dictation: a shortcut or Control Center tile starts it, a round Siri bubble follows the microphone level
// while the words are typed, and each finished phrase is typed into the focused field. Windows' own offline recogniser (System.Speech)
// by default; Windows online speech recognition only when the user switches it on. Shortcuts use RegisterHotKey only (no keyboard hook).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class Dictation
    {
        public const string ToggleKey = "Ctrl+Alt+D";
        public static bool On { get { return SetCfg.GetBool("dictation", true); } }

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg != 0x0312) { base.WndProc(ref m); return; }
                int id = m.WParam.ToInt32();
                if (id == 1) { if (pill != null) pill.Finish(); else Start(0, false); }
                else if (id == 2 && pill == null) Start(holdVk, false);
            }
        }

        static Sink sink;
        static int holdVk;
        static DictationPill pill;
        public static bool Listening { get { return pill != null; } }
        static bool asking;

        // UI thread: at startup and after every change (called from CaptureKeys.Apply).
        public static void Apply()
        {
            try
            {
                if (sink != null) { UnregisterHotKey(sink.Handle, 1); UnregisterHotKey(sink.Handle, 2); }
                holdVk = 0;
                if (!On) return;
                Register(1, SetCfg.Get("hotkey-dictation") ?? ToggleKey);
                holdVk = Register(2, SetCfg.Get("hotkey-dictation-hold"));
                if (SetCfg.GetBool("dictation-ok", false) && SetCfg.Get("dictation-engine") != "windows") WhisperDictation.Prewarm();
            }
            catch (Exception e) { Program.Log("Dictation shortcuts: " + e.Message); }
        }

        static int Register(int id, string text)
        {
            int mods, vk;
            if (text == null || !HotkeyHook.TryParse(text, out mods, out vk, true)) return 0;
            if (sink == null) { sink = new Sink(); sink.CreateHandle(new CreateParams()); }
            uint m = 0x4000; // MOD_NOREPEAT
            if ((mods & HotkeyHook.ModWin) != 0) m |= 8;
            if ((mods & HotkeyHook.ModCtrl) != 0) m |= 2;
            if ((mods & HotkeyHook.ModAlt) != 0) m |= 1;
            if ((mods & HotkeyHook.ModShift) != 0) m |= 4;
            if (!RegisterHotKey(sink.Handle, id, m, (uint)vk)) { Program.Log("Dictation shortcut " + text + " is taken by Windows or another app"); return 0; }
            return vk;
        }

        // From Control Center or the menu bar.
        public static void FromTile()
        {
            if (pill != null) { pill.Finish(); return; }
            // The panel has to close and hand the keyboard back to the app being typed into.
            var later = new System.Windows.Forms.Timer { Interval = 300 };
            later.Tick += (s, e) => { later.Dispose(); Start(0, true); };
            later.Start();
        }

        static void Start(int releaseVk, bool restoreFocus)
        {
            if (pill != null || asking) return;
            try
            {
                if (!On) { SettingsForm.ShowSettings("dictation"); return; }
                IntPtr target = restoreFocus ? TypingWindow() : GetForegroundWindow();
                if (!SetCfg.GetBool("dictation-ok", false))
                {
                    asking = true;
                    bool yes = Ask("Enable Dictation?", "Dictation listens through your microphone and types what you say. Speech is recognised on this PC by Windows and is not sent anywhere.", "Enable");
                    asking = false;
                    if (!yes) return;
                    SetCfg.SetBool("dictation-ok", true);
                    if (target != IntPtr.Zero) SetForegroundWindow(target);
                    releaseVk = 0; // the shortcut has long been released
                }
                if (MicBlocked())
                {
                    if (Ask("Microphone access is off", "Allow desktop apps to use the microphone in Windows privacy settings to use Dictation.", "Open Settings"))
                        System.Diagnostics.Process.Start("ms-settings:privacy-microphone");
                    return;
                }
                if (restoreFocus && target != IntPtr.Zero) SetForegroundWindow(target);
                pill = new DictationPill(releaseVk);
                pill.FormClosed += (s, e) => { pill = null; TopBar.DictationChanged(); };
                pill.Open();
                TopBar.DictationChanged();
            }
            catch (Exception e) { asking = false; pill = null; Program.Log("Dictation: " + e); }
        }

        static bool Ask(string title, string text, string yes)
        {
            using (Bitmap logo = DockForm.Logo())
            using (var alert = new MacAlert(title, text, logo, new[] { yes, "Not Now" }, 0, -1))
            {
                alert.ShowDialog();
                return alert.Answer == yes;
            }
        }

        static bool MicBlocked()
        {
            const string key = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
            foreach (string path in new[] { key, key + @"\NonPackaged" })
                try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path)) if (k != null && (k.GetValue("Value") as string) == "Deny") return true; }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return false;
        }

        // ---------- the window being typed into ----------

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetTopWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        // The topmost ordinary window of another app (the foreground one when it qualifies).
        static IntPtr TypingWindow()
        {
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            IntPtr h = GetTopWindow(IntPtr.Zero);
            for (int i = 0; h != IntPtr.Zero && i < 2000; i++, h = GetWindow(h, 2))
            {
                uint pid; GetWindowThreadProcessId(h, out pid);
                int ex = GetWindowLong(h, -20);
                if (pid == me || !IsWindowVisible(h) || IsIconic(h) || (ex & (0x80 | 0x08000000 | 0x8)) != 0 || GetWindowTextLength(h) == 0) continue;
                return h;
            }
            return IntPtr.Zero;
        }
    }

    sealed partial class DictationPill : Form
    {
        const int HeightPx = 76, CaptionWide = 330, Margin_ = 24; // logical pixels: the bubble's size and room for its glow
        readonly int releaseVk; // push-to-talk: stop when this key comes up (0: press again to stop)
        readonly float s;
        readonly VsyncDriver frames;
        Surface surface;
        Rectangle area;
        Point anchor; // centre x, top y of the pill
        SpeechRecognitionEngine engine;
        WhisperDictation whisper; // the default engine when a model is on this PC
        readonly object gate = new object();
        readonly StringBuilder pending = new StringBuilder();
        string partial = "", note = "Starting...";
        volatile int level;
        volatile bool finished; // the recogniser has delivered everything
        bool stopping, closing, startOfSentence = true, typedAny;
        double clock;
        Spring shown, grow;
        float loud; // 0..1, the voice level, smoothed
        Windows.Media.SpeechRecognition.SpeechRecognizer online; // opt-in
        int heardAt = Environment.TickCount, stopAt;

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

        public DictationPill(int releaseVk)
        {
            this.releaseVk = releaseVk;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
            Text = "Dictation";
            Point caret; bool atCaret = Caret(out caret);
            Screen screen = Screen.FromPoint(atCaret ? caret : Cursor.Position);
            s = Dpi.Of(screen);
            area = screen.WorkingArea;
            anchor = atCaret ? new Point(caret.X, caret.Y + (int)(8 * s)) : new Point(area.Left + area.Width / 2, area.Bottom - (int)((HeightPx + 90) * s));
            if (anchor.Y + (HeightPx + Margin_) * s > area.Bottom) anchor.Y = caret.Y - (int)((HeightPx + 32) * s);
            Bounds = new Rectangle(anchor.X, anchor.Y, 1, 1);
            frames = new VsyncDriver(this, Step);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80000 | 0x80 | 0x8; return cp; } } // no-activate, layered, tool, topmost

        public void Open()
        {
            Show();
            RegisterHotKey(Handle, 1, 0x4000, 0x1B); // Esc, only while the pill exists
            frames.Wake();
            MicMeter.Forget();
            string culture = SetCfg.Get("dictation-language");
            bool cloud = SetCfg.GetBool("dictation-online", false);
            ThreadPool.QueueUserWorkItem(_ => { if (cloud && ListenOnline()) return; if (SetCfg.Get("dictation-engine") != "windows" && ListenWhisper(culture)) return; Listen(culture); });
        }

        // Windows online speech recognition (Microsoft's servers), in the Windows speech language. False: use the offline one.
        bool ListenOnline()
        {
            try
            {
                var r = new Windows.Media.SpeechRecognition.SpeechRecognizer();
                var built = WinRt.Wait(r.CompileConstraintsAsync(), 10000); // no constraints: free dictation
                if (built.Status != Windows.Media.SpeechRecognition.SpeechRecognitionResultStatus.Success) throw new InvalidOperationException(built.Status.ToString());
                r.HypothesisGenerated += (o, a) => { lock (gate) { partial = a.Hypothesis.Text; heardAt = Environment.TickCount; } };
                var session = r.ContinuousRecognitionSession;
                session.ResultGenerated += (o, a) =>
                {
                    lock (gate)
                    {
                        partial = ""; heardAt = Environment.TickCount;
                        if (a.Result.Status == Windows.Media.SpeechRecognition.SpeechRecognitionResultStatus.Success && a.Result.Confidence != Windows.Media.SpeechRecognition.SpeechRecognitionConfidence.Rejected) Queue(a.Result.Text);
                    }
                };
                session.Completed += (o, a) =>
                {
                    if (a.Status != Windows.Media.SpeechRecognition.SpeechRecognitionResultStatus.Success) Program.Log("Dictation online ended: " + a.Status);
                    lock (gate) { if (!stopping) { stopping = true; stopAt = Environment.TickCount + 4000; } finished = true; }
                };
                WinRt.Wait(session.StartAsync(), 10000);
                bool unwanted;
                lock (gate)
                {
                    unwanted = closing || stopping;
                    if (unwanted) finished = true;
                    else { online = r; note = ""; heardAt = Environment.TickCount; }
                }
                if (unwanted) { WinRt.Wait(session.CancelAsync(), 5000); r.Dispose(); }
                return true;
            }
            catch (Exception ex) { Program.Log("Dictation online unavailable, using offline: " + ex.Message); return false; }
        }

        bool ListenWhisper(string culture)
        {
            try
            {
                if (!WhisperDictation.Available) return false;
                var w = new WhisperDictation(culture, live, v => level = v,
                    text => { lock (gate) { if (text != null) partial = text; heardAt = Environment.TickCount; } },
                    Confirm,
                    () => { if (whisper != null) finished = true; },
                    () => ThreadPool.QueueUserWorkItem(_ => FallBack(culture)));
                lock (gate)
                {
                    if (closing || stopping) { finished = true; return true; }
                    w.Start();
                    whisper = w;
                    note = "";
                    heardAt = Environment.TickCount;
                }
                return true;
            }
            catch (Exception ex) { Program.Log("Dictation whisper unavailable, using Windows: " + ex.Message); return false; }
        }

        // Whisper stopped answering: carry on with the Windows recogniser.
        void FallBack(string culture)
        {
            lock (gate)
            {
                if (closing || stopping || whisper == null) return;
                whisper.Cancel(); whisper = null; partial = ""; finished = false;
            }
            Listen(culture);
        }

        static SpeechRecognitionEngine NewRecognizer(string culture)
        {
            RecognizerInfo pick = null;
            foreach (RecognizerInfo r in SpeechRecognitionEngine.InstalledRecognizers())
            {
                if (pick == null || r.Culture.Equals(CultureInfo.CurrentUICulture)) pick = r;
                if (r.Culture.Name == culture) { pick = r; break; }
            }
            if (pick == null) return null;
            var e = new SpeechRecognitionEngine(pick);
            e.SetInputToDefaultAudioDevice();
            e.LoadGrammar(new DictationGrammar());
            return e;
        }

        void Listen(string culture)
        {
            try
            {
                var e = NewRecognizer(culture);
                if (e == null) { Fail("Add speech recognition in Windows language settings"); return; }
                e.BabbleTimeout = TimeSpan.Zero; e.InitialSilenceTimeout = TimeSpan.Zero;
                e.EndSilenceTimeout = TimeSpan.FromSeconds(0.8); // longer phrases give the recogniser more context
                e.EndSilenceTimeoutAmbiguous = TimeSpan.FromSeconds(1.2);
                e.AudioLevelUpdated += (o, a) => level = a.AudioLevel;
                e.SpeechHypothesized += (o, a) => { lock (gate) { partial = a.Result.Text; heardAt = Environment.TickCount; } };
                e.SpeechRecognized += (o, a) =>
                {
                    lock (gate) { partial = ""; heardAt = Environment.TickCount; if (a.Result.Confidence > 0.1f) Queue(a.Result.Text); }
                };
                e.RecognizeCompleted += (o, a) => { if (a.Error != null) Program.Log("Dictation: " + a.Error.Message); finished = true; };
                lock (gate)
                {
                    if (closing || stopping) { e.Dispose(); finished = true; return; }
                    engine = e;
                    e.RecognizeAsync(RecognizeMode.Multiple);
                    note = "";
                    heardAt = Environment.TickCount;
                }
            }
            catch (Exception ex) { Program.Log("Dictation: " + ex.Message); Fail("Microphone not available"); }
        }

        void Fail(string why)
        {
            lock (gate) { note = why; stopping = true; stopAt = Environment.TickCount + 2600; finished = true; }
        }

        // Spoken punctuation, spacing and capitals. Called with the gate held.
        void Queue(string text) { pending.Append(Format(text, ref startOfSentence, ref typedAny)); }

        static string Format(string text, ref bool startOfSentence, ref bool typedAny)
        {
            text = Regex.Replace(text, @"\s*\b(new paragraph)\b\s*", "\n\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\s*\b(new line|newline)\b\s*", "\n", RegexOptions.IgnoreCase);
            string[][] marks = { new[] { "full stop|period", "." }, new[] { "comma", "," }, new[] { "question mark", "?" }, new[] { "exclamation mark|exclamation point", "!" }, new[] { "semicolon", ";" }, new[] { "colon", ":" } };
            foreach (string[] m in marks) text = Regex.Replace(text, @"\s*\b(" + m[0] + @")\b", m[1], RegexOptions.IgnoreCase);
            if (text.Length == 0) return "";
            var t = new StringBuilder(text);
            bool capital = startOfSentence;
            for (int i = 0; i < t.Length; i++)
            {
                if (char.IsLetter(t[i])) { if (capital) t[i] = char.ToUpper(t[i]); capital = false; }
                else if (t[i] == '.' || t[i] == '?' || t[i] == '!' || t[i] == '\n') capital = true;
            }
            string result = (typedAny && ".,?!;:\n".IndexOf(t[0]) < 0 ? " " : "") + t;
            startOfSentence = capital;
            typedAny = t[t.Length - 1] != '\n';
            return result;
        }

        // Stops listening; words already spoken are still typed.
        public void Finish()
        {
            SpeechRecognitionEngine e;
            Windows.Media.SpeechRecognition.SpeechRecognizer o;
            lock (gate)
            {
                if (stopping) return;
                stopping = true; stopAt = Environment.TickCount + (whisper != null ? 45000 : 4000); e = engine; o = online;
                if (whisper != null) { if (partial.Length == 0) partial = "Transcribing..."; whisper.Stop(); }
                else if (e == null && o == null) finished = true;
            }
            if (o != null) ThreadPool.QueueUserWorkItem(_ => { try { WinRt.Wait(o.ContinuousRecognitionSession.StopAsync(), 4000); } catch (Exception ex) { Program.Log("Dictation: " + ex.Message); } finished = true; });
            if (e != null) ThreadPool.QueueUserWorkItem(_ => { try { e.RecognizeAsyncStop(); } catch (Exception ex) { Program.Log("Dictation: " + ex.Message); finished = true; } });
        }

        void Cancel()
        {
            lock (gate) { pending.Length = 0; partial = ""; }
            // Esc discards the words not yet confirmed, as long as it is still safe to take them back.
            if (tail.Length > 0 && GetForegroundWindow() == tailWindow && !Moved()) { Type("", tail.Length); tail = ""; }
            Dismiss();
        }

        void Dismiss()
        {
            SpeechRecognitionEngine e;
            Windows.Media.SpeechRecognition.SpeechRecognizer o;
            lock (gate) { if (closing) return; closing = true; stopping = true; e = engine; engine = null; o = online; online = null; if (whisper != null) whisper.Cancel(); }
            if (o != null) ThreadPool.QueueUserWorkItem(_ =>
            {
                try { WinRt.Wait(o.ContinuousRecognitionSession.CancelAsync(), 4000); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // already stopped
                try { o.Dispose(); } catch (Exception ex) { Program.Log("Dictation: " + ex.Message); }
            });
            if (e != null) ThreadPool.QueueUserWorkItem(_ => { try { e.RecognizeAsyncCancel(); e.Dispose(); } catch (Exception ex) { Program.Log("Dictation: " + ex.Message); } });
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) { Cancel(); return; }
            if (m.Msg == 0x0021) { m.Result = (IntPtr)3; return; } // MA_NOACTIVATE
            base.WndProc(ref m);
        }

        protected override void OnMouseDown(MouseEventArgs e) { Finish(); }

        static bool Held(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        void Step()
        {
            if (IsDisposed) return;
            if (releaseVk != 0 && !stopping && !Held(releaseVk)) Finish();
            if (!stopping && note.Length == 0 && Environment.TickCount - heardAt > 30000) Finish(); // silence, as macOS
            string label;
            if (!closing) TypeNow();
            lock (gate)
            {
                label = note.Length > 0 ? note : partial;
                if (stopping && !closing && Environment.TickCount - stopAt > 0) { pending.Length = 0; finished = true; }
            }
            bool done;
            lock (gate) done = stopping && finished && pending.Length == 0 && (note.Length == 0 || note == "Starting..." || Environment.TickCount - stopAt > 0);
            if (done) Dismiss();

            double dt = frames.Dt;
            clock += dt;
            // A round mic bubble springs into the capsule and collapses back into it.
            shown.Step(closing ? 0 : 1, closing ? 20 : 24, 1, dt);
            grow.Step(closing ? 0 : 1, closing ? 22 : 15, 1, dt);
            if (closing && shown.Value < 0.03) { frames.Sleep(); Close(); return; }
            if (online != null) level = (int)(Math.Sqrt(Math.Max(0, MicMeter.Peak())) * 80); // that recogniser reports no level
            float heard = stopping ? 0 : Math.Min(1f, level / 60f);
            loud += (heard - loud) * (float)Math.Min(1, dt * (heard > loud ? 22 : 8)); // quick rise, soft fall
            Render(label);
        }

        // A round glass bubble holding Siri's light (SiriLight, after github.com/WillSuo-Github/Siri27SiriAnimation): the wave
        // follows the voice, the drops circle while starting or finishing. Messages appear in a capsule under the bubble.
        void Render(string label)
        {
            double open = Math.Max(0, Math.Min(1, grow.Value));
            string said = note == "Starting..." ? "" : label;
            if (said.Length > 44) said = "..." + said.Substring(said.Length - 42);
            string text = said.Length > 0 ? Typography.Safe(said) : "";
            int w = (int)Math.Ceiling((text.Length > 0 ? CaptionWide : HeightPx + 2 * Margin_) * s);
            int h = (int)Math.Ceiling((HeightPx + 2 * Margin_ + (text.Length > 0 ? 34 : 0)) * s);
            if (surface == null || surface.Width != w || surface.Height != h) { if (surface != null) surface.Dispose(); surface = new Surface(w, h); }
            using (Graphics g = Graphics.FromImage(surface.Bitmap))
            {
                g.Clear(Color.Transparent);
                Typography.Prepare(g);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float cx = w / 2f, cy = (Margin_ + HeightPx / 2f) * s;
                float d = (float)(HeightPx * (0.35 + 0.65 * open) * (1 + 0.07 * loud)) * s; // springs open, swells with the voice
                var ball = new RectangleF(cx - d / 2, cy - d / 2, d, d);
                using (var fill = new LinearGradientBrush(RectangleF.Inflate(ball, 1, 1), Color.FromArgb(242, 6, 6, 12), Color.FromArgb(242, 40, 40, 54), 90f))
                    g.FillEllipse(fill, ball);
                var state = g.Save();
                using (var inside = new GraphicsPath())
                {
                    inside.AddEllipse(ball);
                    g.SetClip(inside);
                    if (stopping || note.Length > 0) SiriLight.Dots(g, cx, cy, d * 0.19f, clock, (float)open);
                    else SiriLight.Wave(g, ball, clock, loud, (float)open);
                }
                g.Restore(state);
                GlassRim.Draw(g, ball, d / 2, s, false, false);
                if (text.Length > 0)
                {
                    Font font = Typography.FontFor(Typography.Text(9f * s), text);
                    float tw = Math.Min(w - 8 * s, g.MeasureString(text, font).Width + 20 * s);
                    var box = new RectangleF(cx - tw / 2, (Margin_ + HeightPx + 12) * s, tw, 26 * s);
                    using (var fill = new SolidBrush(Color.FromArgb(232, 28, 28, 32)))
                    using (GraphicsPath p = Capsule(box)) g.FillPath(fill, p);
                    using (var white = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
                    using (var f = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(text, font, white, box, f);
                }
            }
            int x = anchor.X - w / 2;
            x = Math.Max(area.Left, Math.Min(area.Right - w, x));
            int y = anchor.Y - (int)(Margin_ * s) + (int)((1 - shown.Value) * 8 * s);
            surface.Present(Handle, x, y, (byte)Math.Max(0, Math.Min(255, shown.Value * 255)));
        }

        static GraphicsPath Capsule(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r.Width, r.Height);
            if (r.Width >= r.Height) { p.AddArc(r.X, r.Y, d, d, 90, 180); p.AddArc(r.Right - d, r.Y, d, d, 270, 180); }
            else { p.AddArc(r.X, r.Y, d, d, 180, 180); p.AddArc(r.X, r.Bottom - d, d, d, 0, 180); }
            p.CloseFigure();
            return p;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Dismiss();
            frames.Dispose();
            if (surface != null) surface.Dispose();
            base.OnFormClosed(e);
        }

        // ---------- typing and the caret ----------

        [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct MOUSEPAD { public int a, b; public uint c, d, e; public IntPtr f; }
        [StructLayout(LayoutKind.Explicit)] struct UNION { [FieldOffset(0)] public KEYBDINPUT key; [FieldOffset(0)] public MOUSEPAD size; }
        [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public UNION u; }
        [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);

        static void Type(string text, int erase)
        {
            var list = new List<INPUT>();
            for (int k = 0; k < erase * 2; k++) // Backspace over unconfirmed words
            {
                var back = new INPUT { type = 1 };
                back.u.key.vk = 0x08; back.u.key.flags = (uint)(k % 2 == 1 ? 2 : 0);
                list.Add(back);
            }
            foreach (char c in text)
                for (int up = 0; up < 2; up++)
                {
                    var i = new INPUT { type = 1 };
                    if (c == '\n') i.u.key.vk = 0x0D; else { i.u.key.scan = c; i.u.key.flags = 4; } // KEYEVENTF_UNICODE
                    if (up == 1) i.u.key.flags |= 2;
                    list.Add(i);
                }
            if (list.Count > 0 && SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(INPUT))) != list.Count) Program.Log("Dictation: the focused app refused the text (running as administrator?)");
        }

        [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int size, flags; public IntPtr active, focus, capture, menu, moveSize, caret; public int left, top, right, bottom; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);

        static bool Caret(out Point at)
        {
            at = Point.Empty;
            var info = new GUITHREADINFO { size = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            if (!GetGUIThreadInfo(0, ref info) || info.caret == IntPtr.Zero) return false;
            var p = new Point(info.left, info.bottom);
            if (!ClientToScreen(info.caret, ref p)) return false;
            at = p;
            return true;
        }
    }

    // Peak level of the default microphone, 0..1.
    static class MicMeter
    {
        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMeter { [PreserveSig] int GetPeakValue(out float peak); }
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnum { [PreserveSig] int EnumAudioEndpoints(int f, int m, out IntPtr d); [PreserveSig] int GetDefaultAudioEndpoint(int f, int r, out IDev d); }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDev { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }

        static IMeter meter;

        public static float Peak()
        {
            try
            {
                if (meter == null)
                {
                    IDev dev; object o; Guid iid = typeof(IMeter).GUID;
                    if (((IEnum)CoreAudio.NewEnumerator()).GetDefaultAudioEndpoint(1, 0, out dev) != 0 || dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return 0;
                    meter = (IMeter)o;
                }
                float p;
                if (meter.GetPeakValue(out p) == 0) return p;
                meter = null; return 0;
            }
            catch { meter = null; return 0; }
        }

        public static void Forget() { meter = null; } // the default microphone may change between uses
    }

    partial class TopBar
    {
        internal static void DictationChanged() { foreach (var bar in Application.OpenForms.OfType<TopBar>().ToList()) bar.Redraw(); }
    }

    sealed partial class SettingsForm
    {
        static void SpeechWizard(string page)
        {
            try { System.Diagnostics.Process.Start(System.IO.Path.Combine(Environment.SystemDirectory, @"Speech\SpeechUX\SpeechUXWiz.exe"), page); }
            catch (Exception ex) { Program.Log("Speech setup: " + ex.Message); MacBox.Show("Windows speech setup could not be opened.", "MacDock"); }
        }

        void DictationPage()
        {
            Head("Dictation");
            SetCard c = NewCard();
            Toggle(c, "Dictation", Dictation.On, v => { SetCfg.SetBool("dictation", v); Dictation.Apply(); TopBar.DictationChanged(); });
            var names = new List<RecognizerInfo>();
            try { names.AddRange(SpeechRecognitionEngine.InstalledRecognizers()); }
            catch (Exception ex) { Program.Log("Dictation languages: " + ex.Message); }
            string saved = SetCfg.Get("dictation-language");
            int at = names.FindIndex(r => r.Culture.Name == saved);
            Link(c, "Language", at < 0 ? "System default" : names[at].Culture.DisplayName, () =>
            {
                SetCfg.Set("dictation-language", at + 1 < names.Count ? names[at + 1].Culture.Name : "", true);
                BuildPage(current);
            });
            Note(SetCfg.GetBool("dictation-online", false) ? "Online recognition is on: speech is sent to Microsoft." : "Speech is recognised on this PC.");

            Head("Keyboard shortcuts");
            c = NewCard();
            HotkeyRow(c, "Start/stop dictation", "hotkey-dictation", Dictation.ToggleKey, true);
            HotkeyRow(c, "Hold to talk", "hotkey-dictation-hold", "None", true);
            Note("Esc cancels. Say \"period\", \"comma\" or \"new line\".");

            Head("Options");
            SubPageCard("dictation-engine", "dictation-advanced");
            c = NewCard();
            Link(c, "Menu bar icon", null, () => BeginInvoke((Action)(() => GoTo("menubar-controls", true))));
        }

        void DictationEnginePage()
        {
            SpeechEngineRows();
        }

        void DictationTypingRows(SetCard c)
        {
            bool accurate = SetCfg.Get("dictation-mode") == "accurate";
            bool careful = SetCfg.Get("dictation-speed") == "careful";
            if (!SherpaDictation.Selected) Link(c, "Whisper speed", careful ? "Careful" : "Fast", () =>
            {
                SetCfg.Set("dictation-speed", careful ? "fast" : "careful", true);
                BuildPage(current);
            });
            Link(c, "Typing", accurate ? "Accurate (wait for pause)" : "Real-time", () =>
            {
                SetCfg.Set("dictation-mode", accurate ? "realtime" : "accurate", true);
                BuildPage(current);
            });
        }

        void DictationAdvancedPage()
        {
            Head("Whisper");
            SetCard c = NewCard();
            string model = WhisperDictation.Model;
            if (model != null) Info(c, "Whisper model", System.IO.Path.GetFileName(model) + " (" + (new System.IO.FileInfo(model).Length / 1000000) + " MB)").Sub = System.IO.Path.GetDirectoryName(model);
            Link(c, "Choose Whisper model...", null, () =>
            {
                using (var d = new MacOpenDialog { Title = "Choose a whisper.cpp model (ggml-*.bin)", Filter = "Whisper models|*.bin" })
                    if (d.ShowDialog(this) == DialogResult.OK) { SetCfg.Set("dictation-whisper", d.FileName, true); BeginInvoke((Action)(() => BuildPage(current))); }
            });

            Head("Windows recognition");
            c = NewCard();
            Toggle(c, "Use online recognition", SetCfg.GetBool("dictation-online", false), v => SetCfg.SetBool("dictation-online", v));
            Link(c, "Train Windows to your voice...", null, () => SpeechWizard("UserTraining"));
            Link(c, "Set up microphone...", null, () => SpeechWizard("MicrophoneTraining"));
            Note("Online is more accurate and sends your speech to Microsoft.");
        }
    }
}
