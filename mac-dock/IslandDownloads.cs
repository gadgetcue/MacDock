// Download tracker: watches the Downloads folder for browsers' partial files (.crdownload, .part, growing .tmp).
// The total size isn't in the file system, so the ring spins and the row shows the bytes received and the speed.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

namespace MacDock
{
    sealed class DownloadItem
    {
        public string Path, Name;
        public long Size;
        public double Speed;      // bytes per second
        public bool Done;
        public DateTime Changed;  // last growth, or completion
        public bool Grew;
    }

    static class DownloadWatch
    {
        public static volatile DownloadItem[] Items = new DownloadItem[0];
        public static volatile bool Active;
        static readonly Dictionary<string, DownloadItem> partials = new Dictionary<string, DownloadItem>(StringComparer.OrdinalIgnoreCase);
        static readonly List<DownloadItem> done = new List<DownloadItem>();
        static readonly Queue<DownloadItem> finished = new Queue<DownloadItem>();
        static readonly object gate = new object();
        static HashSet<string> names;
        static string folder;
        static string shown = "";

        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        static string Folder()
        {
            if (folder != null) return folder;
            IntPtr p;
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
            {
                folder = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
            }
            else folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return folder;
        }

        static bool IsPartial(string name)
        {
            return name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase);
        }

        // Returns true when what the island shows has changed.
        public static bool Poll(bool on)
        {
            if (!on) { partials.Clear(); done.Clear(); names = null; return Publish(new List<DownloadItem>()); }
            if (!Directory.Exists(Folder())) return false;
            DateTime now = DateTime.Now;
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fresh = new List<string>();
            foreach (FileInfo f in new DirectoryInfo(Folder()).EnumerateFiles())
            {
                current.Add(f.Name);
                if (names != null && !names.Contains(f.Name) && !IsPartial(f.Name)) fresh.Add(f.Name);
                if (!IsPartial(f.Name)) continue;
                long size;
                try { f.Refresh(); size = f.Length; } catch { continue; }
                DownloadItem d;
                if (!partials.TryGetValue(f.Name, out d))
                {
                    bool recent = (now - f.LastWriteTime).TotalSeconds < 30 || (now - f.CreationTime).TotalSeconds < 30;
                    d = new DownloadItem { Path = f.FullName, Name = Clean(f.Name), Size = size, Changed = recent ? now : DateTime.MinValue };
                    partials[f.Name] = d;
                    continue;
                }
                if (size != d.Size) { d.Speed = Math.Max(0, size - d.Size); d.Size = size; d.Changed = now; d.Grew = true; }
                else d.Speed = 0;
            }

            // A partial file that vanished either became the finished file or was cancelled.
            var gone = new List<string>();
            foreach (string key in partials.Keys) if (!current.Contains(key)) gone.Add(key);
            foreach (string key in gone)
            {
                DownloadItem d = partials[key];
                partials.Remove(key);
                if (key.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !d.Grew) continue;
                string stem = key.Substring(0, key.LastIndexOf('.'));
                string final = fresh.Contains(stem) ? stem : null;
                if (final == null && fresh.Count == 1) final = fresh[0];
                if (final == null && current.Contains(stem) && new FileInfo(Path.Combine(Folder(), stem)).Length > 0) final = stem; // Firefox's placeholder
                if (final == null) continue;
                fresh.Remove(final);
                var item = new DownloadItem { Path = Path.Combine(Folder(), final), Name = final, Done = true, Changed = now };
                try { item.Size = new FileInfo(item.Path).Length; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                done.RemoveAll(x => x.Path == item.Path);
                done.Insert(0, item);
                lock (gate) finished.Enqueue(item);
            }
            names = current;
            done.RemoveAll(x => (now - x.Changed).TotalSeconds > 120 || !File.Exists(x.Path));

            var list = new List<DownloadItem>();
            foreach (var kv in partials)
            {
                DownloadItem d = kv.Value;
                bool tmp = kv.Key.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                if (tmp ? d.Grew && (now - d.Changed).TotalSeconds < 10 : (now - d.Changed).TotalSeconds < 60) list.Add(d);
            }
            bool active = list.Count > 0;
            list.AddRange(done);
            Active = active;
            return Publish(list);
        }

        static bool Publish(List<DownloadItem> list)
        {
            if (list.Count == 0) Active = false;
            Items = list.ToArray();
            var sb = new System.Text.StringBuilder();
            foreach (DownloadItem d in list) sb.Append(d.Path).Append(d.Done).Append(d.Size).Append('|');
            string s = sb.ToString();
            if (s == shown) return false;
            shown = s;
            return true;
        }

        static string Clean(string partial)
        {
            string stem = partial.Substring(0, partial.LastIndexOf('.'));
            return stem.StartsWith("Unconfirmed ") || partial.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ? "Downloading file" : stem;
        }

        public static DownloadItem TakeFinished() { lock (gate) return finished.Count > 0 ? finished.Dequeue() : null; }

        // Finished: opens the file. Still downloading: shows the folder.
        public static void Open(DownloadItem d)
        {
            string target = d.Done && File.Exists(d.Path) ? d.Path : Folder();
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            });
        }

        public static string Bytes(double n)
        {
            if (n >= 1L << 30) return (n / (1L << 30)).ToString("0.0") + " GB";
            if (n >= 1 << 20) return (n / (1 << 20)).ToString("0.0") + " MB";
            return Math.Max(0, n / 1024).ToString("0") + " KB";
        }
    }

    sealed partial class IslandForm
    {
        void DrawDownload(Graphics g, RectangleF pill, float y, DownloadItem d, Brush white, Brush gray, int alpha, StringFormat fmt)
        {
            float top = pill.Top + y, h = HubRowH, size = 24 * Ds, x = pill.Left + 20, cy = top + h / 2f;
            var row = new Rectangle((int)pill.Left + 10, (int)top, (int)pill.Width - 20, (int)h);
            hits.Add(new Hit { Rect = row, Click = delegate { DownloadWatch.Open(d); } });
            if (row.Contains(PointToClient(System.Windows.Forms.Cursor.Position)))
                using (var path = Layered.RoundedRect(row, 10))
                using (var fb = new SolidBrush(A(Color.FromArgb(34, 255, 255, 255), alpha)))
                    g.FillPath(fb, path);
            var ring = new RectangleF(x, cy - size / 2f, size, size);
            Color c = d.Done ? Color.FromArgb(48, 209, 88) : Color.FromArgb(10, 132, 255);
            if (!d.Done) loopDrawn = true; // spinning ring
            HubArt.Ring(g, ring, 2.4f, c, d.Done ? 1 : -1, alpha);
            IslandSharp.Hub(g, d.Done ? "checkmark" : "arrow.down", x + size / 2f, cy, 0.7f * Ds, A(Color.White, alpha));
            float tx = x + size + 12, tw = pill.Right - 22 - tx;
            string name = Typography.Safe(d.Name);
            string sub = d.Done ? DownloadWatch.Bytes(d.Size) + "  ·  Click to open"
                : DownloadWatch.Bytes(d.Size) + (d.Speed > 0 ? "  ·  " + DownloadWatch.Bytes(d.Speed) + "/s" : "");
            g.DrawStringAA(name, Typography.FontFor(bodyFont, name), white, new RectangleF(tx, top, tw, h / 2f + 2), new StringFormat(fmt) { LineAlignment = StringAlignment.Far });
            g.DrawStringAA(sub, nameFont, gray, new RectangleF(tx, top + h / 2f + 2, tw, h / 2f - 2), new StringFormat(fmt) { LineAlignment = StringAlignment.Near });
        }
    }
}
