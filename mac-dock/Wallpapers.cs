// MacDock's wallpapers: the photographs offered for download (WpStore.cs, listed with their photographers in
// photos\catalog.tsv), pictures saved by the online gallery (WpOnline.cs) and Aerial clips. Three modes: "Time of day"
// mixes four photographs by the sun (WpSun.cs, WpLayer.cs), "Follow system" takes the Windows light / dark theme,
// "Fixed" keeps one appearance.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class Wallpapers
    {
        public static readonly string[] Groups = { "Photo Stills" };

        sealed class Design { public string Name; public int Group; public WpStore.Photo Light, Dark; }

        // ---- photographs ----

        static string PhotoDir { get { return Path.Combine(AppPaths.ExeDir, "photos"); } }
        public static string OnlineDir { get { return WpPlace.Folder(WpPlace.Online); } }

        public static readonly string[] DayNames = { "Dawn", "Midday", "Late afternoon", "Night" };

        // Every still of the download list ("name-dark.jpg" is the night version of "name.jpg").
        static Design[] Load()
        {
            var all = new List<Design>();
            foreach (WpStore.Photo p in WpStore.All)
            {
                if (p.Group != "still") continue;
                bool dark = p.File.EndsWith("-dark.jpg", StringComparison.OrdinalIgnoreCase);
                int i = all.FindIndex(d => d.Name == p.Title);
                if (i < 0) { i = all.Count; all.Add(new Design { Name = p.Title }); }
                if (dark) all[i].Dark = p; else all[i].Light = p;
            }
            all.RemoveAll(d => d.Light == null);
            return all.ToArray();
        }

        static readonly Design[] Designs = Load();

        // Downloads were moved: point the desktop at the files' new places.
        public static void Relocated()
        {
            lock (gate)
            {
                if (!On || !Chose) return;
                why = "the download folder changed";
                layerState = null;
                WpLayer.Hide();
                Show(true);
            }
        }

        public static bool UsingOnline(string path) { return Mode != 0 && SetCfg.Get("wallpaper-design") == "online:" + Path.GetFileName(path); }

        static int FirstAvailable(Func<int, bool> excluded = null)
        {
            for (int i = 0; i < Count; i++) if (Available(i) && (excluded == null || !excluded(i))) return i;
            return -1;
        }

        // Something to show when nothing is chosen; false when no picture has been downloaded.
        static bool PickIfNone()
        {
            if (Chose) return true;
            int i = FirstAvailable();
            if (i >= 0) SetCfg.Set("wallpaper-design", Designs[i].Name, false);
            return i >= 0 || Mode == 0;
        }

        // Before the picture in use is deleted: another downloaded photograph, else the picture from before MacDock.
        public static bool SwitchAway(Func<int, bool> excluded)
        {
            lock (gate)
            {
                int next = FirstAvailable(excluded);
                if (next < 0) return Disable();
                SetCfg.Set("wallpaper-design", Designs[next].Name, false);
                SetCfg.Set("wallpaper-mode", ModeKeys[2], false);
                why = "the picture in use is being deleted";
                return Switch();
            }
        }

        public static int Count { get { return Designs.Length; } }
        public static string Name(int i) { return Designs[i].Name; }
        public static int GroupOf(int i) { return Designs[i].Group; }
        // The kind of scene ("Coast", "Aurora"...); the first fifty have none.
        public static string Category(int i) { string c = Designs[i].Light.Set; return string.IsNullOrEmpty(c) ? "Featured" : c; }

        public static bool Available(int i) { return WpStore.Has(Designs[i].Light); }

        // The photographs behind a design.
        public static List<WpStore.Photo> PhotosOf(int i)
        {
            var list = new List<WpStore.Photo>();
            if (Designs[i].Light != null) list.Add(Designs[i].Light);
            if (Designs[i].Dark != null) list.Add(Designs[i].Dark);
            return list;
        }

        // A place photographed at the four moments of DayNames.
        public sealed class DaySet
        {
            public string Name; public WpStore.Photo[] Photos = new WpStore.Photo[4];
            public bool Ready { get { return Array.TrueForAll(Photos, WpStore.Has); } }
        }

        static List<DaySet> daySets;
        public static List<DaySet> DaySets
        {
            get
            {
                if (daySets != null) return daySets;
                var sets = new List<DaySet>();
                foreach (WpStore.Photo p in WpStore.All)
                {
                    int moment = Array.IndexOf(new[] { "dawn", "noon", "afternoon", "night" }, p.Moment);
                    if (p.Group != "day" || moment < 0) continue;
                    DaySet set = sets.Find(x => x.Name == p.Set);
                    if (set == null) sets.Add(set = new DaySet { Name = p.Set });
                    set.Photos[moment] = p;
                }
                sets.RemoveAll(x => Array.IndexOf(x.Photos, null) >= 0);
                return daySets = sets;
            }
        }

        // The chosen set if all four of its photographs are there, else the first that is; -1: none.
        public static int DaySetIndex
        {
            get { int i = DaySets.FindIndex(x => x.Name == SetCfg.Get("wallpaper-dayset") && x.Ready); return i >= 0 ? i : DaySets.FindIndex(x => x.Ready); }
        }
        public static bool HasDay { get { return DaySetIndex >= 0; } }

        public static bool UseDaySet(int i)
        {
            lock (gate)
            {
                if (!DaySets[i].Ready) return false;
                SetCfg.Set("wallpaper-dayset", DaySets[i].Name, false);
                why = "you picked the time-of-day set " + DaySets[i].Name;
                SetCfg.Set("wallpaper-mode", ModeKeys[0], false);
                Remember();
                return Switch();
            }
        }

        // ---- settings ----

        public static bool On { get { return SetCfg.GetBool("wallpaper-mac", false); } }
        public static readonly string[] Looks = { "Dynamic", "Light", "Dark" };
        public static readonly string[] Modes = { "Time of day", "Follow system", "Fixed" };
        static readonly string[] ModeKeys = { "time", "system", "fixed" };

        public static int Look
        {
            get { int i = Array.FindIndex(Looks, l => string.Equals(l, SetCfg.Get("wallpaper-look"), StringComparison.OrdinalIgnoreCase)); return i < 0 ? 0 : i; }
        }

        // Before there were modes the appearance said it all: Dynamic followed the system, Light and Dark were fixed.
        public static int Mode
        {
            get { int i = Array.IndexOf(ModeKeys, SetCfg.Get("wallpaper-mode")); return i >= 0 ? i : (Look == 0 ? 1 : 2); }
        }

        public static bool PauseWanted { get { return SetCfg.GetBool("wallpaper-pause", true); } }
        public static string City { get { return SetCfg.Get("wallpaper-city") ?? ""; } }

        // -1: none chosen, or the chosen one is no longer part of MacDock.
        public static int Chosen
        {
            get { return Array.FindIndex(Designs, d => string.Equals(d.Name, SetCfg.Get("wallpaper-design"), StringComparison.OrdinalIgnoreCase)); }
        }

        // The downloaded picture in use, or null.
        static string Online
        {
            get
            {
                string s = SetCfg.Get("wallpaper-design");
                if (s == null || !s.StartsWith("online:")) return null;
                return WpPlace.Find(WpPlace.Online, Path.GetFileName(s.Substring(7)));
            }
        }

        // The clip the desktop plays, for the screensaver; null when it shows a picture.
        public static string VideoFile { get { return On && Mode != 0 ? Video : null; } }

        // The video clip file in use, or null.
        static string Video
        {
            get
            {
                string s = SetCfg.Get("wallpaper-design");
                if (s == null || !s.StartsWith("aerial:") || !Aerial.Wanted) return null;
                return WpPlace.Find(WpPlace.Clips, Path.GetFileName(s.Substring(7)));
            }
        }

        public static bool IsAerial { get { string s = SetCfg.Get("wallpaper-design"); return Mode != 0 && s != null && s.StartsWith("aerial:"); } }
        public static bool UsingFile(string path) { return Mode != 0 && SetCfg.Get("wallpaper-design") == "aerial:" + Path.GetFileName(path); }
        // A picture of the user's folder (auto change), or null.
        static string Own
        {
            get
            {
                string s = SetCfg.Get("wallpaper-design");
                if (s == null || !s.StartsWith("folder:")) return null;
                string path = s.Substring(7);
                return File.Exists(path) ? path : null;
            }
        }

        static bool Chose { get { int i = Chosen; return (i >= 0 && Available(i)) || Online != null || Own != null || Video != null; } }

        public static void AddNext(List<MenuEntry> menu, bool symbol = true)
        {
            if (!On || Mode == 0) return;
            MenuEntry next = MenuEntry.Item("Next Wallpaper", null, () => ThreadPool.QueueUserWorkItem(_ => { try { ChangeNow("Next Wallpaper menu"); } catch (Exception ex) { Program.Log(ex); } }));
            if (symbol) next.Icon = "photo"; // the logo menu has no symbols
            menu.Add(next);
        }

        // The next picture of the auto change pool, keeping the mode (so light / dark still follows).
        public static bool ChangeNow() { return ChangeNow("Change now button"); }

        static bool ChangeNow(string asked)
        {
            lock (gate)
            {
                if (Mode == 0) return false;
                string next = WpAuto.Next(SetCfg.Get("wallpaper-design"));
                if (next == null) return false;
                Remember();
                SetCfg.Set("wallpaper-design", next, false);
                why = asked;
                SetCfg.Set("wallpaper-mode", ModeKeys[Mode], false);
                WpAuto.Done();
                return Switch();
            }
        }

        static bool DarkNow { get { int mode = Mode; return mode == 2 ? Look == 2 : !Theme.Read(); } }

        static string Dir { get { return Path.Combine(AppPaths.ExeDir, "wallpapers"); } }

        static bool Under(string path, string dir) { return path.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase); }
        static bool Ours(string path) { return !string.IsNullOrEmpty(path) && (Under(path, Dir) || Under(path, PhotoDir) || Under(path, Path.Combine(AppPaths.ExeDir, "online-wallpapers")) || new[] { 0, 1, 2 }.Any(k => WpPlace.All(k).Exists(d => Under(path, d))) || (WpAuto.Folder.Length > 0 && Under(path, WpAuto.Folder.TrimEnd('\\')))); }

        // ---- apply / restore (call off the UI thread) ----

        static readonly object gate = new object();
        static string why = "startup"; // what asked for the picture being set; written to the log with every change

        static void Remember()
        {
            string cur = SetSys.GetWallpaper();
            if (Ours(cur)) return;
            SetCfg.Set("wallpaper-prev", cur.Length == 0 ? null : cur, true);
            SetCfg.Set("wallpaper-prev-style", SetSys.StyleIndex().ToString(), false);
        }

        // Turns the feature on (remembering the picture it replaces) and shows the chosen design. A picked picture stays:
        // the mode becomes "Fixed", in the appearance showing now. "Follow system" and "Time of day" are chosen apart.
        public static bool Enable(int design, int look)
        {
            lock (gate)
            {
                bool dark = Mode == 0 ? !Theme.Read() : DarkNow;
                Remember();
                SetCfg.Set("wallpaper-design", Designs[design].Name, false);
                SetCfg.Set("wallpaper-look", dark ? "dark" : "light", false);
                SetCfg.Set("wallpaper-mode", ModeKeys[2], false);
                why = "you picked " + Designs[design].Name;
                return Switch();
            }
        }

        // The master switch going on: whatever mode and picture were last in use.
        public static bool TurnOn()
        {
            lock (gate)
            {
                if (!PickIfNone()) return false;
                Remember();
                why = "wallpaper switch turned on";
                return Switch();
            }
        }

        public static bool SetMode(int mode)
        {
            lock (gate)
            {
                bool dark = !Theme.Read();
                if (mode == 2 && Mode != 2) SetCfg.Set("wallpaper-look", dark ? "dark" : "light", false); // fixing keeps what shows
                SetCfg.Set("wallpaper-mode", ModeKeys[mode], false);
                why = "mode set to " + Modes[mode];
                if (mode == 2 && Look == 0) SetCfg.Set("wallpaper-look", "light", false);
                if (!On) return true;
                if (!PickIfNone()) return false;
                return Switch();
            }
        }

        // A picture downloaded by the online gallery: shown as it is.
        public static bool UseOnline(string path)
        {
            lock (gate)
            {
                Remember();
                SetCfg.Set("wallpaper-design", "online:" + Path.GetFileName(path), false);
                why = "you picked an online gallery picture";
                SetCfg.Set("wallpaper-mode", ModeKeys[2], false);
                return Switch();
            }
        }

        // A downloaded aerial clip, muted and looping on the desktop; its first frame is the Windows picture under it.
        public static bool UseAerial(Aerial.Clip clip)
        {
            lock (gate)
            {
                Remember();
                SetCfg.Set("wallpaper-design", "aerial:" + clip.File, false);
                why = "you picked the aerial clip " + clip.Name;
                SetCfg.Set("wallpaper-mode", ModeKeys[2], false);
                if (!File.Exists(Aerial.Still(clip))) try { Aerial.FirstFrame(clip); } catch (Exception ex) { Program.Log(ex); }
                return Switch();
            }
        }

        static bool Switch()
        {
            previewing = false;
            bool ok = Show(true);
            if (ok) SetCfg.SetBool("wallpaper-mac", true);
            return ok;
        }

        // Turns the feature off. The desktop keeps the picture it shows.
        public static bool Disable()
        {
            lock (gate)
            {
                SetCfg.SetBool("wallpaper-mac", false);
                previewing = false;
                WpLayer.Hide();
                return true;
            }
        }

        // The user picked another picture: leave it alone from now on.
        public static void Release() { lock (gate) { SetCfg.SetBool("wallpaper-mac", false); previewing = false; WpLayer.Hide(); } }

        static System.Threading.Timer clock;
        static int started; // Sync runs on the UI thread, the timer and the SystemEvents thread: set up once, not once per caller

        // Startup, every Windows setting change and every minute: follow the theme or the sun. Cheap when nothing changed.
        public static void Sync()
        {
            if (System.Threading.Interlocked.Exchange(ref started, 1) == 0)
            {
                WpAuto.Watch();
                clock = new System.Threading.Timer(_ => Sync(), null, 60000, 60000);
                // A monitor plugged in, moved or switched to another rate.
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => ThreadPool.QueueUserWorkItem(x => { try { WpLayer.LogRates(); } catch (Exception ex) { Program.Log(ex); } });
                ThreadPool.QueueUserWorkItem(x => { try { WpLayer.LogRates(); } catch (Exception ex) { Program.Log(ex); } });
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    lock (gate)
                    {
                        if (!On || (Mode != 0 && !Chose)) return;
                        string cur = SetSys.GetWallpaper();
                        if (cur.Length > 0 && !Ours(cur)) { Program.Log("Wallpaper changed outside MacDock (" + cur + "): MacDock leaves it, settings unchanged"); WpLayer.Hide(); return; }
                        if (Mode != 0 && WpAuto.Due()) { if (ChangeNow("Auto change timer (" + WpAuto.Intervals[WpAuto.Interval] + ")")) return; WpAuto.Done(); }
                        why = Mode == 0 ? "time of day" : Mode == 1 ? "Windows light / dark theme (same picture)" : "putting your picked picture back";
                        Show(false);
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
            });
        }

        // ---- time of day ----

        static bool previewing;
        static int previewWanted = -1; // seconds into today; -1: no preview job queued
        static System.Threading.Timer previewEnd;
        static string layerState;

        static bool Paused
        {
            get { return PauseWanted && (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline || Fullscreen.Active); }
        }

        // The desktop shows the picture of that hour of today for a few seconds.
        public static void Preview(double hour)
        {
            if (Interlocked.Exchange(ref previewWanted, (int)(hour * 3600)) >= 0) return; // the queued job takes the newer hour
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    lock (gate)
                    {
                        double hour2 = Interlocked.Exchange(ref previewWanted, -1) / 3600.0;
                        if (!On || Mode != 0 || !HasDay) return;
                        previewing = true;
                        Day(DateTime.Today.AddHours(hour2).ToUniversalTime(), 120, true, false);
                        if (previewEnd == null) previewEnd = new System.Threading.Timer(x => EndPreview(), null, Timeout.Infinite, Timeout.Infinite);
                        previewEnd.Change(5000, Timeout.Infinite);
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
            });
        }

        static void EndPreview()
        {
            try { lock (gate) { if (!previewing) return; previewing = false; if (On && Mode == 0) { why = "preview ended"; Show(true); } } }
            catch (Exception ex) { Program.Log(ex); }
        }

        // The graphics card shows the mix; the Windows picture underneath (lock-free fallback for Task View, for a quit
        // dock and for a PC that can't do the mix) is the nearer of the two photographs.
        static bool Day(DateTime utc, int fadeMs, bool keepAll, bool fill)
        {
            WpSun.Blend b = WpSun.At(utc, WpSun.Current(City));
            DaySet set = DaySets[DaySetIndex];
            string from = WpStore.PathOf(set.Photos[b.From]), to = WpStore.PathOf(set.Photos[b.To]);
            string state = set.Name + " " + b.From + ">" + b.To + " " + b.Mix.ToString("0.000");
            bool changed = fill || state != layerState;
            if (changed)
            {
                layerState = state;
                WpLayer.Show(from, to, b.Mix, fadeMs, keepAll);
                if (!keepAll) Program.Log("Wallpaper time of day " + set.Name + " " + DayNames[b.From] + " to " + DayNames[b.To] + " " + (int)(b.Mix * 100) + "%");
            }
            string near = b.Mix < 0.5f ? from : to;
            if (keepAll && !WpLayer.Broken) return true; // scrubbing: leave the Windows picture alone
            if (fill) SetSys.WriteStyle(0);
            if (!fill && string.Equals(near, SetSys.GetWallpaper(), StringComparison.OrdinalIgnoreCase)) return true;
            Program.Log("Wallpaper " + Path.GetFileName(near) + " set [" + why + "]");
            return SetSys.SetWallpaper(near);
        }

        const int Width = 3840, Height = 2160;

        static int applying;

        static bool Show(bool fill)
        {
            if (Mode == 0)
            {
                if (!HasDay) return false;
                if (previewing || (!fill && layerState != null && Paused)) return true;
                return Day(DateTime.UtcNow, fill ? 900 : 4000, false, fill);
            }
            layerState = null;
            if (!fill && Interlocked.CompareExchange(ref applying, 0, 0) > 0) return true; // a picked picture is still being handed to Windows; keep the layer up
            string video = Video;
            if (video != null)
            {
                if (WpLayer.Broken) return false;
                WpLayer.ShowVideo(Aerial.Playable(video));
                if (fill) Program.Log("Wallpaper video " + Path.GetFileName(video) + " [" + why + "]");
                string still = Path.ChangeExtension(video, ".jpg");
                if (!File.Exists(still) || (!fill && string.Equals(still, SetSys.GetWallpaper(), StringComparison.OrdinalIgnoreCase))) return true;
                if (fill) SetSys.WriteStyle(0);
                return SetSys.SetWallpaper(still);
            }
            bool quick = fill && !WpLayer.Broken; // a picked picture shows at once on the graphics layer; Windows' own (slow) change follows underneath
            if (!quick) WpLayer.Hide();
            string path = Online ?? Own;
            int i = Chosen;
            if (path == null)
            {
                if (i < 0) return false;
                bool dark = DarkNow;
                Design d = Designs[i];
                if (!Available(i)) return false; // not downloaded (any more)
                path = WpStore.PathOf(dark && d.Dark != null && WpStore.Has(d.Dark) ? d.Dark : d.Light);
            }
            if (!fill && string.Equals(path, SetSys.GetWallpaper(), StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return true;
            if (!File.Exists(path)) return false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (quick) WpLayer.Show(path, path, 1f, 100, false);
            if (fill) SetSys.WriteStyle(0); // Fill
            long layerMs = sw.ElapsedMilliseconds;
            if (quick)
            {
                // Windows takes seconds over this call (it tells every window); the picture is already showing, so don't wait for it.
                string reason = why;
                Interlocked.Increment(ref applying);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        var t = System.Diagnostics.Stopwatch.StartNew();
                        bool done = SetSys.SetWallpaper(path);
                        Program.Log("Wallpaper " + Path.GetFileName(path) + (done ? " set" : " refused") + " [" + reason + "] layer post " + layerMs + " ms, Windows apply " + t.ElapsedMilliseconds + " ms (in background)");
                    }
                    catch (Exception ex) { Program.Log(ex); }
                    finally { Interlocked.Decrement(ref applying); }
                });
                return true;
            }
            bool ok = SetSys.SetWallpaper(path);
            Program.Log("Wallpaper " + Path.GetFileName(path) + (ok ? " set" : " refused") + " [" + why + "] layer post " + layerMs + " ms, Windows apply " + (sw.ElapsedMilliseconds - layerMs) + " ms");
            return ok;
        }

        static void Delete(string file) { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    }
}
