// Meeting mode: a call is detected from the apps Windows reports as using the mic or camera (ConsentStore).
// Mute is the system microphone (works with every app). Camera and Leave send the app's own shortcut to its window,
// only where one exists (Teams, Zoom, Google Meet camera).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    sealed class Meeting
    {
        public string App, Process;
        public bool Mic, Cam, MicMuted;
        public IntPtr Window;
        public Keys[] CamKeys, LeaveKeys;
    }

    static class MeetingWatch
    {
        public static volatile Meeting Current;
        public static DateTime Since;
        static bool mutedByUs;

        // Returns true when what the island shows has changed.
        public static bool Poll(bool on)
        {
            Meeting old = Current, m = on ? Detect(old) : null;
            if (m != null) { bool mu; m.MicMuted = MicMute.Get(out mu) && mu; }
            if (old == null && m != null) Since = DateTime.Now;
            // Never leave the microphone muted after the call that muted it has ended.
            if (m == null && mutedByUs) { MicMute.Set(false); mutedByUs = false; }
            Current = m;
            if (old == null || m == null) return old != m;
            return old.App != m.App || old.Mic != m.Mic || old.Cam != m.Cam || old.MicMuted != m.MicMuted;
        }

        public static void ToggleMute()
        {
            Meeting m = Current;
            bool muted;
            if (m == null || !MicMute.Get(out muted)) return;
            MicMute.Set(!muted);
            mutedByUs = !muted;
            m.MicMuted = !muted;
        }

        // Process names (without .exe) or package ids currently holding the device.
        static List<string> Users(string cap)
        {
            var list = new List<string>();
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + cap))
            {
                if (k == null) return list;
                foreach (string n in k.GetSubKeyNames())
                    using (RegistryKey s = k.OpenSubKey(n))
                    {
                        if (s == null) continue;
                        if (n != "NonPackaged") { if (Busy(s)) list.Add(n.ToLowerInvariant()); continue; }
                        foreach (string p in s.GetSubKeyNames())
                            using (RegistryKey t = s.OpenSubKey(p))
                                if (t != null && Busy(t)) list.Add(Path.GetFileNameWithoutExtension(p.Replace('#', '\\')).ToLowerInvariant());
                    }
            }
            return list;
        }

        static bool Busy(RegistryKey k)
        {
            object a = k.GetValue("LastUsedTimeStart"), b = k.GetValue("LastUsedTimeStop");
            return a is long && b is long && (long)a > 0 && (long)b == 0;
        }

        static Meeting Detect(Meeting old)
        {
            List<string> mic = Users("microphone"), cam = Users("webcam");
            var all = new List<string>(mic);
            foreach (string c in cam) if (!all.Contains(c)) all.Add(c);
            foreach (string id in all)
            {
                var m = new Meeting { Mic = mic.Contains(id), Cam = cam.Contains(id) };
                if (id.Contains("teams"))
                {
                    m.App = "Teams"; m.Process = id.Contains("msteams") ? "ms-teams" : "Teams";
                    m.CamKeys = new[] { Keys.ControlKey, Keys.ShiftKey, Keys.O };
                    m.LeaveKeys = new[] { Keys.ControlKey, Keys.ShiftKey, Keys.H };
                }
                else if (id.Contains("zoom"))
                {
                    m.App = "Zoom"; m.Process = "Zoom";
                    m.CamKeys = new[] { Keys.Menu, Keys.V };
                    m.LeaveKeys = new[] { Keys.Menu, Keys.Q };
                }
                else if (id.Contains("webex") || id.Contains("ciscocollab")) { m.App = "Webex"; m.Process = "CiscoCollabHost"; }
                else if (id.Contains("discord")) { m.App = "Discord"; m.Process = "Discord"; }
                else if (id.Contains("slack")) { m.App = "Slack"; m.Process = "slack"; }
                else if (id.Contains("whatsapp")) { m.App = "WhatsApp"; m.Process = "WhatsApp"; }
                else if (id.Contains("skype")) { m.App = "Skype"; m.Process = "Skype"; }
                else
                {
                    string br = id == "chrome" || id == "msedge" || id == "brave" || id == "firefox" || id == "opera" || id == "vivaldi" ? id
                        : id.Contains("microsoftedge") ? "msedge" : id.Contains("firefox") ? "firefox" : null;
                    if (br == null) continue;
                    string title;
                    m.Process = br;
                    m.Window = FindWindow(br, out title);
                    string kind = Kind(title);
                    if (kind == null && !(m.Mic && m.Cam))
                    {
                        // The meeting tab may be in the background: keep a call that was already recognised.
                        if (old == null || old.Process != br) continue;
                        m.App = old.App;
                    }
                    else m.App = kind ?? "Video call";
                    if (kind == "Google Meet") m.CamKeys = new[] { Keys.ControlKey, Keys.E };
                    return m;
                }
                string t;
                m.Window = FindWindow(m.Process, out t);
                return m;
            }
            return null;
        }

        static string Kind(string title)
        {
            if (title == null) return null;
            if (title.StartsWith("Meet - ") || title.StartsWith("Meet – ") || title.Contains("Google Meet")) return "Google Meet";
            if (title.Contains("Microsoft Teams")) return "Teams";
            if (title.Contains("Zoom Meeting")) return "Zoom";
            if (title.Contains("Webex")) return "Webex";
            if (title.Contains("Jitsi")) return "Jitsi";
            if (title.Contains("Whereby")) return "Whereby";
            return null;
        }

        delegate bool EnumProc(IntPtr h, IntPtr p);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr p);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

        // The app's window, preferring one whose title looks like a meeting.
        static IntPtr FindWindow(string process, out string title)
        {
            var ids = new HashSet<uint>();
            foreach (Process p in Process.GetProcessesByName(process)) { ids.Add((uint)p.Id); p.Dispose(); }
            IntPtr best = IntPtr.Zero;
            string bestTitle = null;
            if (ids.Count > 0)
                EnumWindows(delegate (IntPtr h, IntPtr x)
                {
                    uint pid; GetWindowThreadProcessId(h, out pid);
                    if (!ids.Contains(pid) || !IsWindowVisible(h)) return true;
                    var sb = new StringBuilder(256);
                    if (GetWindowText(h, sb, 256) == 0) return true;
                    string t = sb.ToString();
                    bool meet = Kind(t) != null || t.Contains("Meeting");
                    if (best == IntPtr.Zero || meet) { best = h; bestTitle = t; }
                    return !meet;
                }, IntPtr.Zero);
            title = bestTitle;
            return best;
        }

        public static void Focus(Meeting m)
        {
            if (m.Window == IntPtr.Zero) return;
            if (IsIconic(m.Window)) ShowWindow(m.Window, 9);
            SetForegroundWindow(m.Window);
        }

        // Brings the call window forward and presses its shortcut. Nothing is typed if the window did not come forward.
        public static void Send(Meeting m, Keys[] keys)
        {
            if (keys == null || m.Window == IntPtr.Zero) return;
            Focus(m);
            var t = new System.Windows.Forms.Timer { Interval = 150 };
            t.Tick += delegate
            {
                t.Dispose();
                if (GetForegroundWindow() != m.Window) return;
                foreach (Keys k in keys) keybd_event((byte)k, 0, 0, IntPtr.Zero);
                for (int i = keys.Length - 1; i >= 0; i--) keybd_event((byte)keys[i], 0, 2, IntPtr.Zero);
            };
            t.Start();
        }
    }

    // Default communications microphone: mute state.
    static class MicMute
    {
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnum { [PreserveSig] int EnumAudioEndpoints(int f, int m, out IntPtr d); [PreserveSig] int GetDefaultAudioEndpoint(int f, int r, out IDev d); }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDev { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IVol
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
            [PreserveSig] int GetChannelCount(out uint n);
            [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float db);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        static IVol Open()
        {
            var en = (IEnum)CoreAudio.NewEnumerator();
            IDev dev;
            if (en.GetDefaultAudioEndpoint(1, 2, out dev) != 0 || dev == null) return null; // capture, communications
            Guid iid = typeof(IVol).GUID;
            object o;
            return dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0 ? null : (IVol)o;
        }

        public static bool Get(out bool muted)
        {
            muted = false;
            try { IVol v = Open(); return v != null && v.GetMute(out muted) == 0; }
            catch { return false; }
        }

        public static void Set(bool muted)
        {
            try { IVol v = Open(); Guid ctx = Guid.Empty; if (v != null) v.SetMute(muted, ref ctx); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }

    sealed partial class IslandForm
    {
        void DrawMeeting(Graphics g, RectangleF pill, float y, Brush white, Brush gray, int alpha, StringFormat fmt)
        {
            Meeting m = MeetingWatch.Current;
            if (m == null) return;
            float top = pill.Top + y, h = HubRowH, cy = top + h / 2f;
            using (var path = Layered.RoundedRect(new RectangleF(pill.Left + 10, top, pill.Width - 20, h), h / 2f))
            using (var fb = new SolidBrush(A(Color.FromArgb(34, 48, 209, 88), alpha)))
                g.FillPath(fb, path);
            TimeSpan t = DateTime.Now - MeetingWatch.Since;
            string clock = (int)t.TotalMinutes + ":" + t.Seconds.ToString("00");
            string devices = m.MicMuted ? "Mic muted" : m.Mic && m.Cam ? "Mic and camera on" : m.Cam ? "Camera on" : "Mic on";
            g.DrawStringAA(m.App + "  " + clock, boldFont, white, new RectangleF(pill.Left + 24, top, 200 * Ds, h / 2f + 3), new StringFormat(fmt) { LineAlignment = StringAlignment.Far });
            g.DrawStringAA(devices, nameFont, gray, new RectangleF(pill.Left + 24, top + h / 2f + 3, 200 * Ds, h / 2f - 3), new StringFormat(fmt) { LineAlignment = StringAlignment.Near });

            float step = 36 * Ds, x = pill.Right - 18 - 15 * Ds;
            Color neutral = Color.FromArgb(70, 255, 255, 255), red = Color.FromArgb(255, 69, 58);
            if (m.LeaveKeys != null && m.Window != IntPtr.Zero) { HubButton(g, x, cy, "phone.down", red, alpha, delegate { MeetingWatch.Send(m, m.LeaveKeys); }); x -= step; }
            else if (m.Window != IntPtr.Zero) { HubButton(g, x, cy, "window", neutral, alpha, delegate { MeetingWatch.Focus(m); }); x -= step; }
            if (m.CamKeys != null && m.Window != IntPtr.Zero) { HubButton(g, x, cy, m.Cam ? "video" : "video.slash", neutral, alpha, delegate { MeetingWatch.Send(m, m.CamKeys); }); x -= step; }
            HubButton(g, x, cy, m.MicMuted ? "mic.slash" : "mic", m.MicMuted ? red : neutral, alpha, MeetingWatch.ToggleMute);
        }
    }
}
