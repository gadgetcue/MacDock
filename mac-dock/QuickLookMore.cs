// Quick Look for everything else: Windows' own preview handlers (Office, RTF, mail and whatever else is registered),
// archive listings and folder contents. Handlers always run in Windows' surrogate process (prevhost), never in the dock.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class QuickLookWindow
    {
        const string HandlerKey = "{8895b1c6-b41f-4c1e-a562-0d564250836f}"; // IPreviewHandler

        [StructLayout(LayoutKind.Sequential)] struct PRect { public int Left, Top, Right, Bottom; }
        [ComImport, Guid("8895b1c6-b41f-4c1e-a562-0d564250836f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPreviewHandler
        {
            void SetWindow(IntPtr hwnd, ref PRect rect);
            void SetRect(ref PRect rect);
            void DoPreview();
            void Unload();
        }
        [ComImport, Guid("b7d14566-0509-4cce-a71f-0a554233bd9b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IInitializeWithFile { void Initialize([MarshalAs(UnmanagedType.LPWStr)] string path, uint mode); }
        [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IInitializeWithStream { void Initialize(IStream stream, uint mode); }
        [ComImport, Guid("7f73be3f-fb79-493c-a6c7-7ee14e245841"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IInitializeWithItem { void Initialize([MarshalAs(UnmanagedType.IUnknown)] object item, uint mode); }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int AssocQueryString(int flags, int str, string assoc, string extra, StringBuilder found, ref uint length);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int SHCreateStreamOnFileEx(string path, uint mode, uint attributes, bool create, IntPtr template, out IStream stream);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object item);
        [DllImport("ole32.dll")] static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object made);

        static Guid HandlerFor(string ext)
        {
            if (ext.Length == 0) return Guid.Empty;
            var s = new StringBuilder(64); uint n = 64;
            Guid id;
            return AssocQueryString(0, 16, ext, HandlerKey, s, ref n) == 0 && Guid.TryParse(s.ToString(), out id) ? id : Guid.Empty; // ASSOCSTR_SHELLEXTENSION
        }

        // The handler lives on its own thread, so a slow or stuck one never holds the dock up.
        Guid handlerId;
        Panel sheet;
        Control onHandler;                  // an invisible control that owns the handler's thread
        IPreviewHandler handler;
        Size sheetSize;
        System.Windows.Forms.Timer keys;
        bool keysHeld;

        void BuildHandler(Guid id)
        {
            handlerId = id;
            sheet = new Panel { BackColor = Color.White };
            Controls.Add(sheet);
        }

        void StartHandler()
        {
            IntPtr host = sheet.Handle;
            sheetSize = sheet.Size;
            var thread = new Thread(() =>
            {
                Control pump = null;
                try
                {
                    pump = new Control(); pump.CreateControl(); IntPtr made = pump.Handle;
                    Guid cls = handlerId, unknown = new Guid("00000000-0000-0000-C000-000000000046");
                    object o;
                    Marshal.ThrowExceptionForHR(CoCreateInstance(ref cls, IntPtr.Zero, 4, ref unknown, out o)); // CLSCTX_LOCAL_SERVER only
                    Initialize(o);
                    var h = (IPreviewHandler)o;
                    if (gone) return;
                    var r = new PRect { Right = sheetSize.Width, Bottom = sheetSize.Height };
                    h.SetWindow(host, ref r);
                    h.DoPreview();
                    h.SetRect(ref r);
                    handler = h; onHandler = pump;
                    if (gone) { Unload(); return; }
                    Post(() => { Activate(); Focus(); }, null);
                    Application.Run();
                }
                catch (Exception ex)
                {
                    Program.Log("Quick Look handler: " + ex.Message);
                    Post(() => { sheet.Visible = false; plain = true; Describe(); Invalidate(); }, null);
                }
                finally { if (pump != null) pump.Dispose(); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            // Space and Esc must close even after a click has put the keyboard inside the handler's own window.
            keys = new System.Windows.Forms.Timer { Interval = 150 };
            keys.Tick += (s, e) => HoldKeys(Native.GetForegroundWindow() == Handle);
            keys.Start();
        }

        void Initialize(object o)
        {
            var stream = o as IInitializeWithStream;
            if (stream != null)
            {
                IStream s;
                Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(path, 0x40, 0, false, IntPtr.Zero, out s)); // read, share everything
                stream.Initialize(s, 0); return;
            }
            var file = o as IInitializeWithFile;
            if (file != null) { file.Initialize(path, 0); return; }
            var item = o as IInitializeWithItem;
            if (item == null) throw new NotSupportedException("the handler takes no file");
            Guid iid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"); object shellItem; // IShellItem
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out shellItem));
            item.Initialize(shellItem, 0);
        }

        void SizeHandler()
        {
            if (sheet == null) return;
            sheet.SetBounds(0, Strip, ClientSize.Width, Math.Max(1, ClientSize.Height - Strip));
            sheetSize = sheet.Size;
            Control on = onHandler;
            if (on == null) return;
            try { on.BeginInvoke((Action)(() => { var r = new PRect { Right = sheetSize.Width, Bottom = sheetSize.Height }; if (handler != null) handler.SetRect(ref r); })); }
            catch (Exception ex) { Program.Log(ex); }
        }

        void Unload()
        {
            IPreviewHandler h = handler; handler = null;
            if (h == null) return;
            try { h.Unload(); Marshal.FinalReleaseComObject(h); } catch (Exception ex) { Program.Log(ex); }
        }

        void StopHandler()
        {
            if (keys != null) { keys.Dispose(); keys = null; HoldKeys(false); }
            Control on = onHandler; onHandler = null;
            if (on != null) try { on.BeginInvoke((Action)(() => { Unload(); Application.ExitThread(); })); } catch (Exception ex) { Program.Log(ex); }
        }

        void HoldKeys(bool want)
        {
            if (want == keysHeld || !IsHandleCreated) return;
            keysHeld = want;
            if (want) { Native.RegisterHotKey(Handle, 2, 0x4000, 0x20); Native.RegisterHotKey(Handle, 3, 0x4000, 0x1B); }
            else { Native.UnregisterHotKey(Handle, 2); Native.UnregisterHotKey(Handle, 3); }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) { Close(); return; }
            if (m.Msg == 0x020E && PanBy(-(short)((long)m.WParam >> 16) * S * 0.8f, 0)) return; // sideways two-finger scroll
            base.WndProc(ref m);
        }

        // ---------- archives and folders: a list in the text view ----------
        static string SizeText(double b)
        {
            string unit = "bytes";
            foreach (string u in new[] { "KB", "MB", "GB", "TB" }) { if (b < 1024) break; b /= 1024; unit = u; }
            return b.ToString(unit == "bytes" ? "0" : "0.#") + " " + unit;
        }

        void ListZip()
        {
            var s = new StringBuilder();
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var zip = new ZipArchive(f, ZipArchiveMode.Read))
            {
                s.AppendLine(zip.Entries.Count + " items, " + SizeText(zip.Entries.Sum(e => (double)e.Length)) + " unpacked").AppendLine();
                foreach (ZipArchiveEntry e in zip.Entries.Take(2000))
                    s.AppendLine(e.FullName + (e.FullName.EndsWith("/") ? "" : "    " + SizeText(e.Length)));
                if (zip.Entries.Count > 2000) s.AppendLine("…");
            }
            ShowText(s.ToString());
        }

        // RAR, 7z, TAR and the like: Windows' own shell can open them; the top level is listed.
        void ListArchive()
        {
            Type t = Type.GetTypeFromProgID("Shell.Application");
            object shell = Activator.CreateInstance(t);
            object folder = t.InvokeMember("NameSpace", BindingFlags.InvokeMethod, null, shell, new object[] { path });
            if (folder == null) { plain = true; return; }
            object items = folder.GetType().InvokeMember("Items", BindingFlags.InvokeMethod, null, folder, null);
            var s = new StringBuilder();
            int n = 0;
            foreach (object item in (System.Collections.IEnumerable)items)
            {
                s.AppendLine((string)item.GetType().InvokeMember("Name", BindingFlags.GetProperty, null, item, null));
                if (++n >= 2000) { s.AppendLine("…"); break; }
            }
            if (n == 0) { plain = true; return; }
            ShowText(s.ToString());
        }

        void ListFolder()
        {
            var dir = new DirectoryInfo(path);
            var s = new StringBuilder();
            int n = 0;
            foreach (FileSystemInfo i in dir.EnumerateFileSystemInfos())
            {
                var f = i as FileInfo;
                s.AppendLine(f == null ? "▸ " + i.Name : i.Name + "    " + SizeText(f.Length));
                if (++n >= 1000) { s.AppendLine("…"); break; }
            }
            string list = s.ToString();
            ShowText("Calculating size…\n\n" + list);
            var worker = new Thread(() =>
            {
                double total = 0; int files = 0;
                var todo = new Stack<DirectoryInfo>(); todo.Push(dir);
                var spent = System.Diagnostics.Stopwatch.StartNew();
                while (todo.Count > 0 && !gone && spent.Elapsed.TotalSeconds < 20)
                {
                    try
                    {
                        foreach (FileSystemInfo i in todo.Pop().EnumerateFileSystemInfos())
                        {
                            var f = i as FileInfo;
                            if (f != null) { total += f.Length; files++; }
                            else if ((i.Attributes & FileAttributes.ReparsePoint) == 0) todo.Push((DirectoryInfo)i);
                        }
                    }
                    catch (Exception) { } // a folder we may not read is left out
                }
                string head = (todo.Count > 0 ? "More than " : "") + SizeText(total) + " in " + files + " files";
                Post(() => { if (text != null) { text.Text = Windows(head + "\n\n" + list); text.Select(0, 0); } }, null);
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }

        // ---------- documents on a PC with no Office viewer: their text, read straight from the file ----------
        static readonly string[] documents = { ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".rtf", ".eml" };

        void ShowDocument(string ext)
        {
            if (ext == ".eml") { LoadText(); return; }
            if (ext == ".rtf")
            {
                if (new FileInfo(path).Length > 4000000) { plain = true; return; }
                using (var rich = new RichTextBox()) { rich.Rtf = File.ReadAllText(path); ShowText(Windows(rich.Text)); }
                return;
            }
            var s = new StringBuilder();
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var zip = new ZipArchive(f, ZipArchiveMode.Read))
            {
                IEnumerable<ZipArchiveEntry> parts = zip.Entries.Where(e => e.FullName == "word/document.xml" || e.FullName == "xl/sharedStrings.xml" || e.FullName == "content.xml"
                    || e.FullName.StartsWith("ppt/slides/slide") && e.FullName.EndsWith(".xml")).OrderBy(e => e.FullName.Length).ThenBy(e => e.FullName);
                foreach (ZipArchiveEntry e in parts)
                {
                    if (e.Length > 20000000) continue;
                    using (var r = System.Xml.XmlReader.Create(e.Open()))
                        while (s.Length < 200000 && r.Read())
                        {
                            if (r.NodeType == System.Xml.XmlNodeType.Text || r.NodeType == System.Xml.XmlNodeType.SignificantWhitespace) s.Append(r.Value);
                            else if (r.NodeType == System.Xml.XmlNodeType.EndElement && (r.LocalName == "p" || r.LocalName == "si" || r.LocalName == "h")) s.Append('\n');
                        }
                    s.Append('\n');
                }
            }
            if (s.ToString().Trim().Length == 0) { plain = true; return; }
            ShowText(Windows(s.ToString()));
        }

        static string Windows(string s) { return s.Replace("\r\n", "\n").Replace("\n", "\r\n"); }
    }
}
