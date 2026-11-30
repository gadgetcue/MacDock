using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
namespace MacDock {
static class Program {
 public static void Log(object value) { Console.WriteLine(value); }
 [STAThread] static int Main() {
  using(var ui = new Control()) {
   var handle = ui.Handle;
   var started = new ManualResetEvent(false); var release = new ManualResetEvent(false);
   var done = new ManualResetEvent(false); var sequence = new List<string>(); int latest = -1;
   ShellWorker.Post("block", () => { started.Set(); release.WaitOne(); });
   if(!started.WaitOne(2000)) throw new Exception("Worker did not start");
   ShellWorker.Post("taskbar", () => { throw new Exception("Obsolete job executed"); });
   ShellWorker.Post("appbar", () => sequence.Add("remove"));
   for(int i=0;i<1000;i++) { int value=i; ShellWorker.Post("taskbar", () => { latest=value; sequence.Add("restore"); }); }
   ShellWorker.Post("callback", () => ui.Invoke((Action)(() => {
      sequence.Add("ui-reply"); ShellWorker.Post("nested", () => sequence.Add("nested"));
   })));
   ShellWorker.Post("barrier", () => done.Set());
   release.Set();
   var timeout = System.Diagnostics.Stopwatch.StartNew(); int pumps=0;
   while(!done.WaitOne(0) && timeout.ElapsedMilliseconds < 5000) { Application.DoEvents(); pumps++; Thread.Sleep(5); }
   if(!done.WaitOne(0) || latest!=999 || sequence.Count < 3 || sequence[0]!="remove" || sequence[1]!="restore" || sequence[2]!="ui-reply" || pumps==0)
     throw new Exception("Cleanup ordering / callback responsiveness failed");
   Console.WriteLine("PASS coalescing 1000 updates, cleanup order, synchronous UI callback, reentrant queue post");
  }
  return 0;
 }
}
static class NativeMethods { public static bool IsWindow(IntPtr h) { return true; } }
static class Win32 {
 public struct RECT { public int Left,Top,Right,Bottom; }
 public struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uEdge,uCallbackMessage; public RECT rc; }
 public static void SHAppBarMessage(uint msg, ref APPBARDATA data) { throw new Exception("Native calls must not run in queue-only regression test"); }
}
}
