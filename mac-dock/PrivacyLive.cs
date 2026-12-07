// Live mic/camera use, for Windows builds (26300 here) that no longer keep the ConsentStore usage times current.
// Microphone: active Core Audio capture sessions. Camera: Media Foundation's sensor activity monitor. Both read-only.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDock
{
    static class PrivacyLive
    {
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnum { [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IDevices d); }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDevices { [PreserveSig] int GetCount(out int n); [PreserveSig] int Item(int i, out IDev d); }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDev { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMgr2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr g, int f, out IntPtr c);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr g, int f, out IntPtr v);
            [PreserveSig] int GetSessionEnumerator(out ISessions e);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISessions { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetSession(int i, out ISession s); }

        // IAudioSessionControl2; only GetState and GetProcessId are called, the others hold their vtable slots.
        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISession
        {
            [PreserveSig] int GetState(out int s);
            void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath(); void GetGroupingParam(); void SetGroupingParam();
            void RegisterAudioSessionNotification(); void UnregisterAudioSessionNotification(); void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
            [PreserveSig] int GetProcessId(out uint pid);
        }

        [ComImport, Guid("39DC7F4A-B141-4719-813C-A7F46162A2B8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IProcessActivity
        {
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int GetStreamingState([MarshalAs(UnmanagedType.Bool)] out bool streaming);
        }

        [ComImport, Guid("3E8C4BE1-A8C2-4528-90DE-2851BDE5FEAD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IActivityReport
        {
            [PreserveSig] int GetFriendlyName([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, uint cch, out uint written);
            [PreserveSig] int GetSymbolicLink([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, uint cch, out uint written);
            [PreserveSig] int GetProcessCount(out uint n);
            [PreserveSig] int GetProcessActivity(uint i, out IProcessActivity a);
        }

        [ComImport, Guid("683F7A5E-4A19-43CD-B1A9-DBF4AB3F7777"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IReports
        {
            [PreserveSig] int GetCount(out uint n);
            [PreserveSig] int GetActivityReport(uint i, out IActivityReport r);
        }

        [ComImport, Guid("DE5072EE-DBE3-46DC-8A87-B6F631194751"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IReportsCallback { [PreserveSig] int OnActivitiesReport(IReports reports); }

        [ComImport, Guid("D0CEF145-B3F4-4340-A2E5-7A5080CA05CB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMonitor { [PreserveSig] int Start(); [PreserveSig] int Stop(); }

        [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
        [DllImport("mfsensorgroup.dll")] static extern int MFCreateSensorActivityMonitor(IReportsCallback callback, out IMonitor monitor);

        // Processes streaming from each camera; a report only carries the cameras that changed.
        static readonly Dictionary<string, List<uint>> cameras = new Dictionary<string, List<uint>>();

        sealed class Callback : IReportsCallback
        {
            public int OnActivitiesReport(IReports reports)
            {
                try
                {
                    uint n; reports.GetCount(out n);
                    for (uint i = 0; i < n; i++)
                    {
                        IActivityReport r; if (reports.GetActivityReport(i, out r) != 0) continue;
                        var link = new StringBuilder(1024); uint written, count;
                        r.GetSymbolicLink(link, 1024, out written); r.GetProcessCount(out count);
                        var pids = new List<uint>();
                        for (uint k = 0; k < count; k++)
                        {
                            IProcessActivity a; if (r.GetProcessActivity(k, out a) != 0) continue;
                            bool on; uint pid;
                            if (a.GetStreamingState(out on) == 0 && on && a.GetProcessId(out pid) == 0) pids.Add(pid);
                        }
                        lock (cameras) cameras[link.ToString()] = pids;
                    }
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                return 0;
            }
        }

        static readonly object startLock = new object();
        static Callback callback;
        static IMonitor monitor; // callback and monitor are held for the life of the dock

        static void StartCamera()
        {
            lock (startLock)
            {
                if (callback != null) return;
                callback = new Callback();
                try { MFStartup(0x00020070, 1); if (MFCreateSensorActivityMonitor(callback, out monitor) == 0) monitor.Start(); }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // older Windows: the ConsentStore scan still works there
            }
        }

        // Calls add(kind, process id): 0 microphone, 1 camera.
        public static void Scan(Action<int, uint> add)
        {
            try
            {
                IDevices devices;
                if (((IEnum)CoreAudio.NewEnumerator()).EnumAudioEndpoints(1 /* capture */, 1 /* active */, out devices) == 0)
                {
                    int n; devices.GetCount(out n);
                    for (int d = 0; d < n; d++)
                    {
                        IDev dev; if (devices.Item(d, out dev) != 0) continue;
                        Guid iid = typeof(IMgr2).GUID; object o;
                        if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) continue;
                        ISessions list; if (((IMgr2)o).GetSessionEnumerator(out list) != 0) continue;
                        int m; list.GetCount(out m);
                        for (int i = 0; i < m; i++)
                        {
                            ISession s; int state; uint pid;
                            if (list.GetSession(i, out s) == 0 && s.GetState(out state) == 0 && state == 1 && s.GetProcessId(out pid) >= 0 && pid != 0) add(0, pid);
                        }
                    }
                }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            StartCamera();
            var streaming = new List<uint>();
            lock (cameras) foreach (var pids in cameras.Values) streaming.AddRange(pids);
            foreach (uint pid in streaming) add(1, pid);
        }
    }
}
