// Screen recording: what every button calls (menu bar, island, Control Center, widgets, hotkey).
// ToggleRecord: idle -> the toolbar (RecUi.cs); counting down -> cancel; recording -> stop. Engine: RecEngine.cs.
// Settings (dock.txt): rec-target, rec-monitor, rec-region, rec-mic, rec-mic-id, rec-system, rec-clicks, rec-cursor,
// rec-timer, rec-thumb, rec-clipboard, rec-quality, rec-fps, rec-remember, rec-hotkey, record-folder.

using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    enum RecKind { Screen, Window, Region }

    static class RecCfg
    {
        static bool B(string k, bool def) { return SetCfg.GetBool(k, def); }
        static int N(string k, int def) { int v; return int.TryParse(SetCfg.Get(k), out v) ? v : def; }
        public static bool Mic { get { return B("rec-mic", false); } set { SetCfg.SetBool("rec-mic", value); } }
        public static string MicId { get { string s = SetCfg.Get("rec-mic-id"); return string.IsNullOrEmpty(s) ? null : s; } set { SetCfg.Set("rec-mic-id", value, false); } }
        public static bool System { get { return B("rec-system", true); } set { SetCfg.SetBool("rec-system", value); } }
        public static bool Clicks { get { return B("rec-clicks", false); } set { SetCfg.SetBool("rec-clicks", value); } }
        public static bool Cursor { get { return B("rec-cursor", true); } set { SetCfg.SetBool("rec-cursor", value); } }
        public static bool Thumb { get { return B("rec-thumb", true); } set { SetCfg.SetBool("rec-thumb", value); } }
        public static bool Clipboard { get { return B("rec-clipboard", false); } set { SetCfg.SetBool("rec-clipboard", value); } }
        public static bool Remember { get { return B("rec-remember", true); } set { SetCfg.SetBool("rec-remember", value); } }
        public static bool Esc { get { return B("rec-esc", true); } set { SetCfg.SetBool("rec-esc", value); } }
        public static bool Hotkey { get { return B("rec-hotkey", false); } set { SetCfg.SetBool("rec-hotkey", value); RecHotkey.Apply(); } }
        public static int Timer { get { return N("rec-timer", 0); } set { SetCfg.Set("rec-timer", value.ToString(), false); } }
        public static int Quality { get { return Math.Max(0, Math.Min(2, N("rec-quality", 1))); } set { SetCfg.Set("rec-quality", value.ToString(), false); } }
        public static int Fps { get { return N("rec-fps", 60) <= 30 ? 30 : 60; } set { SetCfg.Set("rec-fps", value.ToString(), false); } }
        public static RecKind Target
        {
            get { return Remember ? (RecKind)Math.Max(0, Math.Min(2, N("rec-target", 0))) : RecKind.Screen; }
            set { SetCfg.Set("rec-target", ((int)value).ToString(), false); }
        }

        // The monitor to record: the chosen one if it is still there, else the one under the pointer.
        public static Screen Monitor
        {
            get
            {
                string name = SetCfg.Get("rec-monitor");
                foreach (Screen s in Screen.AllScreens) if (s.DeviceName == name) return s;
                return Screen.FromPoint(global::System.Windows.Forms.Cursor.Position);
            }
            set { SetCfg.Set("rec-monitor", value == null ? null : value.DeviceName, false); }
        }

        public static Rectangle Region
        {
            get
            {
                string[] p = (SetCfg.Get("rec-region") ?? "").Split(',');
                int x, y, w, h;
                if (!Remember || p.Length != 4 || !int.TryParse(p[0], out x) || !int.TryParse(p[1], out y) || !int.TryParse(p[2], out w) || !int.TryParse(p[3], out h) || w < 64 || h < 64) return Rectangle.Empty;
                return new Rectangle(x, y, w, h);
            }
            set { SetCfg.Set("rec-region", value.X + "," + value.Y + "," + value.Width + "," + value.Height, false); }
        }
    }

    static partial class ScreenCapture
    {
        static volatile RecEngine rec;
        static SynchronizationContext recUi;
        static bool exitHooked;
        static IDisposable recOverlays;

        public static bool Recording { get { return rec != null; } }
        public static bool RecPaused { get { RecEngine e = rec; return e != null && e.Paused; } }
        public static TimeSpan RecElapsed { get { RecEngine e = rec; return e == null ? TimeSpan.Zero : e.Elapsed; } }
        public static string RecClock { get { int s = (int)RecElapsed.TotalSeconds; return (s >= 3600 ? s / 3600 + ":" + (s / 60 % 60).ToString("00") : (s / 60).ToString()) + ":" + (s % 60).ToString("00"); } }
        // Changes whenever an indicator has to repaint.
        public static string RecKey { get { return Recording ? RecClock + (RecPaused ? "p" : "") : ""; } }

        public static void ToggleRecord()
        {
            try
            {
                if (RecCountdown.Cancel()) return;
                if (rec != null) { StopRecording(); return; }
                RecToolbar.Toggle();
            }
            catch (Exception e) { Program.Log("Record: " + e); Toast("Recording failed: " + e.Message); }
        }

        // Test hook (scratchclick.trigger): @record, @record-start (this display, current settings), @record-pause, @record-stop.
        internal static void RecordTrigger(string what)
        {
            if (what == "@record-start") BeginRecording(new RecOptions { Monitor = RecCfg.Monitor.Bounds });
            else if (what == "@record-pause") PauseRecording();
            else if (what == "@record-stop") StopRecording();
            else ToggleRecord();
        }

        public static void StopRecording()
        {
            RecEngine e = rec;
            if (e == null) return;
            CloseOverlays();
            e.Stop();
        }

        public static void PauseRecording()
        {
            RecEngine e = rec;
            if (e != null) e.Pause(!e.Paused);
        }

        static void CloseOverlays() { RecEscape.Off(); if (recOverlays != null) { recOverlays.Dispose(); recOverlays = null; } }

        static RecEngine discarded; // cancelled with Esc: its file is not kept

        // Stops the recording and throws the video away.
        public static void CancelRecording()
        {
            if (rec == null) return;
            discarded = rec;
            StopRecording();
        }

        // Counts down if a timer is set, then records. Call on a UI thread.
        public static void BeginRecording(RecOptions o)
        {
            if (rec != null) return;
            CaptureCard.CloseCurrent();
            Rectangle where = o.Window != IntPtr.Zero || o.Region.IsEmpty ? o.Monitor : o.Region;
            // a short pause lets the toolbar and picker leave the screen
            RecCountdown.Run(RecCfg.Timer, where, () => Launch(o));
        }

        static void Launch(RecOptions o)
        {
            try
            {
                if (rec != null) return;
                recUi = SynchronizationContext.Current;
                string dir = RecordFolder.Resolve();
                string stem = Path.Combine(dir, "Screen Recording " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss"));
                o.Path = stem + ".mp4";
                for (int i = 2; File.Exists(o.Path); i++) o.Path = stem + " " + i + ".mp4";
                o.Cursor = RecCfg.Cursor; o.SystemAudio = RecCfg.System; o.Mic = RecCfg.Mic; o.MicId = RecCfg.MicId; o.Fps = RecCfg.Fps; o.Quality = RecCfg.Quality;
                var engine = new RecEngine(o);
                string file = o.Path;
                engine.Started += () => { Program.Log("Recording started: " + file); if (engine.Warning != null) Toast(engine.Warning); };
                engine.Done += error => recUi.Post(_ => Finished(engine, file, error), null);
                if (!exitHooked) { exitHooked = true; Application.ApplicationExit += (s, e) => { RecEngine r = rec; if (r != null) { r.Stop(); r.Wait(5000); } }; }
                rec = engine;
                recOverlays = new RecOverlays(o.Window == IntPtr.Zero ? o.Region : Rectangle.Empty, RecCfg.Clicks && o.Window == IntPtr.Zero);
                engine.Start();
                if (RecCfg.Esc) RecEscape.On();
            }
            catch (Exception e) { rec = null; CloseOverlays(); Program.Log("Record: " + e); Toast("Recording failed: " + e.Message); }
        }

        static void Finished(RecEngine engine, string file, string error)
        {
            if (rec == engine) { rec = null; CloseOverlays(); }
            try
            {
                if (discarded == engine)
                {
                    discarded = null;
                    File.Delete(file);
                    Program.Log("Recording cancelled: " + file);
                    Toast("Recording cancelled");
                    return;
                }
                var info = new FileInfo(file);
                bool saved = info.Exists && info.Length > 0;
                if (error != null) Toast("Recording failed: " + error);
                if (!saved) return;
                Program.Log("Recording saved: " + file + " (" + info.Length / 1024 + " KB)");
                if (RecCfg.Clipboard) CaptureActions.Run(CaptureAction.CopyFile, file);
                if (error != null) return;
                if (RecCfg.Thumb) CaptureAfter.File(file);
                else Toast("Recording saved");
            }
            catch (Exception e) { Program.Log("Recording finish: " + e.Message); }
        }
    }

    // Esc cancels a running recording. Registered only while one runs, so other apps get Esc back right after.
    static class RecEscape
    {

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312) { ScreenCapture.CancelRecording(); return; }
                base.WndProc(ref m);
            }
        }

        static Sink sink;

        public static void On()
        {
            Off();
            sink = new Sink();
            sink.CreateHandle(new CreateParams());
            if (!Native.RegisterHotKey(sink.Handle, 1, 0x4000, 0x1B)) Program.Log("Esc is taken by another app: it won't cancel this recording");
        }

        // Destroying the window also drops its hotkey.
        public static void Off() { if (sink != null) { sink.DestroyHandle(); sink = null; } }
    }

    // Optional Ctrl+Alt+Shift+R: starts with the last selection, or stops.
    static class RecHotkey
    {

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312)
                {
                    StartStop();
                    return;
                }
                base.WndProc(ref m);
            }
        }

        static Sink sink;

        internal static void StartStop()
        {
            if (!ScreenCapture.Recording && RecCfg.Remember) RecToolbar.StartLast(); else ScreenCapture.ToggleRecord();
        }

        public static void Apply()
        {
            try
            {
                if (sink != null) { Native.UnregisterHotKey(sink.Handle, 1); sink.DestroyHandle(); sink = null; }
                if (!RecCfg.Hotkey) return;
                sink = new Sink();
                sink.CreateHandle(new CreateParams());
                if (!Native.RegisterHotKey(sink.Handle, 1, 0x1 | 0x2 | 0x4 | 0x4000, (uint)'R')) Program.Log("Recording shortcut Ctrl+Alt+Shift+R is taken by another app");
            }
            catch (Exception e) { Program.Log("Recording shortcut: " + e.Message); }
        }
    }

    // The user's own capture shortcuts (Settings > Screenshots & Recording). All unassigned until recorded there.
    static class CaptureKeys
    {

        public static readonly string[][] Slots =
        {
            new[] { "hotkey-shot-full", "Capture full screen" },
            new[] { "hotkey-shot-region", "Capture selection" },
            new[] { "hotkey-shot-window", "Capture window" },
            new[] { "hotkey-record", "Start/stop recording" },
            new[] { "hotkey-record-window", "Record window" }
        };
        static readonly bool[] taken = new bool[5];
        static Sink sink;

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg != 0x0312) { base.WndProc(ref m); return; }
                int i = m.WParam.ToInt32() - 1;
                if (i == 3) RecHotkey.StartStop();
                else if (i == 4) // stops a recording, else asks which window
                {
                    if (ScreenCapture.Recording) ScreenCapture.StopRecording();
                    else RecPicker.Pick(true, ScreenCapture.BeginRecording);
                }
                else ScreenCapture.Take(i == 0 ? ShotKind.Full : i == 1 ? ShotKind.Region : ShotKind.Window, 0, ScreenCapture.SaveToFile);
            }
        }

        // True when the last Apply could not register this key: Windows or another app owns it.
        public static bool Taken(string cfgKey)
        {
            for (int i = 0; i < Slots.Length; i++) if (Slots[i][0] == cfgKey) return taken[i];
            return false;
        }

        // UI thread: at startup and after every change.
        public static void Apply()
        {
            try
            {
                for (int i = 0; i < Slots.Length; i++)
                {
                    if (sink != null) Native.UnregisterHotKey(sink.Handle, i + 1);
                    taken[i] = false;
                    string text = SetCfg.Get(Slots[i][0]);
                    int mods, vk;
                    if (text == null || !HotkeyHook.TryParse(text, out mods, out vk, true)) continue;
                    if (sink == null) { sink = new Sink(); sink.CreateHandle(new CreateParams()); }
                    uint m = 0x4000; // MOD_NOREPEAT
                    if ((mods & HotkeyHook.ModWin) != 0) m |= 8;
                    if ((mods & HotkeyHook.ModCtrl) != 0) m |= 2;
                    if ((mods & HotkeyHook.ModAlt) != 0) m |= 1;
                    if ((mods & HotkeyHook.ModShift) != 0) m |= 4;
                    taken[i] = !Native.RegisterHotKey(sink.Handle, i + 1, m, (uint)vk);
                    if (taken[i]) Program.Log("Capture shortcut " + text + " is taken by Windows or another app");
                }
            }
            catch (Exception e) { Program.Log("Capture shortcuts: " + e.Message); }
            Dictation.Apply();
        }
    }
}
