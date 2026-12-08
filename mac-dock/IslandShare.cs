// Recent screenshots card (click for actions, drag sideways into any app) and Nearby share through the Windows share
// sheet (IDataTransferManagerInterop, the documented way for a desktop app). Switches: island-shotstrip, island-share.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    static class ShareSheet
    {
        public static bool On { get { return SetCfg.GetBool("island-share", true); } }

        [ComImport, Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IInterop
        {
            IntPtr GetForWindow(IntPtr window, ref Guid iid);
            void ShowShareUIForWindow(IntPtr window);
        }

        static Form owner;      // the island never takes focus, so the share sheet gets its own small owner window
        static object manager;  // DataTransferManager of that window
        static object items;    // List<IStorageItem> for the share in progress

        static string textTitle, textBody; // set instead of items when plain text is shared

        public static void ShowText(Control ui, string title, string body, Action<string> failed)
        {
            try { textTitle = title; textBody = body; Open(); }
            catch (Exception ex) { Program.Log("Share sheet: " + ex); failed("Sharing isn't available"); }
        }

        // Reads the files off the UI thread, then opens the share sheet on it.
        public static void Show(Control ui, string[] files, Action<string> failed)
        {
            var t = new Thread(delegate ()
            {
                try
                {
                    Type itemType = Rt.Winrt("Windows.Storage.IStorageItem");
                    Type fileType = Rt.Winrt("Windows.Storage.StorageFile"), folderType = Rt.Winrt("Windows.Storage.StorageFolder");
                    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));
                    foreach (string f in files)
                    {
                        if (File.Exists(f)) list.Add(Rt.CallStaticAsync(fileType, "GetFileFromPathAsync", f));
                        else if (Directory.Exists(f)) list.Add(Rt.CallStaticAsync(folderType, "GetFolderFromPathAsync", f));
                    }
                    if (list.Count == 0) throw new FileNotFoundException("nothing to share");
                    ui.BeginInvoke((Action)(() =>
                    {
                        try { items = list; textBody = null; Open(); }
                        catch (Exception ex) { Program.Log("Share sheet: " + ex); failed("Sharing isn't available"); }
                    }));
                }
                catch (Exception ex) { Program.Log("Share sheet: " + ex); try { ui.BeginInvoke((Action)(() => failed("Couldn't share those files"))); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
            });
            t.IsBackground = true;
            t.Start();
        }

        static void Open()
        {
            Type managerType = Rt.Winrt("Windows.ApplicationModel.DataTransfer.DataTransferManager");
            var interop = (IInterop)System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeMarshal.GetActivationFactory(managerType);
            if (owner == null || owner.IsDisposed)
            {
                Rectangle screen = TopBar.BarScreen().Bounds;
                owner = new Form { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Opacity = 0.01 };
                owner.Bounds = new Rectangle(screen.Left + screen.Width / 2, screen.Top + screen.Height / 3, 1, 1);
                owner.Show();
                var iid = new Guid("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
                IntPtr p = interop.GetForWindow(owner.Handle, ref iid);
                manager = Marshal.GetObjectForIUnknown(p);
                Marshal.Release(p);
                Subscribe(managerType);
            }
            else owner.Show();
            owner.Activate();
            interop.ShowShareUIForWindow(owner.Handle);
        }

        // WinRT events can't be added with +=, so the token-returning add/remove pair is passed to WindowsRuntimeMarshal.
        static void Subscribe(Type managerType)
        {
            EventInfo e = managerType.GetEvent("DataRequested");
            Type handlerType = e.EventHandlerType;
            Delegate handler = Delegate.CreateDelegate(handlerType, typeof(ShareSheet).GetMethod("Requested", BindingFlags.Static | BindingFlags.NonPublic));
            MethodInfo add = e.GetAddMethod(), remove = e.GetRemoveMethod();
            Type token = add.ReturnType;
            Delegate addD = Delegate.CreateDelegate(typeof(Func<,>).MakeGenericType(handlerType, token), manager, add);
            Delegate removeD = Delegate.CreateDelegate(typeof(Action<>).MakeGenericType(token), manager, remove);
            MethodInfo helper = typeof(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeMarshal).GetMethods()
                .First(m => m.Name == "AddEventHandler").MakeGenericMethod(handlerType);
            helper.Invoke(null, new object[] { addD, removeD, handler });
        }

        static void Requested(object sender, object args)
        {
            try
            {
                object data = Rt.Get(Rt.Get(args, "Request"), "Data");
                object props = Rt.Get(data, "Properties");
                props.GetType().GetProperty("Title").SetValue(props, textBody != null ? textTitle : "Share from MacDock", null);
                if (textBody != null) { data.GetType().GetMethod("SetText").Invoke(data, new object[] { textBody }); return; }
                MethodInfo set = data.GetType().GetMethods().First(m => m.Name == "SetStorageItems" && m.GetParameters().Length == 1);
                set.Invoke(data, new[] { items });
            }
            catch (Exception ex) { Program.Log("Share data: " + ex); }
        }
    }

    sealed partial class IslandForm
    {
        sealed class StripShot { public string Path; public DateTime Time; public Bitmap Thumb; }
        volatile StripShot[] strip = new StripShot[0];
        volatile bool stripBusy;
        DateTime stripAt = DateTime.MinValue;
        readonly List<KeyValuePair<Rectangle, string>> stripRects = new List<KeyValuePair<Rectangle, string>>();
        string stripPress;
        Point stripPressAt;

        static bool StripOn { get { return SetCfg.GetBool("island-shotstrip", true); } }

        void RegisterShareCards()
        {
            More("shotstrip", 46, () => StripOn && strip.Length > 0, DrawStripCard);
        }

        // Looks for new screenshots every 10 s while the panel is open (every minute otherwise).
        void TickStrip()
        {
            if (!StripOn || stripBusy || (DateTime.Now - stripAt).TotalSeconds < (mode == Mode.Panel ? 10 : 60)) return;
            stripAt = DateTime.Now;
            stripBusy = true;
            var t = new Thread(delegate ()
            {
                try { ScanStrip(); }
                catch (Exception ex) { Program.Log("Screenshot strip: " + ex.Message); }
                finally { stripBusy = false; }
            });
            t.IsBackground = true;
            t.Priority = System.Threading.ThreadPriority.BelowNormal;
            t.SetApartmentState(ApartmentState.STA); // shell thumbnails
            t.Start();
        }

        void ScanStrip()
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var found = new List<FileInfo>();
            foreach (string folder in new[] { ShotFolder.Current, ShotFolder.Default, Path.Combine(pictures, "MacDock Captures") }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var dir = new DirectoryInfo(folder);
                if (dir.Exists)
                    found.AddRange(dir.EnumerateFiles().Where(f => f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)));
            }
            StripShot[] old = strip;
            var next = found.OrderByDescending(f => f.LastWriteTime).Take(4).Select(f =>
            {
                StripShot same = old.FirstOrDefault(o => o.Path == f.FullName && o.Time == f.LastWriteTime);
                if (same != null) return same;
                Bitmap bmp = null;
                try { bmp = ShellIcons.LoadThumb(f.FullName, 192); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                return new StripShot { Path = f.FullName, Time = f.LastWriteTime, Thumb = bmp };
            }).ToArray();
            if (!next.SequenceEqual(old)) strip = next; // old thumbnails are left to the collector: one may be mid-draw
        }

        void DrawStripCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            StripShot[] shots = strip;
            CardHeader(c, r, "photo", "Recent screenshots", SysBlue);
            if (ShareSheet.On && shots.Length > 0)
            {
                string newest = shots[0].Path;
                CardButton(c, r.Right - 18, r.Top + 15 * s, 62 * s, 20 * s, "Share", () => ShareFiles(new[] { newest }));
            }
            stripRects.Clear();
            float gap = 8 * s, w = (r.Width - 36 - 3 * gap) / 4f, h = 54 * s, y = r.Top + 30 * s;
            for (int i = 0; i < shots.Length && i < 4; i++)
            {
                var box = Rectangle.Round(new RectangleF(r.Left + 18 + i * (w + gap), y, w, h));
                string path = shots[i].Path;
                using (var clip = Layered.RoundedRect(box, (int)(8 * s)))
                {
                    using (var b = new SolidBrush(c.Fade(Color.FromArgb(40, 255, 255, 255)))) c.G.FillPath(b, clip);
                    Bitmap bmp = shots[i].Thumb;
                    if (bmp != null)
                    {
                        var state = c.G.Save();
                        c.G.SetClip(clip, CombineMode.Intersect);
                        float k = Math.Max(box.Width / (float)bmp.Width, box.Height / (float)bmp.Height);
                        var dest = new Rectangle((int)(box.X + (box.Width - bmp.Width * k) / 2), (int)(box.Y + (box.Height - bmp.Height * k) / 2), (int)(bmp.Width * k), (int)(bmp.Height * k));
                        using (var ia = new System.Drawing.Imaging.ImageAttributes())
                        {
                            ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = c.Alpha / 255f });
                            c.G.DrawImage(bmp, dest, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                        }
                        c.G.Restore(state);
                    }
                }
                stripRects.Add(new KeyValuePair<Rectangle, string>(box, path));
                c.AddHit(box, () => { ClosePanel(); CaptureCard.Show(path); });
            }
        }

        void ShareFiles(string[] files)
        {
            ClosePanel();
            ShareSheet.Show(this, files, message => ShowToast(message, "", SysOrange, ToastAction, -1, 3, "doc", null));
        }

        // A thumbnail dragged sideways leaves as a file; up and down still swipes the cards.
        void StripMouseDown(MouseEventArgs e)
        {
            stripPress = null;
            if (mode != Mode.Panel || !HomeTab || !CardCurrent("shotstrip")) return;
            foreach (var r in stripRects)
                if (r.Key.Contains(e.Location)) { stripPress = r.Value; stripPressAt = e.Location; }
        }

        bool StripMouseMove(MouseEventArgs e)
        {
            string path = stripPress;
            if (path == null) return false;
            if (e.Button != MouseButtons.Left) { stripPress = null; return false; }
            int dx = Math.Abs(e.X - stripPressAt.X), dy = Math.Abs(e.Y - stripPressAt.Y);
            if (dx < SystemInformation.DragSize.Width || dx <= dy) return false;
            stripPress = null;
            stackDown = stackDragging = false;
            if (!File.Exists(path)) return true;
            draggingOut = true;
            try { DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            finally { draggingOut = false; }
            Wake();
            return true;
        }
    }
}
