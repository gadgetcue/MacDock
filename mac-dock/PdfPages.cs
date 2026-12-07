// Draws PDF pages with Windows' own renderer (Windows.Data.Pdf) in a short-lived second MacDock process: the renderer
// uses the graphics driver, and AMD's driver crashes while it unloads, which must never take the dock with it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MacDock
{
    static class PdfPages
    {
        public const string Arg = "--pdf-pages"; // MacDock.exe --pdf-pages <pdf> <empty folder>
        public const int Dpi = 150;

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, uint code);

        // page gets (picture at Dpi, width pt, height pt, index, count). Password-protected PDFs fail to open.
        public static void Render(string path, Action<Bitmap, double, double, int, int> page)
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch\\pdf-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(dir);
            try
            {
                var psi = new ProcessStartInfo(Assembly.GetEntryAssembly().Location, Arg + " \"" + Path.GetFullPath(path) + "\" \"" + dir + "\"")
                { UseShellExecute = false, CreateNoWindow = true };
                using (Process child = Process.Start(psi))
                    if (!child.WaitForExit(300000))
                    {
                        try { child.Kill(); child.WaitForExit(5000); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // only the renderer started above
                        throw new IOException("The PDF took too long to open");
                    }
                string error = Path.Combine(dir, "error.txt"), list = Path.Combine(dir, "pages.txt");
                if (File.Exists(error)) throw new IOException("Can't open this PDF (damaged or password-protected?) " + File.ReadAllText(error));
                if (!File.Exists(list)) throw new IOException("Can't open this PDF");
                string[] sizes = File.ReadAllLines(list);
                for (int i = 0; i < sizes.Length; i++)
                {
                    string[] s = sizes[i].Split(' ');
                    using (var bmp = new Bitmap(Path.Combine(dir, i + ".png")))
                        page(bmp, double.Parse(s[0], CultureInfo.InvariantCulture), double.Parse(s[1], CultureInfo.InvariantCulture), i, sizes.Length);
                }
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception e) { Program.Log(e); } } // our own folder
        }

        // The child's whole life. Ends with TerminateProcess so no driver unload code runs.
        public static void Child(string pdf, string dir)
        {
            // Main is an STA thread; waiting there for a WinRT result can hang, so the work runs on an MTA thread.
            var worker = new System.Threading.Thread(() => Work(pdf, dir));
            worker.SetApartmentState(System.Threading.ApartmentState.MTA);
            worker.Start();
            worker.Join();
        }

        static void Work(string pdf, string dir)
        {
            uint code = 0;
            try
            {
                object file = Rt.CallStaticAsync(Rt.Winrt("Windows.Storage.StorageFile"), "GetFileFromPathAsync", pdf);
                object doc = Rt.CallStaticAsync(Rt.Winrt("Windows.Data.Pdf.PdfDocument"), "LoadFromFileAsync", file);
                int count = (int)(uint)Rt.Get(doc, "PageCount");
                const string runtime = ", System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089";
                MethodInfo asTask = Type.GetType("System.WindowsRuntimeSystemExtensions" + runtime)
                    .GetMethods().First(m => m.Name == "AsTask" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "IAsyncAction");
                MethodInfo asStream = Type.GetType("System.IO.WindowsRuntimeStreamExtensions" + runtime)
                    .GetMethods().First(m => m.Name == "AsStream" && m.GetParameters().Length == 1);
                var sizes = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    object p = Rt.Call(doc, "GetPage", (uint)i);
                    object size = Rt.Get(p, "Size"); // in 1/96 inch
                    double width = Convert.ToDouble(Rt.Get(size, "Width")), height = Convert.ToDouble(Rt.Get(size, "Height"));
                    object options = Activator.CreateInstance(Rt.Winrt("Windows.Data.Pdf.PdfPageRenderOptions"));
                    options.GetType().GetProperty("DestinationWidth").SetValue(options, (uint)Math.Min(5000, Math.Max(1, width * Dpi / 96)), null);
                    object ras = Activator.CreateInstance(Rt.Winrt("Windows.Storage.Streams.InMemoryRandomAccessStream"));
                    var task = (System.Threading.Tasks.Task)asTask.Invoke(null, new[] { Rt.Call(p, "RenderToStreamAsync", ras, options) });
                    task.Wait();
                    var stream = (Stream)asStream.Invoke(null, new[] { ras });
                    stream.Position = 0;
                    using (var fs = new FileStream(Path.Combine(dir, i + ".png"), FileMode.CreateNew)) stream.CopyTo(fs);
                    ((IDisposable)ras).Dispose();
                    ((IDisposable)p).Dispose();
                    sizes.Add((width * 72 / 96).ToString(CultureInfo.InvariantCulture) + " " + (height * 72 / 96).ToString(CultureInfo.InvariantCulture));
                }
                File.WriteAllLines(Path.Combine(dir, "pages.txt"), sizes.ToArray());
            }
            catch (Exception e)
            {
                code = 2;
                try { File.WriteAllText(Path.Combine(dir, "error.txt"), e.GetBaseException().Message.Trim()); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            TerminateProcess(GetCurrentProcess(), code);
        }
    }
}
