// Screen Mirroring (wireless displays) for the Control Center "cast" panel, like macOS.
//  - Discovery: a Windows.Devices.Enumeration watcher over the Miracast selector (ProjectionManager.GetDeviceSelector). It runs only
//    while the panel is open (see Panels.CastScan) and is stopped when the panel closes or after a timeout. Local radio discovery only.
//  - Connecting: Windows does not let a desktop app start a wireless-display session itself, so a device row opens Windows' own
//    connect page (ms-settings-connectabledevices:devicediscovery, falling back to Win+K).
//  - State and modes: the display topology API (QueryDisplayConfig / SetDisplayConfig). A path whose output technology is Miracast is
//    the connected wireless display; Duplicate / Extend / Second screen only / PC screen only are the same topologies as Win+P.
// No hidden processes, no hooks, no network calls.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;

namespace MacDock
{
    sealed class MirrorDevice { public string Id, Name; }

    static class Mirror
    {
        public const int Internal = 1, Clone = 2, Extend = 4, External = 8;

        static readonly object Gate = new object();
        static readonly Dictionary<string, object> Found = new Dictionary<string, object>();
        static object watcher;
        static int generation;
        public static volatile int Version;

        public static bool Scanning { get { return watcher != null; } }

        static string Selector()
        {
            try
            {
                Type pm = Rt.Winrt("Windows.UI.ViewManagement.ProjectionManager");
                if (pm != null)
                {
                    string s = (string)Rt.CallStatic(pm, "GetDeviceSelector");
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            try
            {
                Type cd = Rt.Winrt("Windows.Media.Casting.CastingDevice"), kinds = Rt.Winrt("Windows.Media.Casting.CastingPlaybackTypes");
                if (cd != null && kinds != null) return (string)Rt.CallStatic(cd, "GetDeviceSelector", Enum.Parse(kinds, "Video"));
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return null;
        }

        // Starts a fresh scan and returns its number; an older scan is stopped.
        public static int Start()
        {
            lock (Gate)
            {
                StopLocked();
                Found.Clear();
                Version++;
                int mine = ++generation;
                try
                {
                    string aqs = Selector();
                    if (aqs == null) { Program.Log("Mirror: no wireless display selector on this PC"); return mine; }
                    Type info = Rt.Winrt("Windows.Devices.Enumeration.DeviceInformation");
                    object w = Rt.CallStatic(info, "CreateWatcher", aqs);
                    Hook(w, "Added", (s, d) => { lock (Gate) { if (mine != generation) return; Found[(string)Rt.Get(d, "Id")] = d; Version++; } });
                    Hook(w, "Updated", (s, u) =>
                    {
                        lock (Gate)
                        {
                            object d;
                            if (mine != generation || !Found.TryGetValue((string)Rt.Get(u, "Id"), out d)) return;
                            string before = (string)Rt.Get(d, "Name");
                            Rt.Call(d, "Update", u);
                            if (before != (string)Rt.Get(d, "Name")) Version++;
                        }
                    });
                    Hook(w, "Removed", (s, u) => { lock (Gate) { if (mine == generation && Found.Remove((string)Rt.Get(u, "Id"))) Version++; } });
                    Rt.Call(w, "Start");
                    watcher = w;
                }
                catch (Exception ex) { Program.Log("Mirror scan failed: " + (ex.InnerException ?? ex).Message); }
                return mine;
            }
        }

        public static bool Current(int scan) { return scan == generation && Scanning; }

        public static void Stop(int scan) { lock (Gate) if (scan == generation) StopLocked(); }

        static void StopLocked()
        {
            if (watcher == null) return;
            try { Rt.Call(watcher, "Stop"); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            watcher = null;
            Version++;
        }

        // Named displays only, alphabetical.
        public static List<MirrorDevice> Devices()
        {
            lock (Gate)
                return Found.Select(p => new MirrorDevice { Id = p.Key, Name = (string)Rt.Get(p.Value, "Name") })
                    .Where(d => !string.IsNullOrWhiteSpace(d.Name)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // Opens Windows' own wireless display connect page; Win+K is the fallback.
        public static void OpenConnect()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings-connectabledevices:devicediscovery") { UseShellExecute = true }); }
            catch { try { WinUtil.Combo(WinUtil.VK_LWIN, (byte)'K'); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
        }

        // ---- display topology -------------------------------------------------------------------------------------------

        const uint QDC_ONLY_ACTIVE_PATHS = 2, QDC_DATABASE_CURRENT = 4, SDC_APPLY = 0x80;
        const int PathSize = 72, ModeSize = 64, MiracastTech = 15;

        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] pathArray, ref uint modes, byte[] modeArray, IntPtr topology);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(byte[] packet);
        [DllImport("user32.dll")] static extern int SetDisplayConfig(uint paths, IntPtr pathArray, uint modes, IntPtr modeArray, uint flags);

        static bool Query(uint flags, out byte[] paths, out uint pathCount, IntPtr topology)
        {
            paths = null; pathCount = 0;
            uint np, nm;
            if (GetDisplayConfigBufferSizes(flags, out np, out nm) != 0) return false;
            byte[] p = new byte[Math.Max(1, (int)np) * PathSize], m = new byte[Math.Max(1, (int)nm) * ModeSize];
            if (QueryDisplayConfig(flags, ref np, p, ref nm, m, topology) != 0) return false;
            paths = p; pathCount = np;
            return true;
        }

        // Friendly name of the active wireless display, or null when none is connected.
        public static string ConnectedName()
        {
            try
            {
                byte[] paths; uint n;
                if (!Query(QDC_ONLY_ACTIVE_PATHS, out paths, out n, IntPtr.Zero)) return null;
                for (int i = 0; i < n; i++)
                {
                    int b = i * PathSize;
                    uint tech = BitConverter.ToUInt32(paths, b + 36), flags = BitConverter.ToUInt32(paths, b + 68);
                    if ((flags & 1) == 0 || tech != MiracastTech) continue;
                    byte[] packet = new byte[420];
                    BitConverter.GetBytes(2).CopyTo(packet, 0);          // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
                    BitConverter.GetBytes(packet.Length).CopyTo(packet, 4);
                    Buffer.BlockCopy(paths, b + 20, packet, 8, 12);      // target adapter LUID and id
                    string name = null;
                    if (DisplayConfigGetDeviceInfo(packet) == 0)
                    {
                        name = Encoding.Unicode.GetString(packet, 36, 128);
                        int z = name.IndexOf('\0');
                        if (z >= 0) name = name.Substring(0, z);
                    }
                    return string.IsNullOrWhiteSpace(name) ? "Wireless display" : name.Trim();
                }
            }
            catch (Exception ex) { Program.Log("Mirror state: " + ex.Message); }
            return null;
        }

        // Current topology: Internal, Clone, Extend or External; 0 when unknown.
        public static int Mode()
        {
            IntPtr t = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(t, 0);
                byte[] paths; uint n;
                return Query(QDC_DATABASE_CURRENT, out paths, out n, t) ? Marshal.ReadInt32(t) : 0;
            }
            catch { return 0; }
            finally { Marshal.FreeHGlobal(t); }
        }

        public static bool SetMode(int topology)
        {
            try { return SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | (uint)topology) == 0; }
            catch { return false; }
        }

        // Dropping the wireless display from the topology ends the session.
        public static bool Disconnect() { return SetMode(Internal); }

        static void Hook(object target, string name, Action<object, object> handler)
        {
            EventInfo ev = target.GetType().GetEvent(name);
            Type type = ev.EventHandlerType;
            ParameterExpression[] ps = type.GetMethod("Invoke").GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            Delegate d = Expression.Lambda(type, Expression.Invoke(Expression.Constant(handler), ps.Select(p => (Expression)Expression.Convert(p, typeof(object)))), ps).Compile();
            Delegate add = Delegate.CreateDelegate(typeof(Func<,>).MakeGenericType(type, typeof(EventRegistrationToken)), target, ev.GetAddMethod());
            Delegate remove = Delegate.CreateDelegate(typeof(Action<EventRegistrationToken>), target, ev.GetRemoveMethod());
            typeof(WindowsRuntimeMarshal).GetMethod("AddEventHandler").MakeGenericMethod(type).Invoke(null, new object[] { add, remove, d });
        }
    }
}
