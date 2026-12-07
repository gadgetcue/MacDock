// The GIF tab of the emoji picker: animated GIFs from Wikimedia Commons (freely licensed, no key or account). Off until
// switched on (emoji-gifs); the network is used only while this tab is showing. A pick is put on the clipboard as the
// GIF file and its credit line, then pasted: chat apps take the file, plain text fields take the credit and link.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    static class GifCfg
    {
        public static bool On { get { return SetCfg.GetBool("emoji-gifs", false); } set { SetCfg.SetBool("emoji-gifs", value); } }
        public const string Notice = "Online GIFs come from Wikimedia Commons, no account or key needed. When you open the GIF tab, MacDock sends your search words and your IP address to Wikimedia. Nothing is sent otherwise.";
    }
    sealed partial class EmojiPicker
    {
        sealed class Gif
        {
            public string Preview, Link, Credit;
            public RectangleF At;
            public Image Picture; // its stream lives as long as it does
            public int[] Ends; // when each frame is over, in ms from the start
            public int Frame;
        }

        bool gifMode;
        readonly List<Gif> gifs = new List<Gif>();
        volatile int gifRun; // a newer search drops the older one's replies
        string gifNote = "";
        float gifHeight;
        int gifSelected;
        System.Windows.Forms.Timer gifWait;
        readonly System.Diagnostics.Stopwatch gifClock = System.Diagnostics.Stopwatch.StartNew();
        Gif gifPicked;
        byte[] gifBytes;

        void GifSearch()
        {
            GifDrop();
            scroll = 0; toneOf = -1; gifSelected = 0; gifHeight = 0;
            gifNote = GifCfg.On ? "Loading…" : "Turn on Online GIFs in Settings > Shortcuts & Gestures";
            if (!GifCfg.On) return;
            if (gifWait == null)
            {
                gifWait = new System.Windows.Forms.Timer { Interval = 400 }; // one request per pause in typing
                gifWait.Tick += (o, e) => { gifWait.Stop(); GifFetch(); };
            }
            gifWait.Stop(); gifWait.Start();
        }

        static byte[] Download(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "MacDock (desktop emoji picker)"; // Wikimedia asks every client to name itself
            request.Timeout = request.ReadWriteTimeout = 8000;
            using (WebResponse reply = request.GetResponse())
            using (Stream from = reply.GetResponseStream())
            using (var to = new MemoryStream())
            {
                var part = new byte[16384];
                int n;
                while ((n = from.Read(part, 0, part.Length)) > 0)
                {
                    to.Write(part, 0, n);
                    if (to.Length > 8 << 20) throw new IOException("GIF too large");
                }
                return to.ToArray();
            }
        }

        // Kept while MacDock runs, so going back to a search or the tab asks Wikimedia nothing new.
        static readonly Dictionary<string, byte[]> gifCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        static byte[] Cached(string url)
        {
            byte[] data;
            lock (gifCache) if (gifCache.TryGetValue(url, out data)) return data;
            data = Download(url);
            lock (gifCache) { if (gifCache.Count > 80) gifCache.Clear(); gifCache[url] = data; }
            return data;
        }

        static string Plain(object extmetadata, string name)
        {
            object o;
            var all = extmetadata as Dictionary<string, object>;
            var entry = all != null && all.TryGetValue(name, out o) ? o as Dictionary<string, object> : null;
            if (entry == null || !entry.TryGetValue("value", out o) || o == null) return "";
            string s = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(o.ToString(), "<[^>]*>", "")).Trim();
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        // Animated GIFs only (they have a duration), best matches first.
        static List<Gif> Found(byte[] reply)
        {
            var found = new SortedList<int, Gif>();
            var root = new JavaScriptSerializer { MaxJsonLength = 8 << 20 }.DeserializeObject(System.Text.Encoding.UTF8.GetString(reply)) as Dictionary<string, object>;
            object query, pages;
            if (root == null || !root.TryGetValue("query", out query) || !((Dictionary<string, object>)query).TryGetValue("pages", out pages)) return new List<Gif>();
            foreach (Dictionary<string, object> page in ((Dictionary<string, object>)pages).Values)
            {
                object o;
                var info = page.TryGetValue("imageinfo", out o) ? (Dictionary<string, object>)((object[])o)[0] : null;
                if (info == null || !info.TryGetValue("duration", out o) || Convert.ToDouble(o) <= 0) continue;
                string title = ((string)page["title"]).Replace("File:", "");
                if (title.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) title = title.Substring(0, title.Length - 4);
                object meta, thumb, link;
                info.TryGetValue("extmetadata", out meta); info.TryGetValue("thumburl", out thumb); info.TryGetValue("descriptionurl", out link);
                if (thumb == null) continue;
                string artist = Plain(meta, "Artist"), license = Plain(meta, "LicenseShortName");
                found[(int)page["index"]] = new Gif { Preview = (string)thumb, Link = link as string,
                    Credit = title + (artist.Length > 0 ? " by " + artist : "") + (license.Length > 0 ? " (" + license + ")" : "") };
            }
            var list = new List<Gif>(found.Values);
            if (list.Count > 20) list.RemoveRange(20, list.Count - 20);
            return list;
        }
        void Post(int mine, Action act)
        {
            try { BeginInvoke((Action)(() => { if (mine == gifRun && gifMode && !IsDisposed) act(); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        void GifFetch()
        {
            int mine = ++gifRun;
            string words = query.Trim();
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            ThreadPool.QueueUserWorkItem(o =>
            {
                try
                {
                    // There is no "trending" on Commons: an empty search shows reaction-like animations.
                    string url = "https://commons.wikimedia.org/w/api.php?action=query&format=json&generator=search&gsrnamespace=6&gsrlimit=40"
                        + "&prop=imageinfo&iiprop=url%7Csize%7Cextmetadata&iiurlwidth=250&iiextmetadatafilter=Artist%7CLicenseShortName&gsrsearch="
                        + Uri.EscapeDataString((words.Length == 0 ? "animated cartoon" : words) + " filemime:image/gif filesize:20,3000");
                    List<Gif> found = Found(Cached(url));
                    Post(mine, () => { gifNote = found.Count == 0 ? "No Results" : ""; Redraw(); });
                    foreach (Gif gif in found)
                    {
                        if (mine != gifRun) return;
                        bool had;
                        lock (gifCache) had = gifCache.ContainsKey(gif.Preview);
                        if (!had) Thread.Sleep(900); // Wikimedia refuses bursts
                        if (mine != gifRun) return;
                        try { byte[] data = Cached(gif.Preview); Gif g = gif; Post(mine, () => GifAdd(g, data)); }
                        catch (WebException busy)
                        {
                            var no = busy.Response as HttpWebResponse;
                            if (no == null || (int)no.StatusCode != 429) continue;
                            Post(mine, () => { gifNote = "Wikimedia is busy: try again in a minute"; Redraw(); });
                            return;
                        }
                        catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    }
                }
                catch (Exception e)
                {
                    var web = e as WebException;
                    var status = web == null ? null : web.Response as HttpWebResponse;
                    int code = status == null ? 0 : (int)status.StatusCode;
                    Program.Log("GIF search failed" + (code > 0 ? " (HTTP " + code + ")" : "")); // never the search words
                    Post(mine, () => { gifNote = code == 429 ? "Wikimedia is busy: try again in a minute" : "GIFs couldn't be loaded"; Redraw(); });
                }
            });
        }

        void GifAdd(Gif gif, byte[] data)
        {
            try
            {
                gif.Picture = Image.FromStream(new MemoryStream(data));
                int frames = gif.Picture.GetFrameCount(FrameDimension.Time), total = 0;
                gif.Ends = new int[frames];
                byte[] delays = frames > 1 ? gif.Picture.GetPropertyItem(0x5100).Value : null;
                for (int i = 0; i < frames; i++) gif.Ends[i] = total += delays == null || delays.Length < i * 4 + 4 ? 100 : Math.Max(20, BitConverter.ToInt32(delays, i * 4) * 10);
                gifs.Add(gif);
                // two columns, each new one under the shorter
                float left = 0, right = 0;
                foreach (Gif g in gifs)
                {
                    float h = 185f * g.Picture.Height / g.Picture.Width;
                    bool first = left <= right;
                    g.At = new RectangleF(first ? 10 : 205, first ? left : right, 185, h);
                    if (first) left += h + 10; else right += h + 10;
                }
                gifHeight = Math.Max(left, right);
                Redraw();
            }
            catch (Exception e) { Program.Log("GIF preview: " + e.Message); }
        }

        // True when a GIF on screen moved on to another frame.
        bool GifTick()
        {
            if (!gifMode) return false;
            bool moved = false;
            foreach (Gif g in gifs)
            {
                if (g.Ends.Length < 2 || g.At.Bottom - scroll < 0 || g.At.Y - scroll > GridBottom - GridTop) continue;
                int at = (int)(gifClock.ElapsedMilliseconds % g.Ends[g.Ends.Length - 1]), f = 0;
                while (g.Ends[f] <= at) f++;
                if (f == g.Frame) continue;
                g.Picture.SelectActiveFrame(FrameDimension.Time, g.Frame = f);
                moved = true;
            }
            return moved;
        }

        void PaintGifs(Graphics g)
        {
            var state = g.Save();
            g.SetClip(new RectangleF(0, GridTop, W, GridBottom - GridTop), System.Drawing.Drawing2D.CombineMode.Intersect);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            for (int i = 0; i < gifs.Count; i++)
            {
                RectangleF r = gifs[i].At;
                r.Y += GridTop - scroll;
                if (r.Bottom < GridTop || r.Y > GridBottom) continue;
                g.DrawImage(gifs[i].Picture, r);
                if (i == gifSelected || hover == 2000 + i)
                    using (var pen = new Pen(Color.FromArgb(i == gifSelected ? 255 : 120, Blue), 3f)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
            g.Restore(state);
            if (gifs.Count == 0) Say(g, gifNote, Typography.Text(9.5f), Soft, new RectangleF(16, GridTop, W - 32, GridBottom - GridTop));
        }

        int GifAt(PointF p)
        {
            if (p.Y >= GridTop && p.Y < GridBottom)
                for (int i = 0; i < gifs.Count; i++)
                    if (gifs[i].At.Contains(p.X, p.Y - GridTop + scroll)) return 2000 + i;
            return 0;
        }

        void GifMove(int by)
        {
            if (gifs.Count == 0) return;
            gifSelected = Math.Max(0, Math.Min(gifs.Count - 1, gifSelected + by));
            RectangleF r = gifs[gifSelected].At;
            if (r.Y < scroll) scroll = r.Y;
            else if (r.Bottom > scroll + GridBottom - GridTop) scroll = Math.Min(Max, r.Bottom - (GridBottom - GridTop));
            Redraw();
        }

        void GifPick(int i)
        {
            if (i < 0 || i >= gifs.Count || gifPicked != null) return;
            gifPicked = gifs[i];
            // The preview already on screen is what gets pasted: Wikimedia often refuses a second, full-size download.
            lock (gifCache) gifCache.TryGetValue(gifPicked.Preview, out gifBytes);
            Leave0(true);
        }
        // After the picker has closed and the focus is back.
        static void PasteGif(string link, byte[] data, IntPtr to)
        {
            try
            {
                var clip = new DataObject();
                if (link != null) clip.SetText(link);
                if (data != null)
                {
                    string dir = Path.Combine(AppPaths.LogDir, "gifs");
                    Directory.CreateDirectory(dir);
                    foreach (string old in Directory.GetFiles(dir, "gif-*.gif"))
                        if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-1)) try { File.Delete(old); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                    string file = Path.Combine(dir, "gif-" + DateTime.Now.ToString("HHmmss-fff") + ".gif");
                    File.WriteAllBytes(file, data);
                    clip.SetFileDropList(new StringCollection { file });
                }
                Clipboard.SetDataObject(clip, true);
                if (Win32.GetForegroundWindow() != to) return; // left on the clipboard
                var keys = new[] { Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true) };
                SendInput((uint)keys.Length, keys, System.Runtime.InteropServices.Marshal.SizeOf(typeof(Input)));
            }
            catch (Exception e) { Program.Log("GIF paste: " + e.Message); }
        }

        static Input Key(ushort vk, bool up) { return new Input { Type = 1, Key = new KeyInput { Vk = vk, Flags = up ? 2u : 0u } }; }

        void GifDrop()
        {
            gifRun++;
            if (gifWait != null) gifWait.Stop();
            foreach (Gif g in gifs) if (g != gifPicked) g.Picture.Dispose();
            gifs.Clear();
        }
    }
}
