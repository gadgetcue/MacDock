// Play pressed with no media session at all: open the chosen music app (Settings), else the app that played last
// (native app or web app), minimised and without taking the focus, and get it playing. Neither known: do nothing.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace MacDock
{
    static partial class MediaFeed
    {
        public const string MusicAppKey = "music-app"; // an AppsFolder id; absent = the last played app

        // How to find and start a player again: its app id, or else its exe and arguments; Title ends its window titles.
        sealed class Player { public string Id = "", Exe = "", Args = "", Title = ""; }

        static readonly string LastFile = Path.Combine(AppPaths.DataDir, "lastplayer.txt");
        static string notedTrack;
        static int noting, notedAt, starting;

        static Thread Sta(ThreadStart run)
        {
            var t = new Thread(run) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA); // the shell objects need it
            t.Start();
            return t;
        }

        // Called for every poll that finds something playing; looks again only when the track changes (or until found).
        static void RememberPlayer(string title, string track)
        {
            if (track == notedTrack || unchecked(Environment.TickCount - notedAt) < 5000) return;
            string id = SourceId;
            if (string.IsNullOrEmpty(id) || Interlocked.Exchange(ref noting, 1) == 1) return;
            notedAt = Environment.TickCount;
            Sta(() =>
            {
                try
                {
                    Player p = Identify(id, title);
                    if (p == null) return;
                    string[] lines = { p.Id, p.Exe, p.Args, p.Title };
                    if (!File.Exists(LastFile) || !File.ReadAllLines(LastFile).SequenceEqual(lines))
                    {
                        Directory.CreateDirectory(AppPaths.DataDir);
                        File.WriteAllLines(LastFile, lines);
                    }
                    notedTrack = track;
                    string heard = p.Id.Length > 0 ? p.Id : p.Args.Length == 0 && !MediaSource.IsBrowser(Path.GetFileName(p.Exe)) ? p.Exe : null;
                    if (heard != null && !MediaSource.IsBrowser(heard)) MusicApps.Heard(heard);
                }
                catch (Exception ex) { Program.Log(ex); }
                finally { noting = 0; }
            });
        }

        // Browsers and web views report the engine's id, so the app is read from the window that shows the track.
        static Player Identify(string id, string track)
        {
            IntPtr shown;
            return Identify(id, track, out shown);
        }

        static Player Identify(string id, string track, out IntPtr window)
        {
            window = IntPtr.Zero;
            bool browser = MediaSource.IsBrowser(id);
            if (!browser && MediaSource.Installed(id)) return new Player { Id = id, Title = AppDirectory.NameFor(id) };

            string site = browser ? MediaSource.SiteNow() : null, exeName = Path.GetFileNameWithoutExtension(id);
            foreach (IntPtr h in TopWindows())
            {
                string title = TitleOf(h);
                if (title.Length == 0) continue;
                if (browser ? title.IndexOf(track, StringComparison.OrdinalIgnoreCase) >= 0 : ExeNameOf(h).Equals(exeName, StringComparison.OrdinalIgnoreCase)) { window = h; break; }
                if (site != null && window == IntPtr.Zero && EndsWithName(title, site)) window = h;
            }
            if (window == IntPtr.Zero) return null;

            string end = site != null && EndsWithName(TitleOf(window), site) ? site : "";
            string own = Pwa.AumidOfWindow(window); // Chrome and Edge web apps
            if (own != null && MediaSource.Installed(own)) return new Player { Id = own, Title = end };
            uint pid; Native.GetWindowThreadProcessId(window, out pid);
            string exe = DockForm.ProcessPath(pid);
            return exe == null ? null : new Player { Exe = exe, Args = ArgumentsOf(pid), Title = end };
        }

        static string ArgumentsOf(uint pid)
        {
            try
            {
                using (var search = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
                    foreach (ManagementBaseObject o in search.Get())
                    {
                        string line = ((string)o["CommandLine"] ?? "").Trim();
                        int end = line.StartsWith("\"") ? line.IndexOf('"', 1) : line.IndexOf(' ');
                        return end < 0 ? "" : line.Substring(end + 1).Trim();
                    }
            }
            catch (Exception ex) { Program.Log(ex); }
            return "";
        }

        delegate bool EachTop(IntPtr window, IntPtr state);
        [DllImport("user32.dll")] static extern bool EnumWindows(EachTop each, IntPtr state);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int how);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);

        static HashSet<IntPtr> TopWindows()
        {
            var set = new HashSet<IntPtr>();
            EnumWindows((h, p) => { if (Native.IsWindowVisible(h)) set.Add(h); return true; }, IntPtr.Zero);
            return set;
        }

        static string TitleOf(IntPtr h)
        {
            var text = new System.Text.StringBuilder(300);
            Win32.GetWindowText(h, text, text.Capacity);
            return text.ToString();
        }

        static string ExeNameOf(IntPtr h)
        {
            uint pid; Native.GetWindowThreadProcessId(h, out pid);
            return Path.GetFileNameWithoutExtension(DockForm.ProcessPath(pid) ?? "");
        }

        static bool EndsWithName(string title, string name)
        {
            return title.Equals(name, StringComparison.OrdinalIgnoreCase) || title.EndsWith("| " + name, StringComparison.OrdinalIgnoreCase) || title.EndsWith("- " + name, StringComparison.OrdinalIgnoreCase);
        }

        // An open window of this player, or Zero.
        static IntPtr WindowOf(Player player, IEnumerable<IntPtr> windows)
        {
            foreach (IntPtr h in windows)
            {
                string title = TitleOf(h);
                if (title.Length == 0) continue;
                if (player.Title.Length > 0 && EndsWithName(title, player.Title)) return h;
                if (player.Id.Length > 0)
                {
                    if (Pwa.SameApp(Pwa.AumidOfWindow(h), player.Id)) return h;
                    string exe = ExeNameOf(h); // a native app: its exe is part of its id ("...SpotifyMusic...!Spotify")
                    if (exe.Length >= 4 && !MediaSource.IsBrowser(exe) && player.Id.IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0) return h;
                }
                else
                {
                    uint pid; Native.GetWindowThreadProcessId(h, out pid);
                    if (string.Equals(DockForm.ProcessPath(pid), player.Exe, StringComparison.OrdinalIgnoreCase) && (player.Args.Length == 0 || ArgumentsOf(pid) == player.Args)) return h;
                }
            }
            return IntPtr.Zero;
        }

        // The program or app id of the last player, for the Settings list; null for browser pages and when none is known.
        public static string LastHeard()
        {
            try
            {
                string[] l = File.Exists(LastFile) ? File.ReadAllLines(LastFile) : new string[0];
                if (l.Length < 4) return null;
                string value = l[0].Length > 0 ? l[0] : l[2].Length == 0 ? l[1] : null;
                return value == null || MediaSource.IsBrowser(Path.GetFileName(value)) ? null : value;
            }
            catch (Exception ex) { Program.Log(ex); return null; }
        }

        static Player Chosen()
        {
            string id = SetCfg.Get(MusicAppKey), target, args;
            if (!string.IsNullOrEmpty(id))
            {
                // A shortcut (a web app on the desktop, say) or a program that Start doesn't list, else an app id.
                if (id.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && MusicApps.Shortcut(id, out target, out args))
                    return new Player { Exe = target, Args = args, Title = Path.GetFileNameWithoutExtension(id) };
                if (MediaSource.Installed(id)) return new Player { Id = id, Title = AppDirectory.NameFor(id) };
                if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(id)) return new Player { Exe = id, Title = MusicApps.NameOfExe(id) };
            }
            return Noted();
        }

        static Player Noted()
        {
            if (!File.Exists(LastFile)) return null;
            string[] l = File.ReadAllLines(LastFile);
            if (l.Length < 4) return null;
            var p = new Player { Id = l[0], Exe = l[1], Args = l[2], Title = l[3] };
            return (p.Id.Length > 0 ? MediaSource.Installed(p.Id) : File.Exists(p.Exe)) ? p : null;
        }

        // A click on the cover or title: the app that is playing comes to the front (the window showing the track first).
        public static void OpenPlaying()
        {
            string id = SourceId;
            MediaInfo m = Feed.Media;
            string track = m == null || string.IsNullOrEmpty(m.Title) ? null : m.Title;
            Sta(() =>
            {
                try
                {
                    IntPtr window = IntPtr.Zero;
                    Player player = string.IsNullOrEmpty(id) || track == null ? null : Identify(id, track, out window);
                    if (player == null && !string.IsNullOrEmpty(id) && !MediaSource.IsBrowser(id) && MediaSource.Installed(id)) player = new Player { Id = id };
                    if (player == null) player = Noted() ?? Chosen(); // a browser tab that is not in front: the player last noted
                    if (player == null) { Program.Log("MUSIC open: no player known"); return; }
                    if (window == IntPtr.Zero) window = WindowOf(player, TopWindows());
                    Program.Log("MUSIC open " + (player.Id.Length > 0 ? player.Id : Path.GetFileName(player.Exe)) + (window != IntPtr.Zero ? " (open window)" : ""));
                    if (window != IntPtr.Zero) WinUtil.Focus(window);
                    else if (player.Id.Length > 0) Process.Start(new ProcessStartInfo(ShellIcons.AppsFolderPrefix + player.Id) { UseShellExecute = true });
                    else Process.Start(new ProcessStartInfo(player.Exe, player.Args) { UseShellExecute = true });
                }
                catch (Exception ex) { Program.Log(ex); }
            });
        }

        static void StartMusic()
        {
            if (Interlocked.Exchange(ref starting, 1) == 1) return; // one launch at a time
            Sta(() =>
            {
                try { Start(); }
                catch (Exception ex) { Program.Log(ex); }
                finally { starting = 0; }
            });
        }

        static bool IsPlaying(object manager)
        {
            object s = Rt.Call(manager, "GetCurrentSession");
            return s != null && Rt.Get(Rt.Call(s, "GetPlaybackInfo"), "PlaybackStatus").ToString() == "Playing";
        }

        static void Start()
        {
            Type type = Rt.Winrt("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager");
            object mgr = Rt.CallStaticAsync(type, "RequestAsync");
            object s = Rt.Call(mgr, "GetCurrentSession");
            if (s != null) { Rt.Call(s, "TryTogglePlayPauseAsync"); return; } // one appeared since the last poll

            Player player = Chosen();
            if (player == null) { Program.Log("MUSIC no player known yet"); return; }

            IntPtr front = Native.GetForegroundWindow();
            HashSet<IntPtr> before = TopWindows();
            Process p = null;
            IntPtr open = WindowOf(player, before); // already open but silent: use it, never a second window
            if (open == IntPtr.Zero)
            {
                if (player.Id.Length > 0) Process.Start(new ProcessStartInfo(ShellIcons.AppsFolderPrefix + player.Id) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized });
                else p = Program.StartMinimized(player.Exe, player.Args);
            }
            Program.Log("MUSIC start " + (player.Id.Length > 0 ? player.Id : Path.GetFileName(player.Exe)) + (open != IntPtr.Zero ? " (open window)" : ""));

            var tucked = new HashSet<IntPtr>();
            if (open != IntPtr.Zero) tucked.Add(open);
            var clock = Stopwatch.StartNew();
            long asked = -2000, playingAt = -1, pressAt = open != IntPtr.Zero ? 0 : 6000;
            bool pressed = false;
            while (clock.ElapsedMilliseconds < 30000)
            {
                Thread.Sleep(100);
                // The new player's window goes straight to the taskbar.
                if (open == IntPtr.Zero)
                    foreach (IntPtr h in TopWindows())
                    {
                        if (before.Contains(h) || tucked.Contains(h)) continue;
                        uint pid; Native.GetWindowThreadProcessId(h, out pid);
                        if (!(p != null && pid == (uint)p.Id) && WindowOf(player, new[] { h }) == IntPtr.Zero) continue;
                        tucked.Add(h);
                        ShowWindowAsync(h, 7); // SW_SHOWMINNOACTIVE
                    }
                // The player takes the focus while it loads or is pressed; hand it back (a restored new window is the user's).
                IntPtr now = Native.GetForegroundWindow();
                if (tucked.Contains(now) && (now == open || NativeMethods.IsIconic(now)) && front != IntPtr.Zero && front != now) WinUtil.FocusUnder(front);
                s = Rt.Call(mgr, "GetCurrentSession");
                if (IsPlaying(mgr))
                {
                    if (playingAt < 0) { playingAt = clock.ElapsedMilliseconds; Program.Log("MUSIC playing after " + playingAt + " ms"); }
                    if (clock.ElapsedMilliseconds - playingAt >= 2000) return; // the window is watched a little longer
                    continue;
                }
                if (playingAt >= 0) return; // paused again by the user
                if (s != null && clock.ElapsedMilliseconds - asked >= 2000) { asked = clock.ElapsedMilliseconds; Rt.Call(s, "TryPlayAsync"); }
                if (s != null || pressed || clock.ElapsedMilliseconds < pressAt) continue;
                // No session to ask: the app opened without one, so press play in its window.
                IntPtr w = open != IntPtr.Zero ? open : WindowOf(player, tucked.Count > 0 ? (IEnumerable<IntPtr>)tucked : TopWindows());
                if (w == IntPtr.Zero) continue;
                pressed = true;
                tucked.Add(w);
                PostMessage(w, 0x319, w, (IntPtr)(46 << 16)); // WM_APPCOMMAND, APPCOMMAND_MEDIA_PLAY: native players
                Thread.Sleep(1500);
                if (!IsPlaying(mgr) && !PressPlay(w) && open != IntPtr.Zero) { Program.Log("MUSIC no play button in the open window"); WinUtil.Focus(open); return; }
            }
            if (playingAt < 0) Program.Log("MUSIC no playback after 30 s");
        }

        // Presses the page's first mix, else its first "Play <name>" or "Play" button. Works while minimised.
        static bool PressPlay(IntPtr window)
        {
            var buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            for (int attempt = 0; attempt < 10; attempt++, Thread.Sleep(800)) // the page builds its accessibility tree on first ask
                try
                {
                    AutomationElement named = null, plain = null;
                    foreach (AutomationElement b in AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, buttons))
                    {
                        string name = b.Current.Name;
                        if (name == "Play" && plain == null) plain = b;
                        if (!name.StartsWith("Play ")) continue;
                        if (name.IndexOf("mix", StringComparison.OrdinalIgnoreCase) >= 0) { named = b; break; }
                        if (named == null) named = b;
                    }
                    AutomationElement pick = named ?? plain;
                    if (pick == null) continue;
                    ((InvokePattern)pick.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    return true;
                }
                catch (Exception ex) { Program.Log(ex); }
            return false;
        }
    }
}
