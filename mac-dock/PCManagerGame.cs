// PC Manager's Game Booster page. Boost = Windows' "Best performance" power mode plus freeing idle memory, and the old
// power mode comes back when it is stopped. Nothing is killed: other apps are only asked to quit, after an alert.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    static class PcGame
    {
        static readonly Guid Best = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");
        [DllImport("powrprof.dll")] static extern uint PowerGetActualOverlayScheme(out Guid scheme);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveOverlayScheme(Guid scheme);

        static string StateFile { get { return Path.Combine(AppPaths.DataDir, "pcmanager-gameboost.txt"); } } // the power mode to go back to
        static string ListFile { get { return Path.Combine(AppPaths.DataDir, "pcmanager-games.txt"); } }

        public static bool On { get { return File.Exists(StateFile); } }

        // "Quiet MacDock" and "Do Not Disturb" while boosting: both off until switched on in Settings
        static string DndMark { get { return Path.Combine(AppPaths.DataDir, "pcmanager-gamednd.txt"); } } // we turned it on
        public static volatile bool Quiet;

        public static void Apply()
        {
            Quiet = On && SetCfg.GetBool("pcmanager-game-quiet", false);
            Motion.Refresh();
        }

        static void Focus(bool boosting)
        {
            if (boosting)
            {
                if (!SetCfg.GetBool("pcmanager-game-dnd", false) || DoNotDisturb.IsOn()) return;
                File.WriteAllText(DndMark, "1"); DoNotDisturb.Set(true);
            }
            else if (File.Exists(DndMark)) { if (DoNotDisturb.IsOn()) DoNotDisturb.Set(false); File.Delete(DndMark); }
        }

        // Returns what happened, in words.
        public static string Start()
        {
            string power = "power mode left as it was";
            Guid before = Guid.Empty;
            try
            {
                if (On) Guid.TryParse(File.ReadAllText(StateFile), out before);
                else if (PowerGetActualOverlayScheme(out before) != 0) before = Guid.Empty;
                File.WriteAllText(StateFile, before.ToString());
                if (PowerSetActiveOverlayScheme(Best) == 0) power = "Best performance power mode";
            }
            catch (EntryPointNotFoundException) { File.WriteAllText(StateFile, before.ToString()); }
            Focus(true); Apply();
            return "Game Boost is on: " + power + ", " + StorageInfo.Size(PcData.FreeMemory()) + " of memory freed.";
        }

        public static void Stop()
        {
            if (!On) return;
            Guid before;
            try { if (Guid.TryParse(File.ReadAllText(StateFile), out before)) PowerSetActiveOverlayScheme(before); }
            catch (EntryPointNotFoundException) { }
            File.Delete(StateFile);
            Focus(false); Apply();
        }

        public static List<string> Games()
        {
            return File.Exists(ListFile) ? File.ReadAllLines(ListFile).Where(l => l.Trim().Length > 0).ToList() : new List<string>();
        }

        public static void Save(List<string> games) { SettingsStore.WriteLines(ListFile, games); }

        // ---------- the running game ----------
        public static bool Auto { get { return SetCfg.Get("pcmanager-game") == "1"; } }
        public static void SetAuto(bool on) { SetCfg.Set("pcmanager-game", on ? "1" : null, false); Watch(); }

        // the name of the game being boosted, or null
        public static volatile string Playing;
        static int id; static bool ours, raised; static ProcessPriorityClass before; static DateTime since;
        static System.Windows.Forms.Timer timer;

        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int process);

        // Call on the UI thread. The timer only runs while automatic boost is on or a game is being followed.
        public static void Watch()
        {
            Apply();
            if (timer == null)
            {
                timer = new System.Windows.Forms.Timer { Interval = 5000 };
                timer.Tick += (s, e) => { try { Look(); } catch (Exception ex) { Program.Log(ex); } };
            }
            timer.Enabled = Auto || Playing != null;
        }

        static void Look()
        {
            if (Playing != null)
            {
                if (Alive(id, Playing)) return;
                // a launcher that hands over and closes at once is not the game ending
                bool ended = (DateTime.UtcNow - since).TotalSeconds > 60;
                Playing = null;
                if (ended && ours) Stop();
                Watch();
                return;
            }
            if (!Auto || !PCManagerApp.Enabled) return;
            Process found = Find();
            if (found == null) return;
            using (found) { bool mine = !On; Follow(found); ours = mine; }
            ThreadPool.QueueUserWorkItem(_ => { try { Program.Log("PC Manager " + Start()); } catch (Exception ex) { Program.Log(ex); } });
        }

        static bool Alive(int pid, string name)
        {
            try { using (Process p = Process.GetProcessById(pid)) return p.ProcessName == name; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        // A listed game that is running, or whatever holds a Direct3D full screen.
        static Process Find()
        {
            foreach (string path in Games().Where(g => g.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            {
                Process[] all = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
                foreach (Process extra in all.Skip(1)) extra.Dispose();
                if (all.Length > 0) return all[0];
            }
            int state, pid;
            if (SHQueryUserNotificationState(out state) != 0 || state != 3) return null;
            GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            using (Process me = Process.GetCurrentProcess()) if (pid == 0 || pid == me.Id) return null;
            try { return Process.GetProcessById(pid); }
            catch (ArgumentException) { return null; }
        }

        // One notch above normal, never higher; the old priority is put back.
        static void Follow(Process game)
        {
            id = game.Id; since = DateTime.UtcNow; raised = false;
            Playing = game.ProcessName;
            try { before = game.PriorityClass; if (before == ProcessPriorityClass.Normal) { game.PriorityClass = ProcessPriorityClass.AboveNormal; raised = true; } }
            catch (System.ComponentModel.Win32Exception) { } // some games don't allow it
            catch (InvalidOperationException) { }
        }

        static void Restore()
        {
            if (!raised) return;
            raised = false;
            try { using (Process p = Process.GetProcessById(id)) p.PriorityClass = before; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        // The Stop button: put back what was changed.
        public static void End() { Restore(); Stop(); Playing = null; ours = false; Watch(); }

        // Start a listed game and follow it. Call on the UI thread, after Start().
        public static void Launch(string path, bool mine)
        {
            using (Process game = Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path), UseShellExecute = true }))
                if (game != null) { Follow(game); ours = mine; }
            Watch();
        }

        // ---------- graphics preference, per game, for this user only ----------
        const string GpuKey = @"Software\Microsoft\DirectX\UserGpuPreferences", Fast = "GpuPreference=2;";

        public static string Gpu(string path)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(GpuKey)) return k == null ? null : k.GetValue(path) as string;
        }

        // only ever adds our own value, or removes it again
        public static void SetGpu(string path, bool fast)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(GpuKey))
            {
                string now = k.GetValue(path) as string;
                if (fast && now == null) k.SetValue(path, Fast);
                else if (!fast && now == Fast) k.DeleteValue(path);
            }
        }

        public static bool GameModeOn()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar"))
            {
                object v = k == null ? null : k.GetValue("AutoGameModeEnabled");
                return !(v is int) || (int)v != 0;
            }
        }

        public sealed class Heavy { public int Id; public string Name; public long Bytes; }

        // The five biggest apps with a window, other than MacDock and Windows' own shell.
        public static List<Heavy> HeavyApps()
        {
            var list = new List<Heavy>();
            using (Process me = Process.GetCurrentProcess())
                foreach (Process p in Process.GetProcesses())
                    using (p)
                        try
                        {
                            if (p.Id == me.Id || p.SessionId != me.SessionId || p.MainWindowHandle == IntPtr.Zero) continue;
                            if (new[] { "MacDock", "explorer", "dwm", "ApplicationFrameHost", "TextInputHost", "SystemSettings" }.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase)) continue;
                            list.Add(new Heavy { Id = p.Id, Name = p.ProcessName, Bytes = p.WorkingSet64 });
                        }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
            return list.OrderByDescending(h => h.Bytes).Take(5).ToList();
        }
    }

    sealed partial class PCManagerApp
    {
        List<PcGame.Heavy> heavy;

        void AddGamePage(List<Item> l)
        {
            bool on = PcGame.On;
            int load; long free, total;
            PcData.Memory(out load, out free, out total);
            string playing = PcGame.Playing;
            l.Add(new Item { Title = "Game Boost", Sub = playing != null ? "Playing " + playing + "  ·  memory " + load + "% used" : on ? "On. Stop to go back to your usual power mode" : "Best performance power mode and more free memory  ·  " + Size_(free) + " free now", Button = on ? "Stop" : "Start", Run = () => GameBoost(!PcGame.On) });
            l.Add(new Item { Title = "Boost games automatically", Sub = "When a listed or full-screen game runs, until it closes", Switch = PcGame.Auto, Flip = FlipGameAuto });
            l.Add(new Item { Title = "Windows Game Mode", Sub = "Holds back updates and background work while you play", Value = PcGame.GameModeOn() ? "On" : "Off", Button = "Open", Run = () => Settings_("ms-settings:gaming-gamemode") });
            l.Add(new Item { Title = "Graphics settings", Sub = "Choose the faster graphics chip for each game", Button = "Open", Run = () => Settings_("ms-settings:display-advancedgraphics") });
            l.Add(Head("My games"));
            foreach (string each in PcGame.Games())
            {
                string path = each;
                l.Add(new Item { Key = "g" + path, Title = Path.GetFileNameWithoutExtension(path), Sub = path, Button = "Play", Run = () => PlayGame(path), Second = "Remove", Run2 = () => { PcGame.Save(PcGame.Games().Where(g => g != path).ToList()); Invalidate(); } });
                if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                string gpu = PcGame.Gpu(path);
                if (gpu != null && gpu != "GpuPreference=2;") l.Add(new Item { Key = "p" + path, Title = "Graphics preference", Sub = "Already set in Windows. Left as it is", Button = "Open", Run = () => Settings_("ms-settings:display-advancedgraphics") });
                else l.Add(new Item { Key = "p" + path, Title = "Use the high-performance GPU", Sub = "A Windows setting for this game only", Switch = gpu != null, Flip = () => FlipGpu(path) });
            }
            l.Add(new Item { Title = "Add a game", Sub = "Pick its .exe or shortcut. Play boosts first, then starts it", Button = "Add…", Run = AddGame });
            if (heavy != null && heavy.Count > 0)
            {
                l.Add(Head("Using the most memory"));
                foreach (PcGame.Heavy each in heavy)
                {
                    PcGame.Heavy h = each;
                    l.Add(new Item { Key = "h" + h.Id, Title = h.Name, Value = Size_(h.Bytes), Button = "Quit", Run = () => QuitApp(h) });
                }
            }
        }

        void GameBoost(bool start)
        {
            if (Busy) return;
            if (!start) { PcGame.End(); status = "Game Boost is off."; Invalidate(); return; }
            if (!Sure("Start Game Boost?", "Switches Windows to the Best performance power mode and frees idle memory. Stop puts the power mode back. No apps are closed.", "Start")) return;
            string said = null;
            Start("Boosting for games…", total => "Freed " + Size_(total), new[] { new Step { Name = "Power mode and memory", Work = s => { said = PcGame.Start(); return 0; } } }, () => { status = said; Invalidate(); });
        }

        void PlayGame(string path)
        {
            if (Busy) return;
            if (!File.Exists(path)) { status = "That game is no longer there."; Invalidate(); return; }
            bool mine = !PcGame.On;
            if (mine && !Sure("Boost and play?", "Switches to the Best performance power mode, frees idle memory and starts the game. The power mode goes back when it closes.", "Play")) return;
            string said = null;
            Work("Starting…", () => said = PcGame.Start(), () =>
            {
                try { PcGame.Launch(path, mine); status = said; }
                catch (System.ComponentModel.Win32Exception ex) { status = ex.Message; if (mine) PcGame.End(); }
                Invalidate();
            });
        }

        void FlipGameAuto()
        {
            if (!PcGame.Auto && !Sure("Boost games automatically?", "Whenever a listed or full-screen game runs, MacDock switches to Best performance, frees idle memory and raises the game's priority one step, without asking again. It all goes back when the game closes.", "Turn On")) return;
            PcGame.SetAuto(!PcGame.Auto);
            Invalidate();
        }

        void FlipGpu(string path)
        {
            bool fast = PcGame.Gpu(path) == null;
            if (fast && !Sure("Use the high-performance GPU?", "Changes the Windows graphics preference for this game. Turn it off here to undo it.", "Use")) return;
            PcGame.SetGpu(path, fast);
            Invalidate();
        }


        void QuitApp(PcGame.Heavy h)
        {
            if (!Sure("Quit " + h.Name + "?", "It is asked to close, as if you closed its window. Save your work first.", "Quit")) return;
            try
            {
                using (Process p = Process.GetProcessById(h.Id))
                    if (p.ProcessName == h.Name) p.CloseMainWindow();
                heavy.Remove(h);
                status = "Asked " + h.Name + " to quit.";
            }
            catch (ArgumentException) { heavy.Remove(h); } // already closed
            catch (InvalidOperationException) { heavy.Remove(h); }
            Invalidate();
        }

        void AddGame()
        {
            using (var pick = new MacOpenDialog { Title = "Add a game", Filter = "Games and shortcuts|*.exe;*.lnk;*.url", DereferenceLinks = false })
            {
                if (pick.ShowDialog(this) != DialogResult.OK) return;
                List<string> games = PcGame.Games();
                if (!games.Contains(pick.FileName, StringComparer.OrdinalIgnoreCase)) games.Add(pick.FileName);
                PcGame.Save(games);
                Invalidate();
            }
        }
    }
}
