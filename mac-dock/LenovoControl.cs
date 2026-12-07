// Lenovo battery charge mode (conservation / rapid charge) through the Lenovo Energy Management driver
// (\\.\EnergyDrv). Plain DeviceIoControl, no admin rights. The IOCTL code and bit layout follow Lenovo Legion Toolkit.
// Calls reach the firmware, so make them off the UI thread.

using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MacDock
{
    enum ChargeMode { Unknown, Normal, Conservation, Rapid }

    static class Lenovo
    {
        const uint IoCharge = 0x831020F8;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref uint input, int inSize, out uint output, int outSize, out int returned, IntPtr overlapped);

        static readonly object gate = new object();
        static SafeFileHandle handle;
        static bool opened;

        // True when the driver is there and answers the battery query.
        public static bool Available { get { return available.Value; } }
        static readonly Lazy<bool> available = new Lazy<bool>(() => ReadCharge() != ChargeMode.Unknown);

        public static bool IsLenovoPc
        {
            get
            {
                try
                {
                    var m = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemManufacturer", null) as string;
                    return m != null && m.IndexOf("lenovo", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch { return false; }
            }
        }

        static bool Send(uint code, uint input, out uint output)
        {
            output = 0;
            lock (gate)
            {
                if (!opened)
                {
                    opened = true;
                    handle = CreateFileW(@"\\.\EnergyDrv", 3 /* read and write data */, 3, IntPtr.Zero, 3 /* open existing */, 0x80, IntPtr.Zero);
                }
                int n;
                return !handle.IsInvalid && DeviceIoControl(handle, code, ref input, 4, out output, 4, out n, IntPtr.Zero);
            }
        }

        public static ChargeMode ReadCharge()
        {
            uint raw;
            if (!Send(IoCharge, 0xFF, out raw) || raw == 0) return ChargeMode.Unknown;
            uint s = (raw >> 24) | ((raw >> 8) & 0xFF00) | ((raw << 8) & 0xFF0000) | (raw << 24);
            if ((s & (1u << 17)) != 0) return (s & (1u << 26)) != 0 ? ChargeMode.Rapid : ChargeMode.Normal;
            return (s & (1u << 29)) != 0 ? ChargeMode.Conservation : ChargeMode.Normal;
        }

        // False if the firmware did not take the new mode.
        public static bool SetCharge(ChargeMode want)
        {
            ChargeMode now = ReadCharge();
            if (now == ChargeMode.Unknown || want == ChargeMode.Unknown) return false;
            if (now == want) return true;
            uint[] codes =
                want == ChargeMode.Conservation ? (now == ChargeMode.Rapid ? new uint[] { 0x8, 0x3 } : new uint[] { 0x3 }) :
                want == ChargeMode.Rapid ? (now == ChargeMode.Conservation ? new uint[] { 0x5, 0x7 } : new uint[] { 0x7 }) :
                new uint[] { now == ChargeMode.Conservation ? 0x5u : 0x8u };
            uint o;
            foreach (uint c in codes) if (!Send(IoCharge, c, out o)) return false;
            for (int i = 0; i < 10; i++, Thread.Sleep(50))
                if (ReadCharge() == want) { SyncVantage(want); return true; }
            return false;
        }

        // Lenovo Vantage re-applies the mode it has saved, so keep its value in step (only if it exists).
        static void SyncVantage(ChargeMode m)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Lenovo\VantageService\AddinData\IdeaNotebookAddin", true))
                    if (k != null && k.GetValue("BatteryChargeMode") != null)
                        k.SetValue("BatteryChargeMode", m == ChargeMode.Conservation ? "Storage" : m == ChargeMode.Rapid ? "Quick" : "Normal");
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }
    }
}
