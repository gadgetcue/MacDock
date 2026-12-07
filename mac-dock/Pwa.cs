// Chromium web apps ("Install as app" in Brave, Edge or Chrome). Each one is its own app in Windows: it has an AppUserModelID
// like "Brave._crx_<id>" (its Start-menu / AppsFolder entry) and its windows carry that same id, so a running web app can be
// told apart from the browser and from other web apps even though they all run in brave.exe or msedge.exe.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDock
{
    static class Pwa
    {
        internal const string AppsFolder = @"shell:AppsFolder\";

        // True for the AppsFolder id of a Chromium web app.
        public static bool IsWebAppId(string id)
        {
            if (id == null) return false;
            if (id.IndexOf("._crx_", StringComparison.OrdinalIgnoreCase) > 0) return true;
            // Chromium --app=URL windows and other web-app flavours: "<Browser>._<app name>" (e.g. "Chrome._https_www.youtube.com")
            // Also "<Browser>.<host>_<path>" (e.g. "Brave.www.youtube.com_/"): the browser's own window id is just "<Browser>".
            if (id.IndexOfAny(new[] { '!', '\\' }) >= 0) return false;
            int dot = id.IndexOf('.');
            if (dot <= 0 || dot >= id.Length - 1) return false;
            if (id.StartsWith("Microsoft.Edge.", StringComparison.OrdinalIgnoreCase)) return true;
            string b = id.Substring(0, dot);
            return b.StartsWith("Brave", StringComparison.OrdinalIgnoreCase) || b.StartsWith("Chrome", StringComparison.OrdinalIgnoreCase)
                || b.StartsWith("MSEdge", StringComparison.OrdinalIgnoreCase) || b.StartsWith("Chromium", StringComparison.OrdinalIgnoreCase) || b.Equals("Safari", StringComparison.OrdinalIgnoreCase)
                || b.StartsWith("Vivaldi", StringComparison.OrdinalIgnoreCase) || b.StartsWith("Opera", StringComparison.OrdinalIgnoreCase);
        }

        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);

        // The icon the window itself carries (Chromium sets the web app's icon on its window), as a bitmap, or null.
        public static Bitmap WindowIcon(IntPtr hwnd)
        {
            try
            {
                IntPtr h = IntPtr.Zero;
                foreach (IntPtr which in new[] { (IntPtr)1, (IntPtr)2 }) // ICON_BIG, ICON_SMALL
                {
                    SendMessageTimeout(hwnd, 0x7F, which, IntPtr.Zero, 2, 200, out h); // WM_GETICON
                    if (h != IntPtr.Zero) break;
                }
                if (h == IntPtr.Zero) h = GetClassLongPtr(hwnd, -14); // GCL_HICON
                if (h == IntPtr.Zero) return null;
                using (Icon ico = Icon.FromHandle(h)) using (Bitmap b = ico.ToBitmap()) return new Bitmap(b);
            }
            catch { return null; }
        }

        public static string TargetFor(string aumid) { return AppsFolder + aumid; }

        // The same web app: equal ids, or one is the other plus a ".<profile>" style suffix.
        public static bool SameApp(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            return a.StartsWith(b + ".", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + ".", StringComparison.OrdinalIgnoreCase);
        }

        // The id inside "shell:AppsFolder\<id>", or null for any other target.
        public static string IdOfTarget(string target)
        {
            if (target == null || !target.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase)) return null;
            return target.Substring(AppsFolder.Length);
        }

        // ---------- the AppUserModelID a window carries ----------

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid fmtid; public uint pid; }

        [StructLayout(LayoutKind.Sequential)]
        struct PropVariant { public ushort vt, r1, r2, r3; public IntPtr p1, p2; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll")]
        static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore store);
        [DllImport("propsys.dll")]
        static extern int PropVariantToStringAlloc(ref PropVariant pv, out IntPtr str);
        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pv);

        static readonly Guid IPropertyStoreId = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        static PropertyKey AppUserModelId = new PropertyKey { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };

        public static string AumidOfWindow(IntPtr hwnd)
        {
            try
            {
                Guid iid = IPropertyStoreId;
                IPropertyStore store;
                if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store == null) return null;
                try
                {
                    PropVariant pv;
                    if (store.GetValue(ref AppUserModelId, out pv) != 0) return null;
                    try
                    {
                        IntPtr ptr;
                        if (pv.vt == 0 || PropVariantToStringAlloc(ref pv, out ptr) != 0) return null;
                        string s = Marshal.PtrToStringUni(ptr);
                        Marshal.FreeCoTaskMem(ptr);
                        return string.IsNullOrEmpty(s) ? null : s;
                    }
                    finally { PropVariantClear(ref pv); }
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            catch { return null; }
        }

        // ---------- finding and raising a running web app ----------

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int GetClassName(IntPtr hwnd, StringBuilder text, int count);
        static int GetWindowTextLength(IntPtr hwnd) { return NativeMethods.GetWindowTextLength(hwnd); } // no message: safe with frozen apps

        // The visible window of the app with this AppUserModelID, or Zero. By default only Brave / Edge / Chrome windows are
        // looked at (the web apps); anyWindow also checks every other titled top-level window (Store apps and so on).
        public static IntPtr FindWindow(string aumid, bool anyWindow = false)
        {
            IntPtr found = IntPtr.Zero;
            var cls = new StringBuilder(64);
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return true;
                cls.Clear();
                GetClassName(h, cls, cls.Capacity);
                if (!anyWindow && cls.ToString() != "Chrome_WidgetWin_1") return true; // Brave, Edge and Chrome windows
                if (!SameApp(AumidOfWindow(h), aumid)) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        // Starts an AppsFolder target. A web app that is already open is brought forward (restored if minimized) instead
        // of starting it again, which would open a second window.
        public static bool Launch(string target)
        {
            string id = IdOfTarget(target);
            if (id != null && id.StartsWith("macdock:")) return MacWindow.Open(id);
            if (IsWebAppId(id))
            {
                IntPtr w = FindWindow(id);
                if (w != IntPtr.Zero) { WinUtil.Focus(w); return true; }
            }
            Start(target);
            return true;
        }

        // Starts the target even when it is already running; the app decides whether that makes a new window.
        public static void Start(string target)
        {
            // ShellExecute can block the calling thread for a second or more (folder handlers, shell extensions), so it never runs on the UI thread.
            var th = new System.Threading.Thread(() => { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }) { IsBackground = true };
            th.SetApartmentState(System.Threading.ApartmentState.STA);
            th.Start();
        }

        // ---------- opening what a notification points at ----------

        [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IApplicationActivationManager
        {
            [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options, out uint processId);
            [PreserveSig] int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);
            [PreserveSig] int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, out uint processId);
        }

        [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
        class ApplicationActivationManager { }

        // Starts (or activates) the app with this id and hands it the same argument string Windows would pass when its toast is clicked.
        public static bool ActivateWithArguments(string aumid, string arguments)
        {
            try
            {
                var manager = (IApplicationActivationManager)new ApplicationActivationManager();
                uint pid;
                int hr = manager.ActivateApplication(aumid, arguments, 0, out pid);
                return hr >= 0;
            }
            catch { return false; }
        }

        static readonly string[] BlockedSchemes = { "file", "javascript", "vbscript", "data", "ms-msdt", "search-ms", "search", "ms-officecmd", "ms-appinstaller", "ms-cxh", "ms-cxh-full", "shell", "cmd" };

        // A link a notification may open: http(s), or a protocol some installed app has registered. Never file or command-style schemes.
        public static bool IsSafeLink(string link, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(link) || link.Length > 2048 || !Uri.TryCreate(link, UriKind.Absolute, out uri)) return false;
            string scheme = uri.Scheme.ToLowerInvariant();
            if (Array.IndexOf(BlockedSchemes, scheme) >= 0 || uri.IsUnc) return false;
            if (scheme == "http" || scheme == "https") return true;
            try
            {
                using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(scheme))
                    return key != null && key.GetValue("URL Protocol") != null;
            }
            catch { return false; }
        }

        // ---------- the web app's own icon ----------

        // Edge installs some web apps as packages: "<host>-<8 hex>_<publisher hash>!App".
        static readonly System.Text.RegularExpressions.Regex PackagedWebId = new System.Text.RegularExpressions.Regex(@"-[0-9A-F]{8}_[a-z0-9]{13}!", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly Dictionary<string, KeyValuePair<DateTime, bool>> webCache = new Dictionary<string, KeyValuePair<DateTime, bool>>(StringComparer.OrdinalIgnoreCase);

        // True for any installed web app: a web app id, a Start-menu "--app=" shortcut (listed as "Microsoft.AutoGenerated.{guid}"),
        // or a .lnk that starts one. These show their own icon unless the user picks another for them.
        public static bool IsWebApp(string target, string label)
        {
            string id = IdOfTarget(target);
            if (IsWebAppId(id) || (id != null && PackagedWebId.IsMatch(id))) return true;
            bool shortcut = IsShortcut(target);
            if (!shortcut && !IsAutoGenerated(id)) return false;
            string key = target + "|" + label;
            KeyValuePair<DateTime, bool> hit;
            lock (webCache) if (webCache.TryGetValue(key, out hit) && DateTime.UtcNow - hit.Key < TimeSpan.FromMinutes(1)) return hit.Value;
            string url = null;
            Bitmap icon = shortcut ? null : ShortcutIcon(ShortcutName(target, label), null, out url);
            bool web = shortcut ? IsWebShortcut(target) : icon != null || url != null;
            if (icon != null) icon.Dispose();
            lock (webCache) webCache[key] = new KeyValuePair<DateTime, bool>(DateTime.UtcNow, web);
            return web;
        }

        static bool IsShortcut(string target) { return target != null && IdOfTarget(target) == null && target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase); }

        static bool IsAutoGenerated(string id) { return id != null && id.StartsWith("Microsoft.AutoGenerated.", StringComparison.OrdinalIgnoreCase); }

        // The Start-menu shortcut's name for a target (the dock label may have been renamed).
        static string ShortcutName(string target, string label)
        {
            if (IsShortcut(target)) return Path.GetFileNameWithoutExtension(target);
            string id = IdOfTarget(target), listed;
            if (IsAutoGenerated(id)) lock (AppDirectory.Names) if (AppDirectory.Names.TryGetValue(id, out listed)) return listed;
            return label;
        }

        static bool IsWebShortcut(string lnk)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                string args = (string)link.GetType().InvokeMember("Arguments", System.Reflection.BindingFlags.GetProperty, null, link, null) ?? "";
                return args.IndexOf("--app-id=", StringComparison.OrdinalIgnoreCase) >= 0 || args.IndexOf("--app=", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        // The installed icon of a web app, or null.
        public static Bitmap OwnIcon(string target, string label) { return IconForId(IdOfTarget(target), ShortcutName(target, label)); }

        // The icon of a web app's Start-menu shortcut (it points at the .ico Chromium wrote for the app), looked up by name.
        // Aero Browser ("Safari") shortcuts launch with --app=URL (no --app-id) and are named "<n> <Site>"; its running ids are
        // "Safari._app_<host>", so those are matched by the host inside the shortcut's URL.
        public static Bitmap IconForId(string id, string name)
        {
            string host = null;
            int i = id == null ? -1 : id.IndexOf("._app_", StringComparison.OrdinalIgnoreCase);
            if (i > 0) host = id.Substring(i + 6);
            return IconFor(name, host);
        }

        // When no matching shortcut has an icon of its own (it shows the browser's exe), the site's icon is the web app's icon:
        // null until SiteIcons has fetched it, which then redraws the dock.
        public static Bitmap IconFor(string name, string host = null)
        {
            string url;
            Bitmap icon = ShortcutIcon(name, host, out url);
            if (icon == null) return url != null ? SiteIcons.Get(url) : null;
            // Some browsers write a 256 px .ico that is only a stretched favicon: the site's own icon is sharper.
            if (url == null || !IsSoft(icon)) return icon;
            Bitmap site = SiteIcons.Get(url);
            if (site == null || site.Width < 96 || IsSoft(site)) { if (site != null) site.Dispose(); return icon; }
            icon.Dispose();
            return DockForm.Tile(site);
        }

        // True for stretched small artwork: shrinking it to 48 px and back barely changes its edges.
        // (Measured: stretched favicons score 10-13, real 256 px artwork 23 and up.)
        static bool IsSoft(Bitmap src)
        {
            const int N = 256;
            using (Bitmap full = Resample(src, N))
            using (Bitmap small = Resample(full, 48))
            using (Bitmap back = Resample(small, N))
            {
                long error = 0, edges = 0;
                for (int y = 1; y < N; y++)
                    for (int x = 1; x < N; x++)
                    {
                        Color p = full.GetPixel(x, y);
                        if (Math.Max(Apart(p, full.GetPixel(x - 1, y)), Apart(p, full.GetPixel(x, y - 1))) <= 24) continue;
                        edges++; error += Apart(p, back.GetPixel(x, y)) / 3;
                    }
                return edges > 0 && error < edges * 18;
            }
        }

        static int Apart(Color a, Color b) { return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B); }

        static Bitmap Resample(Bitmap src, int n)
        {
            var dst = new Bitmap(n, n);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(Color.Gray);
                g.DrawImage(src, 0, 0, n, n);
            }
            return dst;
        }

        // The .ico of the web app's shortcut; url is the "--app=" address of a matching shortcut that has none.
        static Bitmap ShortcutIcon(string name, string host, out string url)
        {
            url = null;
            try
            {
                string[] roots =
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Start Menu\Programs")
                };
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;
                object shell = Activator.CreateInstance(shellType);
                string wanted = Normalize(name);
                foreach (string root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string lnk in Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        bool byName = Normalize(Path.GetFileNameWithoutExtension(lnk)) == wanted;
                        if (!byName && host == null) continue; // with a host, only the address decides (a name can be another site's)
                        object link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                        string args = (string)link.GetType().InvokeMember("Arguments", System.Reflection.BindingFlags.GetProperty, null, link, null);
                        string icon = (string)link.GetType().InvokeMember("IconLocation", System.Reflection.BindingFlags.GetProperty, null, link, null);
                        if (args == null || string.IsNullOrEmpty(icon)) continue;
                        bool appUrl = args.IndexOf("--app=", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (args.IndexOf("--app-id", StringComparison.OrdinalIgnoreCase) < 0 && !appUrl) continue;
                        Uri address;
                        if (host != null && !(appUrl && Uri.TryCreate(AppUrl(args), UriKind.Absolute, out address) && address.Host.Equals(host, StringComparison.OrdinalIgnoreCase))) continue;
                        string file = icon;
                        int comma = file.LastIndexOf(',');
                        if (comma > 0) file = file.Substring(0, comma);
                        Bitmap found = file.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && File.Exists(file) ? LoadIco(file) : null;
                        if (found != null) { url = appUrl ? AppUrl(args) : null; return found; }
                        if (appUrl && (byName || url == null)) url = AppUrl(args);
                    }
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return null;
        }

        static string AppUrl(string args)
        {
            string url = args.Substring(args.IndexOf("--app=", StringComparison.OrdinalIgnoreCase) + 6).TrimStart('"');
            int end = url.IndexOfAny(new[] { '"', ' ' });
            return end >= 0 ? url.Substring(0, end) : url;
        }

        // The largest image of a .ico file, or null. Web app icons are usually one PNG-compressed 256px entry, which
        // System.Drawing's Icon.ToBitmap cannot read ("Requested range extends past the end of the array"), so PNG
        // entries are decoded directly.
        internal static Bitmap LoadIco(string file)
        {
            try
            {
                byte[] b = File.ReadAllBytes(file);
                int best = 0, bestOffset = 0, bestLength = 0;
                for (int i = 0, n = BitConverter.ToUInt16(b, 4); i < n; i++)
                {
                    int e = 6 + 16 * i, size = b[e] == 0 ? 256 : b[e];
                    int length = BitConverter.ToInt32(b, e + 8), offset = BitConverter.ToInt32(b, e + 12);
                    if (size < best || offset < 0 || length < 8 || offset > b.Length - length || b[offset] != 0x89 || b[offset + 1] != 'P') continue;
                    best = size; bestOffset = offset; bestLength = length;
                }
                if (best >= 128)
                    using (var ms = new MemoryStream(b, bestOffset, bestLength))
                    using (var png = new Bitmap(ms)) return new Bitmap(png);
                using (var ico = new Icon(file, new Size(256, 256))) return ico.ToBitmap();
            }
            catch { return null; }
        }

        static string Normalize(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "") if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }
    }
}
