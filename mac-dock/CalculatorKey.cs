// The keyboard's Calculator key (VK_LAUNCH_APP2) opens MacDock's Calculator. A registered hotkey, not a hook:
// Windows hands the press to MacDock only, so calc.exe doesn't start, and switching it off gives the key back.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    static class CalculatorKey
    {

        public static bool On { get { return SetCfg.GetBool("calculator-key", true); } }

        static Sink sink;
        static bool held;

        // Called at start-up and when the switch changes (UI thread).
        public static void Apply()
        {
            try
            {
                if (sink == null) { sink = new Sink(); sink.CreateHandle(new CreateParams()); }
                if (On == held) return;
                if (!On) { Native.UnregisterHotKey(sink.Handle, 1); held = false; return; }
                held = Native.RegisterHotKey(sink.Handle, 1, 0x4000, 0xB7); // MOD_NOREPEAT, VK_LAUNCH_APP2
                if (!held) Program.Log("Calculator key is taken by another app");
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg != 0x0312) { base.WndProc(ref m); return; } // WM_HOTKEY
                try
                {
                    Program.Log("Calculator key");
                    if (CalculatorApp.Enabled) CalculatorApp.OpenWindow(); else Process.Start("calc.exe");
                }
                catch (Exception ex) { Program.Log(ex); }
            }
        }
    }
}
