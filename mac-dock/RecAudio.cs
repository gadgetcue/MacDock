// Recorder audio: WASAPI capture of the default output (system sound, loopback) and a microphone, mixed to
// 48 kHz 16-bit stereo. Windows converts each device's own format (AUTOCONVERTPCM).

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacDock
{
    sealed class RecMixer : IDisposable
    {
        public const int Rate = 48000;

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out ICollection list);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
        }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICollection { [PreserveSig] int GetCount(out int n); [PreserveSig] int Item(int i, out IDevice device); }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr prm, [MarshalAs(UnmanagedType.IUnknown)] out object o);
            [PreserveSig] int OpenPropertyStore(int access, out IStore store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }
        [StructLayout(LayoutKind.Sequential)] struct Key { public Guid Id; public int Pid; }
        [StructLayout(LayoutKind.Sequential)] struct Variant { public ushort Type, r1, r2, r3; public IntPtr P1, P2; }
        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IStore
        {
            [PreserveSig] int GetCount(out int n);
            [PreserveSig] int GetAt(int i, out Key key);
            [PreserveSig] int GetValue(ref Key key, out Variant value);
        }
        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IClient
        {
            [PreserveSig] int Initialize(int share, uint flags, long duration, long period, IntPtr format, IntPtr session);
            [PreserveSig] int GetBufferSize(out int frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out int frames);
            [PreserveSig] int IsFormatSupported(int share, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long def, out long min);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr h);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        }
        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICapture
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long device, out long qpc);
            [PreserveSig] int ReleaseBuffer(int frames);
            [PreserveSig] int GetNextPacketSize(out int frames);
        }
        [StructLayout(LayoutKind.Sequential, Pack = 2)] struct WaveFormat { public ushort Tag, Channels; public int Rate, BytesPerSec; public ushort Align, Bits, Extra; }
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref Variant v);

        // Microphones as (id, name).
        public static List<KeyValuePair<string, string>> Microphones()
        {
            var list = new List<KeyValuePair<string, string>>();
            try
            {
                var e = (IEnumerator)CoreAudio.NewEnumerator();
                ICollection all; int n;
                if (e.EnumAudioEndpoints(1, 1, out all) != 0 || all.GetCount(out n) != 0) return list;
                for (int i = 0; i < n; i++)
                {
                    IDevice d; string id, name = null; IStore store; Variant v;
                    if (all.Item(i, out d) != 0 || d.GetId(out id) != 0) continue;
                    var key = new Key { Id = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Pid = 14 };
                    if (d.OpenPropertyStore(0, out store) == 0 && store.GetValue(ref key, out v) == 0)
                    {
                        if (v.Type == 31) name = Marshal.PtrToStringUni(v.P1);
                        PropVariantClear(ref v);
                    }
                    list.Add(new KeyValuePair<string, string>(id, Typography.Safe(name ?? "Microphone")));
                }
            }
            catch (Exception ex) { Program.Log("Microphone list: " + ex.Message); }
            return list;
        }

        sealed class Source
        {
            public IClient Client;
            public ICapture Capture;
            public bool Loopback, Lost;
            public string Wanted, Id; // Wanted null: follow the default device
            readonly short[] ring = new short[Rate * 2]; // one second, stereo
            int head, count;

            public void Pull()
            {
                int packet;
                int hr;
                while ((hr = Capture.GetNextPacketSize(out packet)) == 0 && packet > 0)
                {
                    IntPtr data; int frames, flags; long a, b;
                    if (Capture.GetBuffer(out data, out frames, out flags, out a, out b) != 0) return;
                    var s = new short[frames * 2];
                    if ((flags & 2) == 0) Marshal.Copy(data, s, 0, s.Length); // 2: silent
                    Capture.ReleaseBuffer(frames);
                    lock (ring)
                        foreach (short x in s)
                        {
                            ring[(head + count) % ring.Length] = x;
                            if (count < ring.Length) count++; else head = (head + 1) % ring.Length;
                        }
                }
                if (hr < 0) Lost = true; // the device was unplugged or reconfigured
            }

            public void Close()
            {
                try { Client.Stop(); Marshal.ReleaseComObject(Capture); Marshal.ReleaseComObject(Client); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }

            public void Clear() { lock (ring) head = count = 0; }

            public void AddTo(int[] mix)
            {
                lock (ring)
                {
                    // a device clock faster than ours would add delay: keep at most 300 ms queued
                    int limit = Rate * 2 * 3 / 10;
                    if (count > limit + mix.Length) { int drop = (count - limit) & ~1; head = (head + drop) % ring.Length; count -= drop; }
                    int n = Math.Min(count, mix.Length);
                    for (int i = 0; i < n; i++) mix[i] += ring[(head + i) % ring.Length];
                    head = (head + n) % ring.Length; count -= n;
                }
            }
        }

        readonly List<Source> sources = new List<Source>();
        readonly Thread pump;
        volatile bool stop;
        public string Warning;
        public bool Any { get { return sources.Count > 0; } }

        public RecMixer(bool system, bool mic, string micId)
        {
            var e = (IEnumerator)CoreAudio.NewEnumerator();
            if (system) Open(e, true, null);
            if (mic) Open(e, false, micId);
            pump = new Thread(() =>
            {
                for (int tick = 1; !stop; tick++)
                {
                    if (tick % 100 == 0) try { Follow(); } catch (Exception ex) { Program.Log("Recorder audio device: " + ex.Message); }
                    foreach (Source s in sources) try { s.Pull(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    Thread.Sleep(10);
                }
            }) { IsBackground = true, Name = "recorder audio", Priority = ThreadPriority.AboveNormal };
            pump.Start();
        }

        // About once a second: headphones plugged in or the output switched mid-recording must not silence the rest.
        void Follow()
        {
            var e = (IEnumerator)CoreAudio.NewEnumerator();
            foreach (Source s in sources)
            {
                IDevice d; string id;
                if (!s.Lost && s.Wanted != null) continue;
                if (e.GetDefaultAudioEndpoint(s.Loopback ? 0 : 1, 0, out d) != 0 || d.GetId(out id) != 0) continue;
                if (!s.Lost && id == s.Id) continue;
                s.Close();
                s.Lost = !Connect(e, s);
            }
        }

        void Open(IEnumerator e, bool loopback, string id)
        {
            var s = new Source { Loopback = loopback, Wanted = loopback ? null : id };
            if (Connect(e, s)) sources.Add(s);
        }

        bool Connect(IEnumerator e, Source s)
        {
            bool loopback = s.Loopback;
            string id = s.Wanted;
            IntPtr format = IntPtr.Zero;
            string what = loopback ? "System audio" : "Microphone";
            try
            {
                IDevice d = null;
                if (!loopback && id != null && e.GetDevice(id, out d) != 0) d = null;
                if (d == null && e.GetDefaultAudioEndpoint(loopback ? 0 : 1, 0, out d) != 0) throw new InvalidOperationException("no device");
                Guid iid = typeof(IClient).GUID; object o;
                Marshal.ThrowExceptionForHR(d.Activate(ref iid, 23, IntPtr.Zero, out o));
                s.Client = (IClient)o;
                var f = new WaveFormat { Tag = 1, Channels = 2, Rate = Rate, BytesPerSec = Rate * 4, Align = 4, Bits = 16 };
                format = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WaveFormat)));
                Marshal.StructureToPtr(f, format, false);
                uint flags = 0x80000000u | 0x08000000u | (loopback ? 0x00020000u : 0u);
                Marshal.ThrowExceptionForHR(s.Client.Initialize(0, flags, 2000000, 0, format, IntPtr.Zero));
                Guid capture = typeof(ICapture).GUID; object c;
                Marshal.ThrowExceptionForHR(s.Client.GetService(ref capture, out c));
                s.Capture = (ICapture)c;
                Marshal.ThrowExceptionForHR(s.Client.Start());
                d.GetId(out s.Id);
                return true;
            }
            catch (Exception ex)
            {
                Program.Log("Recorder " + what + ": " + ex.Message);
                Warning = what + " is unavailable" + (ex is UnauthorizedAccessException ? " (Windows privacy settings)" : "");
                return false;
            }
            finally { if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format); }
        }

        public void Flush() { foreach (Source s in sources) s.Clear(); }

        // The next block of mixed sound; silence where a source has nothing.
        public byte[] Read(int frames)
        {
            var mix = new int[frames * 2];
            foreach (Source s in sources) s.AddTo(mix);
            var bytes = new byte[frames * 4];
            for (int i = 0; i < mix.Length; i++)
            {
                int v = Math.Max(short.MinValue, Math.Min(short.MaxValue, mix[i]));
                bytes[i * 2] = (byte)v; bytes[i * 2 + 1] = (byte)(v >> 8);
            }
            return bytes;
        }

        public void Dispose()
        {
            stop = true;
            if (pump != null) pump.Join(500);
            foreach (Source s in sources) s.Close();
            sources.Clear();
        }
    }
}
