// Quick Look: Space on a selected file in File Explorer or on the desktop shows a preview, Space or Esc closes it.
// No keyboard hook: Space is a RegisterHotKey that exists only while a file list has the focus (never while renaming,
// searching or typing in the address bar).

extern alias pf;

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using MediaElement = pf::System.Windows.Controls.MediaElement;
using MediaState = pf::System.Windows.Controls.MediaState;
using Wmi = System.Windows.Media.Imaging;

namespace MacDock
{
    static class QuickLook
    {
        public const string Target = "macdock:quicklook";
        public static bool Enabled { get { return SetCfg.GetBool("quicklook", true); } }

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [StructLayout(LayoutKind.Sequential)] struct GuiInfo { public int cbSize, flags; public IntPtr active, focus, capture, menuOwner, moveSize, caret; public int l, t, r, b; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);

        sealed class Sink : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312) { Pressed(); return; } // WM_HOTKEY
                base.WndProc(ref m);
            }
        }

        static Sink sink;
        static System.Windows.Forms.Timer watch;
        static bool held;
        static QuickLookWindow window;

        public static void Start()
        {
            if (watch != null) return;
            sink = new Sink(); sink.CreateHandle(new CreateParams());
            watch = new System.Windows.Forms.Timer { Interval = 150 };
            watch.Tick += (s, e) => Update();
            watch.Start();
        }

        static void Update()
        {
            try
            {
                IntPtr fg;
                bool want = Enabled && InFileList(out fg);
                if (want == held) return;
                if (want) held = RegisterHotKey(sink.Handle, 1, 0x4000, 0x20); // MOD_NOREPEAT, Space
                else { UnregisterHotKey(sink.Handle, 1); held = false; }
            }
            catch (Exception ex) { Program.Log(ex); watch.Stop(); }
        }

        static string ClassOf(IntPtr h) { var s = new StringBuilder(80); GetClassName(h, s, s.Capacity); return s.ToString(); }

        static bool InFileList(out IntPtr fg)
        {
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            string top = ClassOf(fg);
            if (top != "CabinetWClass" && top != "Progman" && top != "WorkerW") return false;
            uint pid;
            var info = new GuiInfo(); info.cbSize = Marshal.SizeOf(typeof(GuiInfo));
            if (!GetGUIThreadInfo(GetWindowThreadProcessId(fg, out pid), ref info) || info.focus == IntPtr.Zero || info.menuOwner != IntPtr.Zero) return false;
            string cls = ClassOf(info.focus);
            if (cls != "DirectUIHWND" && cls != "SysListView32") return false;
            for (IntPtr h = GetParent(info.focus); h != IntPtr.Zero; h = GetParent(h))
                if (ClassOf(h) == "SHELLDLL_DefView") return true;
            return false;
        }

        static void Pressed()
        {
            try
            {
                IntPtr fg;
                if (!InFileList(out fg)) return;
                string path = SelectedPath(fg);
                if (path != null) { origin = Focused(); Show(path, picked); }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static List<string> picked;          // the whole Explorer selection, when more than one

        public static void Show(string path) { Show(path, null); }

        public static void Show(string path, List<string> together)
        {
            QuickLookWindow old = window != null && !window.IsDisposed && window.Visible ? window : null;
            Point from = origin.IsEmpty ? Cursor.Position : origin;
            origin = Point.Empty;
            if (string.IsNullOrEmpty(path)) { if (old != null) old.Close(); return; }
            window = new QuickLookWindow(path, together);
            window.From(old == null ? from : old.Origin, old != null);
            if (old != null) old.Leave(window);
            window.Show();
            window.Activate();
            WinUtil.Focus(window.Handle);
        }

        static Point origin;                 // where the next window grows from

        // the middle of the focused file in Explorer or on the desktop
        static Point Focused()
        {
            try
            {
                System.Windows.Rect r = System.Windows.Automation.AutomationElement.FocusedElement.Current.BoundingRectangle;
                if (!r.IsEmpty && r.Width < 900) return new Point((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
            }
            catch (Exception ex) { Program.Log(ex); }
            return Point.Empty;
        }

        // ---------- what is selected ----------
        [ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IComServices { [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object found); }
        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellBrowserWindow { [PreserveSig] int GetWindow(out IntPtr h); }

        static object Get(object o, string name, params object[] args) { return o.GetType().InvokeMember(name, BindingFlags.GetProperty | BindingFlags.InvokeMethod, null, o, args); }

        static string SelectedPath(IntPtr fg)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            object windows = Get(shell, "Windows");
            if (ClassOf(fg) != "CabinetWClass")
            {
                var by = new ParameterModifier(5); by[3] = true;
                var args = new object[] { 0, null, 8, 0, 1 }; // SWC_DESKTOP, SWFO_NEEDDISPATCH
                object desk = windows.GetType().InvokeMember("FindWindowSW", BindingFlags.InvokeMethod, null, windows, args, new[] { by }, null, null);
                return desk == null ? null : FirstSelected(desk);
            }
            IntPtr tab = FindWindowEx(fg, IntPtr.Zero, "ShellTabWindowClass", null); // the tab in front comes first
            int count = (int)Get(windows, "Count");
            for (int i = 0; i < count; i++)
            {
                object w = Get(windows, "Item", i);
                if (w == null || Convert.ToInt64(Get(w, "HWND")) != fg.ToInt64()) continue;
                if (tab != IntPtr.Zero)
                {
                    var services = w as IComServices;
                    Guid sid = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(IShellBrowserWindow).GUID; // SID_STopLevelBrowser
                    object browser; IntPtr own;
                    if (services == null || services.QueryService(ref sid, ref iid, out browser) != 0 || ((IShellBrowserWindow)browser).GetWindow(out own) != 0 || own != tab) continue;
                }
                return FirstSelected(w);
            }
            return null;
        }

        static string FirstSelected(object browser)
        {
            object items = Get(Get(browser, "Document"), "SelectedItems");
            picked = null;
            int count = (int)Get(items, "Count");
            if (count < 1) return null;
            if (count > 1 && QuickLookWindow.Tools)
            {
                picked = new List<string>();
                for (int i = 0; i < count && i < 500; i++)
                {
                    string one = Get(Get(items, "Item", i), "Path") as string;
                    if (one != null && (File.Exists(one) || Directory.Exists(one))) picked.Add(one);
                }
            }
            string path = Get(Get(items, "Item", 0), "Path") as string;
            return path != null && (File.Exists(path) || Directory.Exists(path)) ? path : null;
        }

        // An eye on a grey squircle, drawn in code.
        public static Bitmap AppIcon(int size)
        {
            var b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float m = size * 0.08f, w = size - 2 * m;
                var r = new RectangleF(m, m, w, w);
                using (GraphicsPath p = Layered.RoundedRect(r, w * 0.23f))
                using (var fill = new LinearGradientBrush(r, Color.FromArgb(150, 156, 168), Color.FromArgb(72, 76, 88), 90f)) g.FillPath(fill, p);
                float cx = size / 2f, cy = size / 2f, ew = w * 0.66f, eh = w * 0.38f;
                using (var pen = new Pen(Color.White, size * 0.045f) { LineJoin = LineJoin.Round })
                using (var eye = new GraphicsPath())
                {
                    eye.AddBezier(cx - ew / 2, cy, cx - ew / 5, cy - eh * 0.75f, cx + ew / 5, cy - eh * 0.75f, cx + ew / 2, cy);
                    eye.AddBezier(cx + ew / 2, cy, cx + ew / 5, cy + eh * 0.75f, cx - ew / 5, cy + eh * 0.75f, cx - ew / 2, cy);
                    g.DrawPath(pen, eye);
                }
                float pr = w * 0.11f;
                g.FillEllipse(Brushes.White, cx - pr, cy - pr, pr * 2, pr * 2);
            }
            return b;
        }
    }

    sealed partial class QuickLookWindow : MacWindow, ITouchGestures
    {
        static readonly string[] images = { ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp", ".heic", ".heif", ".avif", ".svg" };
        static readonly string[] videos = { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".webm", ".mpg", ".mpeg", ".3gp" };
        static readonly string[] sounds = { ".mp3", ".m4a", ".aac", ".wav", ".wma", ".flac", ".ogg", ".opus" };
        static readonly string[] texts = { ".txt", ".md", ".log", ".ini", ".cfg", ".csv", ".tsv", ".json", ".xml", ".yml", ".yaml", ".toml", ".cs", ".js", ".ts", ".jsx", ".tsx", ".py", ".java", ".c", ".h", ".cpp", ".hpp", ".rs", ".go", ".rb", ".php", ".html", ".htm", ".css", ".ps1", ".bat", ".cmd", ".sh", ".sql", ".srt", ".gitignore", ".reg" };

        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);

        string path;                         // changes only during a slideshow
        Bitmap picture;
        string info = "";
        // PDF
        readonly List<Bitmap> pages = new List<Bitmap>();
        float scroll;
        SmoothScroll smooth;
        bool gone;
        // text
        TextBox text;
        // media
        Panel stage;
        System.Windows.Interop.HwndSource host;
        MediaElement media;
        readonly System.Windows.Forms.Timer beat = new System.Windows.Forms.Timer { Interval = 100 };
        bool playing, seeking, hotPlay, isMedia, isVideo, isPdf, plain;
        double at, length;
        Rectangle playR, trackR, timeR;

        protected override double RestOpacity { get { return 0.98; } } // content stays true to the file

        public QuickLookWindow(string file, List<string> together = null) : base(QuickLook.Target)
        {
            path = file; chosen = together;
            Text = Path.GetFileName(file.TrimEnd('\\'));
            if (Text.Length == 0) Text = file;
            MinimumSize = new Size(P(420), P(300));
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            var want = new Size(P(640), P(440));
            string ext = Path.GetExtension(file).ToLowerInvariant();
            try
            {
                if (ext == ".svg") { info = "Loading…"; want = new Size(P(800), P(640)); LoadSvg(); }
                else if (Array.IndexOf(images, ext) >= 0)
                {
                    try { picture = (ext == ".gif" ? LoadAnimation(file) : null) ?? LoadPicture(file); }
                    catch (Exception) { problem = "Windows can't decode this image."; throw; }
                    float k = Math.Min(1f, Math.Min(wa.Width * 0.7f / picture.Width, wa.Height * 0.72f / picture.Height));
                    want = new Size((int)(picture.Width * k), (int)(picture.Height * k));
                }
                else if (ext == ".pdf") { isPdf = true; info = "Loading…"; want = new Size(P(720), (int)(wa.Height * 0.8)); LoadPdf(); }
                else if (Array.IndexOf(videos, ext) >= 0) { isMedia = isVideo = true; want = new Size(P(860), P(540)); }
                else if (Array.IndexOf(sounds, ext) >= 0) { isMedia = true; want = new Size(P(560), P(300)); }
                else if (Directory.Exists(file)) { want = new Size(P(620), P(520)); ListFolder(); }
                else if (Array.IndexOf(texts, ext) >= 0 || ext.Length == 0) { LoadText(); want = new Size(P(760), P(560)); }
                else if (ext == ".zip" || ext == ".jar" || ext == ".apk" || ext == ".nupkg") { ListZip(); want = new Size(P(660), P(520)); }
                else if (ext == ".7z" || ext == ".rar" || ext == ".tar" || ext == ".gz" || ext == ".tgz") { want = new Size(P(660), P(520)); ListArchive(); }
                else
                {
                    Guid viewer = HandlerFor(ext);
                    if (viewer != Guid.Empty) { BuildHandler(viewer); want = new Size(P(820), (int)(wa.Height * 0.8)); }
                    else if (Array.IndexOf(documents, ext) >= 0) { ShowDocument(ext); want = new Size(P(760), P(600)); }
                    else plain = true;
                }
            }
            catch (Exception ex) { Program.Log(ex); picture = null; isMedia = isPdf = false; plain = true; }
            if (plain) Describe();
            if (plain && problem != null) info = problem + "\n" + info;
            ClientSize = new Size(Math.Min(Math.Max(want.Width, P(420)), wa.Width - P(40)), Math.Min(Math.Max(want.Height, P(300)) + P(40), wa.Height - P(60)));
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            if (isMedia) BuildMedia();
            InitTools();
            Arrange();
        }

        // centred once the window has its final size on this screen
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(Width, wa.Width), Math.Min(Height, wa.Height));
            Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string ids);

        static Bitmap LoadPicture(string file, double max = 2560)
        {
            using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                // Windows' codecs (WIC): also reads WebP and HEIC when their extensions are installed.
                Wmi.BitmapDecoder d = Wmi.BitmapDecoder.Create(s, Wmi.BitmapCreateOptions.IgnoreColorProfile, Wmi.BitmapCacheOption.OnLoad);
                Wmi.BitmapSource f = d.Frames[0];
                int turn = 0;
                try
                {
                    var meta = f.Metadata as Wmi.BitmapMetadata;
                    object o = meta == null ? null : meta.GetQuery("System.Photo.Orientation");
                    int v = o == null ? 1 : Convert.ToInt32(o);
                    turn = v == 3 ? 180 : v == 6 ? 90 : v == 8 ? 270 : 0;
                }
                catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                double k = Math.Min(1.0, max / Math.Max(f.PixelWidth, f.PixelHeight));
                if (k < 1) f = new Wmi.TransformedBitmap(f, new System.Windows.Media.ScaleTransform(k, k));
                var c = new Wmi.FormatConvertedBitmap(f, System.Windows.Media.PixelFormats.Pbgra32, null, 0);
                var b = new Bitmap(c.PixelWidth, c.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var bits = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, b.PixelFormat);
                try { c.CopyPixels(System.Windows.Int32Rect.Empty, bits.Scan0, bits.Stride * b.Height, bits.Stride); }
                finally { b.UnlockBits(bits); }
                if (turn != 0) b.RotateFlip(turn == 90 ? RotateFlipType.Rotate90FlipNone : turn == 180 ? RotateFlipType.Rotate180FlipNone : RotateFlipType.Rotate270FlipNone);
                return b;
            }
        }

        void LoadText()
        {
            var buf = new char[200000];
            int n;
            using (var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, true)) n = r.ReadBlock(buf, 0, buf.Length);
            var s = new string(buf, 0, n);
            if (s.IndexOf('\0') >= 0) { plain = true; return; } // a binary file
            ShowText(s);
        }

        void ShowText(string s)
        {
            text = new TextBox { Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.None, WordWrap = true, TabStop = false };
            text.Font = (Font)Typography.Body().Clone();
            text.Text = s.Replace("\r\n", "\n").Replace("\n", "\r\n");
            text.Select(0, 0);
            Reskin();
            Controls.Add(text);
            textBar = Scroller(() => LineCount() * LineHeight(), () => text.Height, () => TopLine() * LineHeight(), v => ScrollText(v / LineHeight() - TopLine()));
        }

        OverlayScrollbar textBar;
        SmoothScroll textSmooth; float textAt;
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        int LineHeight() { return Math.Max(1, TextRenderer.MeasureText("Ag", text.Font).Height); }
        int LineCount() { return (int)SendMessage(text.Handle, 0xBA, IntPtr.Zero, IntPtr.Zero); }    // EM_GETLINECOUNT
        int TopLine() { return (int)SendMessage(text.Handle, 0xCE, IntPtr.Zero, IntPtr.Zero); }      // EM_GETFIRSTVISIBLELINE
        void ScrollText(int lines) { SendMessage(text.Handle, 0xB6, IntPtr.Zero, (IntPtr)lines); }   // EM_LINESCROLL

        protected override void Reskin()
        {
            if (text == null) return;
            text.BackColor = Back; text.ForeColor = Ink;
            try { SetWindowTheme(text.Handle, Theme.Light ? "Explorer" : "DarkMode_Explorer", null); } catch (Exception ex) { Program.Log(ex); }
        }

        void LoadPdf()
        {
            var t = new Thread(() =>
            {
                try
                {
                    PdfPages.Render(path, (bmp, w, h, i, count) =>
                    {
                        if (gone || i >= 30) return;
                        var copy = new Bitmap(bmp);
                        Post(() => { pages.Add(copy); info = ""; Invalidate(); }, copy);
                    });
                }
                catch (Exception ex) { Program.Log(ex); Post(() => { info = "This PDF can't be previewed."; Invalidate(); }, null); }
            }) { IsBackground = true };
            t.Start();
        }

        void Post(Action a, IDisposable orElse)
        {
            for (int i = 0; i < 100 && !IsHandleCreated && !gone; i++) Thread.Sleep(20);
            try { if (!gone && IsHandleCreated) { BeginInvoke((Action)(() => { if (!gone) a(); else if (orElse != null) orElse.Dispose(); })); return; } }
            catch (Exception ex) { Program.Log(ex); }
            if (orElse != null) orElse.Dispose();
        }

        void Describe()
        {
            try
            {
                if (Directory.Exists(path)) info = "Folder\n" + Directory.GetLastWriteTime(path).ToString("g");
                else
                {
                    var f = new FileInfo(path);
                    info = SizeText(f.Length) + "\n" + f.LastWriteTime.ToString("g");
                }
                // the shell's thumbnail where the file type has one, else its icon
                using (Bitmap raw = ShellIcons.Thumbnail(path, 512)) if (raw != null) picture = new Bitmap(raw);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // ---------- video and audio ----------
        void BuildMedia()
        {
            stage = new Panel { BackColor = Color.Black, Visible = isVideo };
            Controls.Add(stage);
            media = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Volume = 0.8 };
            media.MediaOpened += (s, e) => { length = media.NaturalDuration.HasTimeSpan ? media.NaturalDuration.TimeSpan.TotalSeconds : 0; Invalidate(); };
            media.MediaEnded += (s, e) => { playing = false; media.Pause(); Invalidate(); };
            media.MediaFailed += (s, e) => { Program.Log("Quick Look media: " + e.ErrorException.Message); info = "Windows can't play this " + (isVideo ? "video" : "audio") + ".\nIts format or codec isn't supported."; playing = false; stage.Visible = false; Invalidate(); };
            beat.Tick += (s, e) => { if (!seeking) at = media.Position.TotalSeconds; Invalidate(new Rectangle(0, ClientSize.Height - P(56), ClientSize.Width, P(56))); };
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (sheet != null) StartHandler();
            if (media == null) return;
            try
            {
                var p = new System.Windows.Interop.HwndSourceParameters("QuickLookMedia") { ParentWindow = stage.Handle, WindowStyle = 0x40000000 | 0x10000000, Width = Math.Max(1, stage.Width), Height = Math.Max(1, stage.Height) };
                host = new System.Windows.Interop.HwndSource(p);
                // a click on the picture must not take the keyboard, or Space and Esc would stop working
                host.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) => { if (msg == 0x21) { handled = true; return (IntPtr)3; } return IntPtr.Zero; });
                host.RootVisual = media;
                PlayMedia();
            }
            catch (Exception ex) { Program.Log(ex); info = "This file can't be played."; }
        }

        void TogglePlay()
        {
            if (media == null) return;
            if (playing) media.Pause();
            else { if (length > 0 && at >= length - 0.2) media.Position = TimeSpan.Zero; media.Play(); }
            playing = !playing; Invalidate();
        }

        void Seek(int x)
        {
            if (length <= 0 || trackR.Width <= 0) return;
            at = length * Math.Max(0, Math.Min(1, (x - trackR.X) / (double)trackR.Width));
            media.Position = TimeSpan.FromSeconds(at); Invalidate();
        }

        protected override void Arrange()
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            SizeHandler();
            if (text != null) text.SetBounds(P(14), Strip, Math.Max(10, w - P(28)), Math.Max(10, h - Strip - P(10)));
            if (textBar != null) Place(textBar, new Rectangle(0, Strip, w - P(2), h - Strip - P(4)));
            playR = new Rectangle(P(14), h - P(44), P(32), P(32));
            timeR = new Rectangle(w - P(120), h - P(44), P(106), P(32));
            trackR = new Rectangle(playR.Right + P(20), h - P(30), Math.Max(10, timeR.X - playR.Right - P(32)), P(4));
            if (stage != null) stage.SetBounds(0, Strip, w, Math.Max(1, h - Strip - P(56) - SubBand));
            if (index != null) index.SetBounds(0, Strip, w, Math.Max(1, h - Strip));
            if (host != null) NativeMethodsMove(host.Handle, stage.Width, stage.Height);
            ClampScroll();
        }

        [DllImport("user32.dll", EntryPoint = "MoveWindow")] static extern bool NativeMethodsMove(IntPtr h, int x, int y, int w, int hh, bool repaint);
        static void NativeMethodsMove(IntPtr h, int w, int hh) { NativeMethodsMove(h, 0, 0, w, hh, true); }

        // ---------- keys and mouse ----------
        int Strip { get { return P(40); } }
        readonly Rectangle[] tools = new Rectangle[3];     // full screen, rotate, open with
        bool full;
        Rectangle before;
        int hotTool = -1;

        string OpenLabel
        {
            get
            {
                if (openLabel != null) return openLabel;
                var s = new StringBuilder(260); uint n = 260;
                string ext = Path.GetExtension(path);
                openLabel = ext.Length > 0 && AssocQueryString(0, 4, ext, null, s, ref n) == 0 && s.Length > 0 ? "Open with " + s : "Open"; // ASSOCSTR_FRIENDLYAPPNAME
                return openLabel;
            }
        }
        string openLabel;

        bool CanRotate { get { return picture != null && frames == null && !plain && !isPdf && !isMedia; } }

        void Tool(int i)
        {
            if (i == 0)
            {
                full = !full;
                Rectangle to = full ? Screen.FromControl(this).Bounds : before;
                Action change = () =>
                {
                    if (full) { before = Bounds; FormBorderStyle = FormBorderStyle.None; Bounds = to; }
                    else { FormBorderStyle = FormBorderStyle.Sizable; Bounds = before; }
                    Arrange(); Invalidate(); Update();
                };
                if (isMedia || sheet != null || Motion.Scale <= 0 || !Genie.Zoom(Handle, change, to)) change(); // a still picture can't stand in for a playing one
            }
            else if (i == 1 && CanRotate && !marking) Turn(false);
            else if (i == 2) OpenIt();
        }

        void OpenIt()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); Close(); }
            catch (Exception ex) { Program.Log(ex); }
        }

        void PaintStrip(Graphics g)
        {
            int w = ClientSize.Width;
            using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, 0, 0, w, Strip);
            string label = OpenLabel;
            int wide = Math.Min(w - P(Tools ? 272 : 110), TextRenderer.MeasureText(label, Typography.Secondary()).Width + P(20));
            tools[0] = new Rectangle(P(10), P(6), P(32), P(28));
            tools[1] = CanRotate ? new Rectangle(P(46), P(6), P(32), P(28)) : Rectangle.Empty;
            tools[2] = new Rectangle(w - wide - P(10), P(6), wide, P(28));
            for (int i = 0; i < 3; i++)
            {
                if (tools[i].IsEmpty) continue;
                using (GraphicsPath p = Round(tools[i], P(8)))
                using (var b = new SolidBrush(Color.FromArgb(i == 2 ? 22 : 0, Theme.Light ? Color.Black : Color.White))) g.FillPath(b, p);
            }
            using (var pen = new Pen(Ink, 1.5f * S) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                Rectangle f = tools[0];
                float cx = f.X + f.Width / 2f, cy = f.Y + f.Height / 2f, u = P(1);
                g.DrawLines(pen, new[] { new PointF(cx + 2 * u, cy - 7 * u), new PointF(cx + 7 * u, cy - 7 * u), new PointF(cx + 7 * u, cy - 2 * u) });
                g.DrawLines(pen, new[] { new PointF(cx - 7 * u, cy + 2 * u), new PointF(cx - 7 * u, cy + 7 * u), new PointF(cx - 2 * u, cy + 7 * u) });
                g.DrawLine(pen, cx + 7 * u, cy - 7 * u, cx + 2 * u, cy - 2 * u); g.DrawLine(pen, cx - 7 * u, cy + 7 * u, cx - 2 * u, cy + 2 * u);
                if (CanRotate)
                {
                    cx = tools[1].X + tools[1].Width / 2f;
                    g.DrawRectangle(pen, cx - 6 * u, cy - u, 9 * u, 8 * u);
                    g.DrawArc(pen, cx - 5 * u, cy - 8 * u, 11 * u, 11 * u, 210, 150);
                    g.DrawLines(pen, new[] { new PointF(cx - 6 * u, cy - 7 * u), new PointF(cx - 4 * u, cy - 4 * u), new PointF(cx - u, cy - 6 * u) });
                }
                PaintExtra(g, pen);
            }
            Say(g, label, new Rectangle(tools[2].X, tools[2].Y + P(5), tools[2].Width, tools[2].Height - P(5)), Typography.Secondary(), Ink);
        }

        float zoom = 1; PointF pan; Point grab; bool panning;

        // the next or previous item of the same folder, in name order
        void Step(int by)
        {
            try
            {
                List<string> all = Siblings(), keep = chosen;
                int at = all.FindIndex(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                if (at < 0 || all.Count < 2) return;
                string next = all[(at + by + all.Count) % all.Count];
                BeginInvoke((Action)(() => QuickLook.Show(next, keep)));
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (ToolKeys(keyData)) return true;
            if (keyData == Keys.Left || !isPdf && keyData == Keys.Up) { Step(-1); return true; }
            if (keyData == Keys.Right || !isPdf && keyData == Keys.Down) { Step(1); return true; }
            if (keyData == Keys.Space || keyData == Keys.Escape) { Close(); return true; }
            if (keyData == Keys.Enter) { OpenIt(); return true; }
            if (keyData == (Keys.Control | Keys.R)) { Tool(1); return true; }
            if (keyData == Keys.F11 || keyData == (Keys.Alt | Keys.Space)) { Tool(0); return true; }
            if (isMedia && (keyData == Keys.K)) { TogglePlay(); return true; }
            if (isPdf && (keyData == Keys.Down || keyData == Keys.Up || keyData == Keys.PageDown || keyData == Keys.PageUp))
            {
                int step = keyData == Keys.Down || keyData == Keys.Up ? P(60) : ClientSize.Height - P(40);
                scroll += keyData == Keys.Down || keyData == Keys.PageDown ? step : -step; ClampScroll(); Invalidate(); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (text != null && textBar != null)
            {
                // A native text box moves in whole lines: the shared glide eases the lines past (it cannot stretch).
                if (textSmooth == null) textSmooth = new SmoothScroll(this, () => textAt, v =>
                {
                    textAt = Math.Max(0, Math.Min(Math.Max(0, LineCount() * LineHeight() - text.Height), v));
                    ScrollText((int)Math.Round(textAt / LineHeight()) - TopLine());
                }, () => LineCount() * LineHeight() - text.Height, () => text.Height, () => { textBar.Poke(); textBar.Sync(); });
                if (!textSmooth.Active) textAt = TopLine() * LineHeight();
                textSmooth.Wheel(e.Delta, 3 * LineHeight() / 120f);
                return;
            }
            if (!marking && !isPdf && picture != null && !plain && (ModifierKeys & Keys.Control) != 0)
            {
                if (SetCfg.GetBool("gesture-zoom", true)) PinchWheel(e.Delta, e.Location);
                return;
            }
            if (PanBy(0, e.Delta * S * 0.8f)) return;
            if (!isPdf || marking) return;
            (smooth ?? (smooth = new SmoothScroll(this, () => scroll, v => scroll = v, () =>
            {
                float all = P(16);
                foreach (Bitmap p in pages) all += PageHeight(p) + P(12);
                return all - ClientSize.Height;
            }, () => ClientSize.Height, Invalidate))).Wheel(e.Delta, S * 0.8f);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            for (int i = 0; i < 3; i++) if (e.Button == MouseButtons.Left && tools[i].Contains(e.Location)) { Tool(i); return; }
            for (int i = 0; i < 5; i++) if (e.Button == MouseButtons.Left && extra[i].Contains(e.Location)) { clicked = i; return; }
            if (marking) { if (e.Button == MouseButtons.Left) MarkDown(e.Location); return; }
            if (isMedia && e.Button == MouseButtons.Left && WaveDown(e.Location)) return;
            if (tools2 && e.Button == MouseButtons.Right) { rightDown = true; return; }
            if (Side > 0 && e.X < Side)
            {
                for (int i = Math.Max(0, PageNow() - 2); i < pages.Count; i++) if (ThumbAt(i).Contains(e.Location)) { scroll = PageTop(i); ClampScroll(); Invalidate(); break; }
                return;
            }
            if (zoom > 1 && e.Button == MouseButtons.Left) { panning = true; grab = e.Location; return; }
            if (!isMedia || e.Button != MouseButtons.Left) return;
            if (playR.Contains(e.Location)) TogglePlay();
            else if (Rectangle.Inflate(trackR, P(10), P(14)).Contains(e.Location)) { seeking = true; Seek(e.X); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (drawing) { MarkMove(e.Location); return; }
            if (trimDrag >= 0) { WaveMove(e.Location); return; }
            int more = Array.FindIndex(extra, t => t.Contains(e.Location));
            if (more != hotExtra) { hotExtra = more; Invalidate(new Rectangle(0, 0, ClientSize.Width, Strip)); }
            if (panning) { pan = Clamped(new PointF(pan.X + e.X - grab.X, pan.Y + e.Y - grab.Y), zoom); grab = e.Location; Invalidate(); return; }
            if (seeking) { Seek(e.X); return; }
            int over = Array.FindIndex(tools, t => t.Contains(e.Location));
            if (over != hotTool) { hotTool = over; Invalidate(new Rectangle(0, 0, ClientSize.Width, Strip)); }
            bool hot = isMedia && playR.Contains(e.Location);
            if (hot != hotPlay) { hotPlay = hot; Invalidate(playR); }
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e);
            if (clicked >= 0) { int i = clicked; clicked = -1; if (extra[i].Contains(e.Location)) ExtraClick(i); return; }
            if (rightDown && e.Button == MouseButtons.Right) { rightDown = false; RightClicked(e.Location); return; }
            MarkUp(); trimDrag = -1; if (panning) { panning = false; Invalidate(); } if (seeking) { seeking = false; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hotPlay || hotTool >= 0 || hotExtra >= 0) { hotPlay = false; hotTool = hotExtra = -1; Invalidate(); } }

        // ---------- painting ----------
        float PageHeight(Bitmap p) { return (ClientSize.Width - Side - P(32)) * (float)p.Height / p.Width; }

        void ClampScroll()
        {
            float all = P(16);
            foreach (Bitmap p in pages) all += PageHeight(p) + P(12);
            scroll = Math.Max(0, Math.Min(scroll, all - ClientSize.Height));
        }

        static void Fit(Graphics g, Image img, RectangleF area, bool grow)
        {
            float k = Math.Min(area.Width / img.Width, area.Height / img.Height);
            if (!grow) k = Math.Min(1, k);
            float w = img.Width * k, h = img.Height * k;
            g.DrawImage(img, area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
        }

        void Say(Graphics g, string s, Rectangle r, Font f, Color c)
        {
            TextRenderer.DrawText(g, Typography.Safe(s), f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            int w = ClientSize.Width, h = ClientSize.Height;
            Color soft = Theme.Light ? Color.FromArgb(110, 110, 116) : Color.FromArgb(160, 160, 166);
            if (isPdf && !marking)
            {
                float y = Strip + P(8) - scroll;
                foreach (Bitmap p in pages)
                {
                    float ph = PageHeight(p);
                    if (y + ph > 0 && y < h) g.DrawImage(p, Side + P(16), y, w - Side - P(32), ph);
                    y += ph + P(12);
                }
                if (info.Length > 0) Say(g, info, new Rectangle(P(16), h / 2 - P(12), w - P(32), P(40)), Typography.Body(), soft);
                PaintHits(g);
                PaintPdfTools(g);
            }
            else if (plain)
            {
                if (picture != null) Fit(g, picture, new RectangleF(P(20), Strip, w - P(40), Math.Max(10, h - Strip - P(120))), false);
                Say(g, Text, new Rectangle(P(20), h - P(108), w - P(40), P(26)), Typography.Heading(), Ink);
                Say(g, info, new Rectangle(P(20), h - P(76), w - P(40), P(60)), Typography.Secondary(), soft);
            }
            else if (marking) { g.DrawImage(picture, PictureRect()); PaintMarkup(g); }
            else if (picture != null) PaintPicture(g);
            else if (isMedia)
            {
                bool wave = !isVideo && peaks != null && info.Length == 0;
                if (wave) PaintWave(g);
                if (!isVideo || info.Length > 0) Say(g, info.Length > 0 ? info : Text, new Rectangle(P(24), wave ? Strip + P(8) : (h - P(56)) / 2 - P(12), w - P(wave && trimming ? 250 : 48), wave ? P(28) : P(48)), Typography.Heading(), Ink);
                // transport bar
                float cx = playR.X + playR.Width / 2f, cy = playR.Y + playR.Height / 2f, u = P(7);
                using (var ink = new SolidBrush(Ink))
                {
                    if (playing) { g.FillRectangle(ink, cx - u * 0.8f, cy - u, u * 0.55f, u * 2); g.FillRectangle(ink, cx + u * 0.25f, cy - u, u * 0.55f, u * 2); }
                    else g.FillPolygon(ink, new[] { new PointF(cx - u * 0.6f, cy - u), new PointF(cx + u, cy), new PointF(cx - u * 0.6f, cy + u) });
                }
                double v = length > 0 ? at / length : 0;
                Color rest = Theme.Light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
                using (GraphicsPath p = Round(trackR, trackR.Height / 2f)) using (var b = new SolidBrush(rest)) g.FillPath(b, p);
                using (GraphicsPath p = Round(new RectangleF(trackR.X, trackR.Y, Math.Max(trackR.Height, (float)(trackR.Width * v)), trackR.Height), trackR.Height / 2f)) using (var b = new SolidBrush(Accent)) g.FillPath(b, p);
                SliderKnob.Draw(g, trackR, v, seeking, S, Accent, rest, this, () => Invalidate());
                Say(g, Clock(at) + " / " + Clock(length), new Rectangle(timeR.X, timeR.Y + P(7), timeR.Width, timeR.Height - P(7)), Typography.Secondary(), soft);
            }
            else if (!isPdf && info.Length > 0) Say(g, info, new Rectangle(P(16), h / 2 - P(12), w - P(32), P(40)), Typography.Body(), soft);
            PaintSubs(g);
            PaintStrip(g);
            if (hotTool >= 0 && !tools[hotTool].IsEmpty) PaintHover(g, "t" + hotTool, tools[hotTool]);
            else if (hotExtra >= 0 && !extra[hotExtra].IsEmpty) PaintHover(g, "x" + hotExtra, extra[hotExtra]);
            else PaintHover(g, hotPlay && isMedia ? "play" : null, playR);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        static string Clock(double s)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, s));
            return t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00") : t.Minutes + ":" + t.Seconds.ToString("00");
        }

        // ---------- leaving ----------
        void StopMedia()
        {
            beat.Stop();
            if (media != null) try { media.Stop(); media.Close(); } catch (Exception ex) { Program.Log(ex); }
            playing = false;
        }

        protected override void OnLeaving() { if (media != null) try { media.Pause(); } catch (Exception ex) { Program.Log(ex); } }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            gone = true;
            StopMedia(); beat.Dispose();
            StopExtras();
            StopTools();
            StopHandler();
            if (host != null) { host.Dispose(); host = null; }
            base.OnFormClosed(e);
            if (picture != null) picture.Dispose();
            foreach (Bitmap p in pages) p.Dispose();
            pages.Clear();
            if (text != null && text.Font != null) text.Font.Dispose();
        }
    }
}
