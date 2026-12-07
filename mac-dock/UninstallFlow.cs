// The Uninstall conversation: confirm, run, report, then drop the app from Launchpad and the dock. Also the small
// elevated helper (--uninstall-cleanup) that removes protected leftovers after a UAC prompt, and the safe self-test.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    static class UninstallFlow
    {
        static readonly HashSet<string> busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        const string SettingsBtn = "Open Windows Settings", Cancel = "Cancel", Close = "Close";

        // Call on the dock's UI thread.
        public static void Start(string name, string target)
        {
            if (!busy.Add(target)) return;
            if (!icons.ContainsKey(target)) icons[target] = MissionControl.IconCopy(target); // Launchpad forgets it on removal
            string appId = target.StartsWith(ShellIcons.AppsFolderPrefix) ? target.Substring(ShellIcons.AppsFolderPrefix.Length) : target;
            Work(() => Uninstaller.Analyze(name, appId), (plan, error) =>
            {
                try
                {
                    icon = icons[target];
                    if (error != null) Ask("Couldn't look up \"" + name + "\"", error.Message, Close);
                    else Decide(plan, target);
                }
                finally { if (!running.Contains(target)) { busy.Remove(target); DropIcon(target); } }
            });
        }

        static readonly HashSet<string> running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Runs on a background STA thread, answers on the dock's UI thread.
        static void Work<T>(Func<T> job, Action<T, Exception> done)
        {
            var t = new Thread(() =>
            {
                T value = default(T); Exception error = null;
                try { value = job(); }
                catch (Exception ex) { Program.Log(ex); error = ex; }
                try { DockForm dock = DockForm.Instance; if (dock != null) dock.BeginInvoke(new Action(() => done(value, error))); }
                catch (Exception ex) { Program.Log(ex); }
            }) { IsBackground = true, Name = "Uninstall" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        static void Decide(Uninstaller.Plan p, string target)
        {
            if (Environment.GetEnvironmentVariable("MACDOCK_UNINSTALL_DRYRUN") == "1") { Ask(p.Name, "Dry run.\n" + Describe(p), Close); return; }
            Bitmap kept; icons.TryGetValue(target, out kept); icon = kept;
            string title = "Uninstall \"" + p.Name + "\"?", cannot = "\"" + p.Name + "\" can't be uninstalled";
            switch (p.Kind)
            {
                case Uninstaller.Kind.Protected:
                    if (Ask(cannot, p.Reason, SettingsBtn, Close) == SettingsBtn) OpenSettings();
                    return;
                case Uninstaller.Kind.NotFound:
                    if (Ask(cannot, p.Reason, SettingsBtn, Close) == SettingsBtn) OpenSettings();
                    return;
                case Uninstaller.Kind.Store:
                case Uninstaller.Kind.Command:
                case Uninstaller.Kind.Msi:
                case Uninstaller.Kind.MacDockSelf:
                {
                    string what = p.Kind == Uninstaller.Kind.Store ? "Windows will remove this Store app and its data for your account."
                        : "This uninstalls " + (p.Entry != null ? p.Entry.DisplayName + " (everything it installed)" : p.Name) + " by running:\n" +
                          (p.Kind == Uninstaller.Kind.Msi ? "Windows Installer, product " + p.ProductCode : p.Exe);
                    string pick = Ask(title, what, "Uninstall", SettingsBtn, Cancel);
                    if (pick == SettingsBtn) OpenSettings();
                    if (pick != "Uninstall") return;
                    if (p.Warning != null && Ask("Uninstall a system component?", p.Warning, "Uninstall Anyway", Cancel) != "Uninstall Anyway") return;
                    Execute(p, target, () => Uninstaller.Run(p), new List<string>());
                    return;
                }
                case Uninstaller.Kind.Portable:
                {
                    var buttons = new List<string>();
                    if (p.Folder != null) buttons.Add("Move App Folder to Bin");
                    if (p.Shortcuts.Count > 0) buttons.Add("Remove Shortcut Only");
                    buttons.Add(SettingsBtn); buttons.Add(Cancel);
                    string note = p.Folder != null ? "\n\nApp folder: " + p.Folder : "\n\nIts folder is shared with other files, so MacDock will not delete it. Delete the program file yourself if you no longer want it.";
                    string pick = Ask(title, p.Reason + note, buttons.ToArray());
                    if (pick == SettingsBtn) OpenSettings();
                    else if (pick == "Remove Shortcut Only") RemoveItems(p, target, p.Shortcuts, null, null);
                    else if (pick == "Move App Folder to Bin")
                    {
                        string size = FolderSize(p.Folder);
                        if (Ask("Move \"" + Path.GetFileName(p.Folder) + "\" to the Bin?", "Everything in this folder goes to the Recycle Bin.\n\n" + p.Folder + "\n" + size, "Move to Bin", Cancel) != "Move to Bin") return;
                        RemoveItems(p, target, p.Shortcuts, p.Folder, null);
                    }
                    return;
                }
                case Uninstaller.Kind.Shortcut:
                {
                    string pick = Ask("Remove the \"" + p.Name + "\" shortcut?", p.Reason + "\n\nIt goes to the Recycle Bin:\n" + string.Join("\n", p.Shortcuts), "Remove Shortcut", SettingsBtn, Cancel);
                    if (pick == SettingsBtn) OpenSettings();
                    else if (pick == "Remove Shortcut") RemoveItems(p, target, p.Shortcuts, null, null);
                    return;
                }
                case Uninstaller.Kind.Broken:
                {
                    var buttons = new List<string> { SettingsBtn };
                    if (p.Entry != null || p.Shortcuts.Count > 0) buttons.Add("Remove Leftover Entry");
                    buttons.Add(Cancel);
                    string pick = Ask(title, p.Reason + "\n\nTry Windows Settings > Installed apps first. If it fails there too, MacDock can remove the dead entry and shortcut (program files are not touched).", buttons.ToArray());
                    if (pick == SettingsBtn) OpenSettings();
                    if (pick != "Remove Leftover Entry") return;
                    string list = (p.Entry != null ? "Uninstall entry: " + p.Entry.DisplayName + "\n" : "") + string.Join("\n", p.Shortcuts);
                    if (p.Warning != null) list += "\n\n" + p.Warning;
                    if (Ask("Remove these leftovers?", list + "\n\nThe registry entry cannot be restored.", "Remove", Cancel) != "Remove") return;
                    RemoveItems(p, target, p.Shortcuts, null, p.Entry);
                    return;
                }
            }
        }

        // Runs the action off the UI thread, then reports and refreshes.
        static void Execute(Uninstaller.Plan p, string target, Func<Uninstaller.Result> action, List<string> removed)
        {
            busy.Add(target); running.Add(target);
            MissionControl.Dismiss(); // the uninstaller's own window must be visible
            Work(action, (r, error) =>
            {
                busy.Remove(target); running.Remove(target);
                if (r == null) r = new Uninstaller.Result { Message = error == null ? "Unknown error." : error.Message };
                Program.Log("UNINSTALL " + p.Name + " ok=" + r.Ok + ": " + r.Message);
                Bitmap kept; icons.TryGetValue(target, out kept); icon = kept;
                if (r.Ok)
                {
                    Forget(p, target, removed);
                    Ask("\"" + p.Name + "\" was removed", r.Message, "OK");
                    DropIcon(target);
                    return;
                }
                string pick = Ask("Couldn't remove \"" + p.Name + "\"", r.Message, "Retry", SettingsBtn, Close);
                if (pick != "Retry") DropIcon(target);
                if (pick == "Retry") Start(p.Name, target);
                else if (pick == SettingsBtn) OpenSettings();
            });
        }

        static void RemoveItems(Uninstaller.Plan p, string target, List<string> shortcuts, string folder, Uninstaller.Entry entry)
        {
            var links = shortcuts.ToList();
            var removed = links.ToList();
            if (folder != null) removed.Add(folder);
            Execute(p, target, () => Cleanup(p.Name, links, folder, entry), removed);
        }

        // Removes what can be removed as the user; the rest goes to one elevated helper (a single UAC prompt).
        static Uninstaller.Result Cleanup(string name, List<string> shortcuts, string folder, Uninstaller.Entry entry)
        {
            var done = new List<string>();
            var elevated = new List<string>();
            if (folder != null)
            {
                string refusal = Uninstaller.FolderRefusal(folder);
                if (refusal != null) return new Uninstaller.Result { Message = "The folder was not touched: " + refusal + "." };
                string live = Uninstaller.RunningFrom(folder);
                if (live != null) return new Uninstaller.Result { Message = "Close " + live + " first: it is still running from that folder." };
                if (NeedsAdmin(folder)) { elevated.Add("folder"); elevated.Add(folder); }
                else if (Uninstaller.Recycle(folder)) done.Add("Moved to the Recycle Bin: " + folder);
                else return new Uninstaller.Result { Message = "Windows could not move the whole folder (a file may be in use or protected): " + folder };
            }
            foreach (string s in shortcuts)
            {
                if (!File.Exists(s)) continue;
                if (!NeedsAdmin(s) && Uninstaller.Recycle(s)) { Uninstaller.PruneEmpty(s); done.Add("Removed shortcut: " + s); }
                else { elevated.Add("file"); elevated.Add(s); }
            }
            if (entry != null)
            {
                try { Uninstaller.DeleteEntry(entry); done.Add("Removed uninstall entry: " + entry.DisplayName); }
                catch (UnauthorizedAccessException) { AddEntry(elevated, entry); }
                catch (System.Security.SecurityException) { AddEntry(elevated, entry); }
            }
            if (elevated.Count > 0)
            {
                string error = RunElevated(elevated);
                for (int i = 0; i < elevated.Count; )
                {
                    bool key = elevated[i] == "key";
                    string what = key ? entry.DisplayName : elevated[i + 1];
                    bool gone = key ? !Uninstaller.EntryExists(entry) : !File.Exists(what) && !Directory.Exists(what);
                    if (gone) done.Add("Removed (as administrator): " + what);
                    else return new Uninstaller.Result { Message = (done.Count > 0 ? string.Join("\n", done) + "\n\n" : "") + "Still there: " + what + "\n" + (error ?? "Windows refused to remove it.") };
                    i += key ? 4 : 2;
                }
            }
            return new Uninstaller.Result { Ok = true, Message = done.Count > 0 ? string.Join("\n", done) : name + " has nothing left to remove." };
        }

        static void AddEntry(List<string> args, Uninstaller.Entry e) { args.Add("key"); args.Add(e.Hive.ToString()); args.Add(e.View.ToString()); args.Add(e.Key); }

        static bool NeedsAdmin(string path)
        {
            return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.CommonDesktopDirectory }.Any(f => Uninstaller.Under(path, Environment.GetFolderPath(f)))
                || Uninstaller.Under(path, Environment.GetEnvironmentVariable("ProgramW6432"));
        }

        // Starts this exe again through UAC. Returns an error text, or null.
        static string RunElevated(List<string> items)
        {
            try
            {
                string args = "--uninstall-cleanup " + string.Join(" ", items.Select(a => "\"" + a.TrimEnd('\\') + "\""));
                using (Process p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = true, Verb = "runas" }))
                {
                    if (!p.WaitForExit(120000)) return "The administrator step did not finish.";
                    return null;
                }
            }
            catch (System.ComponentModel.Win32Exception ex) { return ex.NativeErrorCode == 1223 ? "The administrator prompt was declined." : ex.Message; }
        }

        // The elevated side. It checks every item again: only shortcuts in Start Menu/desktop folders, app folders that pass
        // the safety rules, and uninstall entries that really cannot run.
        public static int Helper(string[] args)
        {
            int failed = 0;
            for (int i = 1; i < args.Length; )
            {
                try
                {
                    if (args[i] == "file" && i + 1 < args.Length)
                    {
                        string f = Path.GetFullPath(args[i + 1]); i += 2;
                        if (Uninstaller.IsShortcutFile(f) && Uninstaller.Recycle(f)) Uninstaller.PruneEmpty(f); else failed++;
                    }
                    else if (args[i] == "folder" && i + 1 < args.Length)
                    {
                        string d = Path.GetFullPath(args[i + 1]); i += 2;
                        if (Uninstaller.FolderRefusal(d) != null || Uninstaller.RunningFrom(d) != null || !Uninstaller.Recycle(d)) failed++;
                    }
                    else if (args[i] == "key" && i + 3 < args.Length)
                    {
                        var e = Uninstaller.FindEntry((RegistryHive)Enum.Parse(typeof(RegistryHive), args[i + 1]), (RegistryView)Enum.Parse(typeof(RegistryView), args[i + 2]), args[i + 3]);
                        i += 4;
                        if (e != null && Uninstaller.IsDead(e)) Uninstaller.DeleteEntry(e); else failed++;
                    }
                    else return 2;
                }
                catch (Exception ex) { Program.Log(ex); return 1; }
            }
            return failed == 0 ? 0 : 1;
        }

        static void Forget(Uninstaller.Plan p, string target, List<string> removed)
        {
            // A shortcut the uninstaller left pointing at nothing keeps the tile alive: clear the user's own ones.
            foreach (string s in p.Shortcuts)
                if (File.Exists(s) && !NeedsAdmin(s) && p.Target != null && !File.Exists(p.Target) && s.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                { if (Uninstaller.Recycle(s)) Uninstaller.PruneEmpty(s); }

            bool shortcutOnly = p.Kind == Uninstaller.Kind.Portable && p.Target != null && File.Exists(p.Target);
            DockForm dock = DockForm.Instance;
            if (dock != null)
                dock.RemovePinsWhere(t => string.Equals(t, target, StringComparison.OrdinalIgnoreCase)
                    || removed.Any(r => string.Equals(t, r, StringComparison.OrdinalIgnoreCase) || Uninstaller.Under(t, r))
                    || (!shortcutOnly && p.Target != null && !File.Exists(p.Target) && string.Equals(t, p.Target, StringComparison.OrdinalIgnoreCase)));
            LaunchpadFolders.Set(target, null);
            LaunchpadPins.Remove(target);
            AppDirectory.Forget(p.AppId);
            MissionControl.ForgetTile(target);
        }

        static void OpenSettings()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true }); }
            catch (Exception ex) { Program.Log(ex); }
        }

        static string FolderSize(string dir)
        {
            try
            {
                long bytes = 0; int count = 0;
                foreach (FileInfo f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    bytes += f.Length;
                    if (++count >= 20000) return "More than " + count + " files";
                }
                return count + " files, " + (bytes / 1048576.0).ToString("0.#") + " MB";
            }
            catch { return ""; }
        }

        // The app icons shown in the alerts, kept per flow until it ends.
        static readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static Bitmap icon; // the one for the alert being shown

        static void DropIcon(string target)
        {
            Bitmap b;
            if (!icons.TryGetValue(target, out b)) return;
            icons.Remove(target);
            if (icon == b) icon = null;
            if (b != null) b.Dispose();
        }

        // The sheet for a set of buttons: the first is the blue default, except a permanent removal, which is red and
        // never answers Return.
        static MacAlert Sheet(string title, string message, Bitmap picture, string[] buttons)
        {
            int red = Array.FindIndex(buttons, b => b == "Uninstall Anyway" || b == "Remove");
            return new MacAlert(title, message, picture, buttons, red == 0 ? -1 : 0, red);
        }

        // A macOS-style alert with named buttons. Returns the label pressed; Esc or closing it means the last button.
        static string Ask(string title, string message, params string[] buttons)
        {
            MissionControl.Dismiss();
            using (MacAlert f = Sheet(title, message, icon, buttons))
            {
                // An owner of its own: left to itself WinForms picks the active window, the closing Launchpad, which takes the dialog with it.
                var owner = new NativeWindow();
                owner.CreateHandle(new CreateParams());
                try { f.ShowDialog(owner); }
                finally { owner.DestroyHandle(); }
                Program.Log("UNINSTALL dialog '" + title + "' answered " + f.Answer);
                return f.Answer;
            }
        }

        // "--uninstall-alerts <folder>": draws every alert off screen to PNG files; nothing is shown or removed.
        public static int Alerts(string folder)
        {
            Directory.CreateDirectory(folder);
            Theme.Refresh();
            const string path = @"D:\Apps\Sample Tool";
            var cases = new[] {
                new[] { "uninstall", "Uninstall \"Sample Tool\"?", "This uninstalls Sample Tool 2.1 (everything it installed) by running:\n" + path + "\\unins000.exe", "Uninstall", SettingsBtn, Cancel },
                new[] { "warning", "Uninstall a system component?", "Sample Driver looks like a system component or driver. Other programs or Windows itself may stop working without it.", "Uninstall Anyway", Cancel },
                new[] { "portable", "Uninstall \"Sample Tool\"?", "Sample Tool has no uninstaller (a portable app). Program: " + path + "\\Sample.exe", "Move App Folder to Bin", "Remove Shortcut Only", SettingsBtn, Cancel },
                new[] { "folder", "Move \"Sample Tool\" to the Bin?", "Everything in this folder goes to the Recycle Bin.\n\n" + path + "\n12 files, 4.2 MB", "Move to Bin", Cancel },
                new[] { "shortcut", "Remove the \"Sample Help\" shortcut?", "Sample Help is only a web link (https://example.com/help). No program is installed for it.", "Remove Shortcut", SettingsBtn, Cancel },
                new[] { "leftovers", "Remove these leftovers?", "Uninstall entry: Sample Tool\n\nThe registry entry cannot be restored.", "Remove", Cancel },
                new[] { "failed", "Couldn't remove \"Sample Tool\"", "The uninstall was cancelled.", "Retry", SettingsBtn, Close },
                new[] { "done", "\"Sample Tool\" was removed", "Sample Tool was uninstalled.", "OK" } };
            Bitmap picture = Icon.ExtractAssociatedIcon(Application.ExecutablePath).ToBitmap();
            foreach (bool light in new[] { false, true })
            {
                Theme.Light = light;
                foreach (string[] c in cases)
                    using (MacAlert f = Sheet(c[1], c[2], picture, c.Skip(3).ToArray()))
                    using (Bitmap shot = f.Snapshot())
                    using (var page = new Bitmap(shot.Width + 40, shot.Height + 40))
                    {
                        using (Graphics g = Graphics.FromImage(page)) { g.Clear(light ? Color.FromArgb(120, 150, 190) : Color.FromArgb(40, 60, 90)); g.DrawImage(shot, 20, 20, shot.Width, shot.Height); }
                        page.Save(Path.Combine(folder, c[0] + (light ? "-light" : "-dark") + ".png"));
                    }
            }
            return 0;
        }

        // ---------- command line: read-only plan, and the self-test on throwaway apps only ----------

        static string Describe(Uninstaller.Plan p)
        {
            return "name=" + p.Name + "\nid=" + p.AppId + "\nkind=" + p.Kind + "\nentry=" + (p.Entry == null ? "" : p.Entry.DisplayName) +
                "\nrun=" + p.Exe + " " + p.Args + "\ntarget=" + p.Target + "\nfolder=" + p.Folder + "\nurl=" + p.Url +
                "\nshortcuts=" + string.Join(" ; ", p.Shortcuts) + "\npackages=" + string.Join(" ; ", p.Packages) + "\nreason=" + p.Reason + "\nwarning=" + p.Warning + "\n";
        }

        // "--uninstall-plan <out>": the plan for every app Windows lists. Reads only.
        public static int PlanAll(string outFile)
        {
            var text = new System.Text.StringBuilder();
            AppDirectory.Build();
            foreach (var app in AppDirectory.Apps.ToList())
            {
                try { text.AppendLine(Describe(Uninstaller.Analyze(app.Key, app.Value))); }
                catch (Exception ex) { text.AppendLine("name=" + app.Key + "\nERROR " + ex.Message + "\n"); }
            }
            File.WriteAllText(outFile, text.ToString());
            return 0;
        }

        // "--uninstall-selftest <out>": creates its own fake apps (HKCU entry, user shortcuts, a folder next to <out>) and removes them.
        public static int SelfTest(string outFile)
        {
            var log = new List<string>(); int bad = 0;
            Action<string, bool> check = (what, ok) => { log.Add((ok ? "PASS " : "FAIL ") + what); if (!ok) bad++; };
            const string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
            string id = "MacDockTestApp" + Process.GetCurrentProcess().Id;
            string dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outFile)), id);
            string menu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string lnk = Path.Combine(menu, id + ".lnk"), url = Path.Combine(menu, id + " Help.url");
            string exe = Path.Combine(dir, id + ".exe");
            try
            {
                string a, b;
                Uninstaller.ParseCommand("\"C:\\A B\\u.exe\" /S _?=C:\\A B", out a, out b); check("quoted path and args", a == "C:\\A B\\u.exe" && b == "/S _?=C:\\A B");
                Uninstaller.ParseCommand("MsiExec.exe /I{11111111-2222-3333-4444-555555555555}", out a, out b); check("bare msiexec", a.EndsWith("MsiExec.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(a));
                Uninstaller.ParseCommand(Environment.SystemDirectory + "\\reg.exe query HKCU", out a, out b); check("unquoted path", a.EndsWith("reg.exe") && b == "query HKCU");

                Directory.CreateDirectory(dir);
                File.Copy(Path.Combine(Environment.SystemDirectory, "reg.exe"), exe, true);
                Action link = () =>
                {
                    dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                    dynamic l = sh.CreateShortcut(lnk); l.TargetPath = exe; l.Save();
                };
                link();

                // 1. a registered app: quoted uninstall string that deletes its own entry
                using (var k = Registry.CurrentUser.CreateSubKey(root + id))
                {
                    k.SetValue("DisplayName", id + " version 1.0.2"); k.SetValue("InstallLocation", dir);
                    k.SetValue("UninstallString", "\"" + Environment.SystemDirectory + "\\reg.exe\" delete \"HKCU\\" + root + id + "\" /f");
                }
                var p = Uninstaller.Analyze(id, id);
                check("registered app found (" + p.Kind + ")", p.Kind == Uninstaller.Kind.Command && p.Entry != null && p.Shortcuts.Contains(lnk));
                var r = Uninstaller.Run(p);
                check("registered app uninstalled: " + r.Message, r.Ok && !Uninstaller.EntryExists(p.Entry));

                // 2. a broken entry
                using (var k = Registry.CurrentUser.CreateSubKey(root + id))
                {
                    k.SetValue("DisplayName", id); k.SetValue("UninstallString", "\"" + dir + "\\gone\\unins000.exe\"");
                }
                File.Delete(exe);
                p = Uninstaller.Analyze(id, id);
                check("broken entry detected (" + p.Kind + ")", p.Kind == Uninstaller.Kind.Broken && p.Entry != null);
                if (p.Entry != null)
                {
                    r = Cleanup(id, p.Shortcuts, null, p.Entry);
                    check("broken entry and shortcut removed: " + r.Message, r.Ok && !Uninstaller.EntryExists(p.Entry) && !File.Exists(lnk));
                }

                // 3. a portable app in its own folder
                File.Copy(Path.Combine(Environment.SystemDirectory, "reg.exe"), exe, true); link();
                p = Uninstaller.Analyze(id, id);
                check("portable app detected (" + p.Kind + ", " + p.Folder + ")", p.Kind == Uninstaller.Kind.Portable && p.Folder == dir);
                if (p.Folder != null)
                {
                    r = Cleanup(id, p.Shortcuts, p.Folder, null);
                    check("portable folder recycled: " + r.Message, r.Ok && !Directory.Exists(dir) && !File.Exists(lnk));
                }

                // 4. a web link shortcut
                File.WriteAllText(url, "[InternetShortcut]\r\nURL=https://example.com/help\r\n");
                p = Uninstaller.Analyze(id + " Help", "https://example.com/help");
                check("web link detected (" + p.Kind + ")", p.Kind == Uninstaller.Kind.Shortcut && p.Shortcuts.Contains(url));
                r = Cleanup(p.Name, p.Shortcuts, null, null);
                check("web link removed", r.Ok && !File.Exists(url));

                // 5. refusals
                foreach (var f in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments })
                    check("folder refused: " + f, Uninstaller.FolderRefusal(Environment.GetFolderPath(f)) != null);
                check("drive root refused", Uninstaller.FolderRefusal(Path.GetPathRoot(outFile)) != null);
                check("helper refuses a non-shortcut", Helper(new[] { "--uninstall-cleanup", "file", Environment.SystemDirectory + "\\drivers\\etc\\hosts" }) != 0);
                p = Uninstaller.Analyze("Notepad Test", "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\notepad.exe");
                check("Windows program protected (" + p.Kind + ")", p.Kind == Uninstaller.Kind.Protected);
            }
            catch (Exception ex) { check("exception " + ex, false); }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(root + id, false); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try { File.Delete(lnk); File.Delete(url); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            log.Add(bad == 0 ? "ALL PASS" : bad + " FAILED");
            File.WriteAllLines(outFile, log);
            return bad == 0 ? 0 : 1;
        }
    }
}
