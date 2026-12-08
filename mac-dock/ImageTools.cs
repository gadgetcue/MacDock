// Image and PDF size reducer and converter for upload forms (used by the two dock widgets and the two island cards).
// Originals are never changed: results are new files next to them (or in the chosen folder) with unique names.
// Settings (dock.txt): img-kb, img-size, img-fit, img-format, img-a4, img-dir.
// WebP is left out: System.Drawing can neither read nor write it.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MacDock
{
    sealed class ImageResult
    {
        public string Path;
        public long Before, After;
        public int Width, Height, Quality;
        public string How;      // the quality used, for people: "q92", "lossless PNG", "unchanged"
        public string Notice;   // set when quality or resolution had to drop
    }

    static class ImageTools
    {
        static readonly string[] ImageExt = { ".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".tif", ".tiff", ".gif" };
        public static readonly int[] KbPresets = { 20, 50, 100, 200, 500 };
        public static readonly string[] SizePresets = { "keep", "200x230", "413x531", "140x60", "300x300" };
        public static readonly string[] Formats = { "jpg", "png", "bmp", "tiff", "gif", "pdf" };

        public const string FileFilter = "Images and PDF|*.jpg;*.jpeg;*.jfif;*.png;*.bmp;*.tif;*.tiff;*.gif;*.pdf";

        public static bool IsImage(string path) { return Array.IndexOf(ImageExt, Ext(path)) >= 0; }
        public static bool IsPdf(string path) { return Ext(path) == ".pdf"; }
        static string Ext(string path)
        {
            int dot = path == null ? -1 : path.LastIndexOf('.'); // never throws on odd paths
            return dot < 0 ? "" : path.Substring(dot).ToLowerInvariant();
        }
        public static bool Accepted(string path) { return IsImage(path) || IsPdf(path); }
        public static bool AllAccepted(string[] files) { return files != null && files.Length > 0 && files.All(Accepted); }

        // ---------- settings ----------

        public static int TargetKb
        {
            get { int v; return int.TryParse(SetCfg.Get("img-kb"), out v) && v > 0 ? v : 50; }
            set { SetCfg.Set("img-kb", value.ToString(), false); }
        }
        public static string PixelSize
        {
            get { string s = SetCfg.Get("img-size"); Size z; return s != null && TryParseSize(s, out z) ? s : "keep"; }
            set { SetCfg.Set("img-size", value, false); }
        }
        public static bool Crop { get { return SetCfg.Get("img-fit") == "crop"; } set { SetCfg.Set("img-fit", value ? "crop" : "fit", false); } }
        public static string Format
        {
            get { string s = SetCfg.Get("img-format"); return Array.IndexOf(Formats, s) >= 0 ? s : "jpg"; }
            set { SetCfg.Set("img-format", value, false); }
        }
        public static bool A4 { get { return SetCfg.GetBool("img-a4", true); } set { SetCfg.SetBool("img-a4", value); } }
        public static string OutDir // empty: next to the original
        {
            get { string d = SetCfg.Get("img-dir"); return !string.IsNullOrEmpty(d) && Directory.Exists(d) ? d : null; }
            set { SetCfg.Set("img-dir", value, true); } // "=" form: a folder name may contain "="
        }

        public static bool TryParseSize(string s, out Size size)
        {
            size = Size.Empty;
            string[] p = (s ?? "").ToLowerInvariant().Replace('×', 'x').Split('x');
            int w, h;
            if (p.Length != 2 || !int.TryParse(p[0].Trim(), out w) || !int.TryParse(p[1].Trim(), out h)) return false;
            if (w < 8 || h < 8 || w > 10000 || h > 10000) return false;
            size = new Size(w, h);
            return true;
        }

        public static string SizeLabel(string s)
        {
            switch (s)
            {
                case "keep": return "Original size";
                case "200x230": return "Photo 200×230";
                case "413x531": return "35×45 mm";
                case "140x60": return "Sign 140×60";
                default: return s.Replace("x", "×");
            }
        }

        public static string Bytes(long n)
        {
            return n >= 1024 * 1024 ? (n / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture) + " MB"
                : (n / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KB";
        }

        // ---------- reduce ----------

        const int GoodQuality = 60;     // below this, fewer pixels look better than rougher JPEG
        const int NoticeQuality = 80;   // below this the result says quality was lowered

        // At most targetKb (1 KB = 1024 bytes), losing as little as possible. exact: output pixel size, or Size.Empty to keep.
        // Order: the file itself without metadata, a lossless PNG (PNG input), the best JPEG at full size, then fewer pixels.
        public static ImageResult Reduce(string path, int targetKb, Size exact, bool crop, string outDir)
        {
            long limit = targetKb * 1024L, before = new FileInfo(path).Length;
            byte[] file = File.ReadAllBytes(path);
            string ext = Ext(path);
            using (Bitmap src = Load(path))
            {
                var result = new ImageResult { Before = before, Width = src.Width, Height = src.Height };
                bool jpegIn = file.Length > 3 && file[0] == 0xFF && file[1] == 0xD8, pngIn = file.Length > 8 && file[0] == 137 && file[1] == 80;

                if (jpegIn && exact.IsEmpty)
                {
                    byte[] bare = StripJpeg(file);
                    if (bare != null && bare.Length <= limit) return Done(result, path, outDir, ".jpg", bare, "unchanged picture, metadata removed");
                }
                if (pngIn)
                {
                    using (Bitmap sized = exact.IsEmpty ? null : Scaled(src, exact.Width, exact.Height, crop, PixelFormat.Format32bppArgb))
                    {
                        Bitmap use = sized ?? src;
                        byte[] png = PngWriter.Encode(use);
                        if (png.Length <= limit)
                        {
                            result.Width = use.Width; result.Height = use.Height;
                            return Done(result, path, outDir, ".png", png, "lossless PNG");
                        }
                    }
                }

                Bitmap work = exact.IsEmpty ? Flatten(src, src.Width, src.Height, false) : Flatten(src, exact.Width, exact.Height, crop);
                try
                {
                    int floor = exact.IsEmpty ? GoodQuality : 1;
                    int quality;
                    byte[] data = BestJpeg(work, limit, floor, out quality);
                    if (data.Length > limit && !exact.IsEmpty)
                        throw new IOException("Can't reach " + targetKb + " KB at " + work.Width + "×" + work.Height);
                    if (data.Length > limit)
                    {
                        // The largest width that still fits at the lowest good quality.
                        int lo = 16, hi = src.Width - 1;
                        byte[] fit = null; Bitmap fitted = null; int fitFloor = GoodQuality;
                        while (fit == null)
                        {
                            while (lo <= hi)
                            {
                                int mid = (lo + hi) / 2;
                                Bitmap smaller = Flatten(src, mid, Math.Max(1, (int)Math.Round(src.Height * (double)mid / src.Width)), false);
                                byte[] d = Jpeg(smaller, fitFloor);
                                if (d.Length <= limit) { if (fitted != null) fitted.Dispose(); fitted = smaller; fit = d; lo = mid + 1; }
                                else { smaller.Dispose(); hi = mid - 1; }
                            }
                            if (fit != null) break;
                            if (fitFloor == 1) throw new IOException("Can't reach " + targetKb + " KB");
                            fitFloor = 1; lo = 1; hi = 16; // a tiny limit or an extremely thin picture
                        }
                        work.Dispose(); work = fitted;
                        data = BestJpeg(work, limit, fitFloor, out quality);
                    }
                    result.Width = work.Width; result.Height = work.Height; result.Quality = quality;
                    var notes = new List<string>();
                    if (exact.IsEmpty && work.Width < src.Width) notes.Add("resolution lowered to " + work.Width + "×" + work.Height);
                    if (quality < NoticeQuality) notes.Add("quality lowered");
                    if (pngIn) notes.Add("saved as JPEG");
                    if (notes.Count > 0) result.Notice = Sentence(notes);
                    return Done(result, path, outDir, ".jpg", data, "q" + quality);
                }
                finally { work.Dispose(); }
            }
        }

        static string Sentence(List<string> notes)
        {
            string s = string.Join(", ", notes.ToArray());
            return char.ToUpper(s[0]) + s.Substring(1);
        }

        static ImageResult Done(ImageResult r, string source, string outDir, string ext, byte[] data, string how)
        {
            r.Path = WriteNew(source, outDir, "-reduced", ext, data);
            r.After = data.Length; r.How = how;
            return r;
        }

        // The same JPEG without EXIF, XMP, comments and thumbnails (the colour profile stays). null when it must be
        // redrawn instead: the camera stored it rotated, or the file is unusual.
        static byte[] StripJpeg(byte[] d)
        {
            using (var ms = new MemoryStream(d))
            using (Image img = Image.FromStream(ms))
                if (Orientation(img) != RotateFlipType.RotateNoneFlipNone) return null;
            var o = new MemoryStream();
            o.Write(d, 0, 2);
            int p = 2;
            while (p + 4 <= d.Length && d[p] == 0xFF)
            {
                int marker = d[p + 1];
                if (marker == 0xDA) { o.Write(d, p, d.Length - p); return o.ToArray(); }
                int len = (d[p + 2] << 8) | d[p + 3];
                if (len < 2 || p + 2 + len > d.Length) return null;
                bool drop = marker == 0xFE || marker == 0xE1 || (marker >= 0xE3 && marker <= 0xED) || marker == 0xEF;
                if (!drop) o.Write(d, p, len + 2);
                p += len + 2;
            }
            return null;
        }

        // PDF no larger than targetKb. First rewritten so text stays text (pictures inside re-encoded as gently as the
        // limit allows). Only a PDF without selectable text may become page pictures, at the highest resolution that fits.
        public static ImageResult ReducePdf(string path, int targetKb, string outDir)
        {
            long limit = targetKb * 1024L, before = new FileInfo(path).Length;
            var result = new ImageResult { Before = before };
            if (before <= limit) return Done(result, path, outDir, ".pdf", File.ReadAllBytes(path), "unchanged, already small enough");

            PdfRewrite doc = PdfRewrite.Open(File.ReadAllBytes(path));
            doc.Clean();
            int quality; double scale;
            byte[] made = doc.Fit(limit, (bmp, w, h, q) => { using (Bitmap flat = Flatten(bmp, w, h, false)) return Jpeg(flat, q); }, out quality, out scale);
            if (made != null)
            {
                result.Quality = quality;
                var notes = new List<string>();
                if (scale < 0.999) notes.Add("picture resolution lowered to " + (int)Math.Round(scale * 100) + "%");
                if (quality > 0 && quality < NoticeQuality) notes.Add("picture quality lowered");
                if (notes.Count > 0) result.Notice = Sentence(notes);
                Done(result, path, outDir, ".pdf", made, (quality == 0 ? "lossless" : "pictures q" + quality) + (doc.HasText ? ", text selectable" : ""));
                CheckOpens(result.Path);
                return result;
            }
            if (doc.HasText)
                throw new IOException("Can't reach " + targetKb + " KB and keep the text selectable (smallest possible is above " + targetKb + " KB)");
            return Rasterise(path, targetKb, outDir, result);
        }

        // A rewritten file that Windows can't open is removed rather than handed over.
        static void CheckOpens(string made)
        {
            try { PdfPages.Render(made, (b, w, h, i, n) => { }); }
            catch { try { File.Delete(made); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } throw new IOException("This PDF can't be rewritten safely"); }
        }

        static ImageResult Rasterise(string path, int targetKb, string outDir, ImageResult result)
        {
            long limit = targetKb * 1024L;
            // Rendered once; lower resolutions are scaled from these pictures, held compressed to save memory.
            var sources = new List<PdfPage>();
            PdfPages.Render(path, (bmp, ptW, ptH, i, n) =>
            {
                using (Bitmap flat = Flatten(bmp, bmp.Width, bmp.Height, false))
                    sources.Add(new PdfPage { Jpeg = Jpeg(flat, 95), PtW = ptW, PtH = ptH });
            });
            Func<double, int, byte[]> build = (k, q) =>
            {
                var pages = new List<PdfPage>();
                long total = 0;
                foreach (PdfPage source in sources)
                {
                    using (var ms = new MemoryStream(source.Jpeg))
                    using (var full = new Bitmap(ms))
                    using (Bitmap flat = Flatten(full, Math.Max(1, (int)(full.Width * k)), Math.Max(1, (int)(full.Height * k)), false))
                        pages.Add(new PdfPage { Jpeg = Jpeg(flat, q), Width = flat.Width, Height = flat.Height, PtW = source.PtW, PtH = source.PtH });
                    total += pages[pages.Count - 1].Jpeg.Length;
                    if (total > limit) return null;
                }
                byte[] d = Pdf(pages, false);
                return d.Length <= limit ? d : null;
            };
            const double lowest = 50.0 / PdfPages.Dpi;
            double scale = 1; int quality = GoodQuality;
            byte[] best = build(1, quality);
            if (best != null)
            {
                int lo = quality + 1, hi = 100;
                while (lo <= hi) { int mid = (lo + hi) / 2; byte[] d = build(1, mid); if (d != null) { best = d; quality = mid; lo = mid + 1; } else hi = mid - 1; }
            }
            else if ((best = build(lowest, quality)) != null)
            {
                double lo = lowest, hi = 1; scale = lowest;
                for (int i = 0; i < 6; i++) { double mid = (lo + hi) / 2; byte[] d = build(mid, quality); if (d != null) { best = d; scale = lo = mid; } else hi = mid; }
            }
            else if ((best = build(lowest, quality = 25)) != null) scale = lowest;
            else throw new IOException("Can't reach " + targetKb + " KB with " + sources.Count + " page" + (sources.Count > 1 ? "s" : ""));
            int dpi = (int)Math.Round(PdfPages.Dpi * scale);
            result.Quality = quality;
            result.Notice = "Pages saved as pictures at " + dpi + " dpi" + (quality < NoticeQuality ? ", quality lowered" : "");
            return Done(result, path, outDir, ".pdf", best, "q" + quality + " at " + dpi + " dpi");
        }

        // Binary search for the highest quality (floor..100) that fits; returns the floor attempt when none does.
        static byte[] BestJpeg(Bitmap b, long limit, int floor, out int quality)
        {
            byte[] best = Jpeg(b, floor);
            quality = floor;
            if (best.Length > limit) return best;
            int lo = floor + 1, hi = 100;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                byte[] d = Jpeg(b, mid);
                if (d.Length <= limit) { best = d; quality = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return best;
        }

        // GDI+ always writes 4:2:0 colour; it offers no setting for 4:4:4.
        static byte[] Jpeg(Bitmap b, int quality)
        {
            ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using (var ms = new MemoryStream())
            using (var p = new EncoderParameters(1))
            {
                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                b.Save(ms, codec, p);
                return ms.ToArray();
            }
        }

        // ---------- load and scale ----------

        // Reads the whole file first, so the original is never held open; applies the camera's rotation.
        static Bitmap Load(string path) { return Frames(path, false)[0]; }

        static List<Bitmap> Frames(string path, bool all)
        {
            var list = new List<Bitmap>();
            using (var ms = new MemoryStream(File.ReadAllBytes(path)))
            using (Image img = Image.FromStream(ms))
            {
                bool pages = all && img.RawFormat.Guid == ImageFormat.Tiff.Guid;
                int n = pages ? img.GetFrameCount(FrameDimension.Page) : 1;
                RotateFlipType turn = Orientation(img);
                for (int i = 0; i < n; i++)
                {
                    if (pages) img.SelectActiveFrame(FrameDimension.Page, i);
                    var copy = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(copy)) g.DrawImage(img, new Rectangle(0, 0, copy.Width, copy.Height), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel);
                    float dx = img.HorizontalResolution, dy = img.VerticalResolution;
                    if (dx > 1 && dy > 1) copy.SetResolution(dx, dy);
                    if (turn != RotateFlipType.RotateNoneFlipNone) copy.RotateFlip(turn);
                    list.Add(copy);
                }
            }
            return list;
        }

        static RotateFlipType Orientation(Image img)
        {
            if (Array.IndexOf(img.PropertyIdList, 0x112) < 0) return RotateFlipType.RotateNoneFlipNone;
            byte[] v = img.GetPropertyItem(0x112).Value;
            switch (v.Length > 0 ? v[0] : 1)
            {
                case 2: return RotateFlipType.RotateNoneFlipX;
                case 3: return RotateFlipType.Rotate180FlipNone;
                case 4: return RotateFlipType.Rotate180FlipX;
                case 5: return RotateFlipType.Rotate90FlipX;
                case 6: return RotateFlipType.Rotate90FlipNone;
                case 7: return RotateFlipType.Rotate270FlipX;
                case 8: return RotateFlipType.Rotate270FlipNone;
                default: return RotateFlipType.RotateNoneFlipNone;
            }
        }

        // Opaque 24-bit copy at exactly w×h on white: crop fills and trims the edges, otherwise the whole picture fits inside.
        static Bitmap Flatten(Bitmap src, int w, int h, bool crop) { return Scaled(src, w, h, crop, PixelFormat.Format24bppRgb); }

        static Bitmap Scaled(Bitmap src, int w, int h, bool crop, PixelFormat format)
        {
            var b = new Bitmap(w, h, format);
            b.SetResolution(300, 300);
            double kx = w / (double)src.Width, ky = h / (double)src.Height, k = crop ? Math.Max(kx, ky) : Math.Min(kx, ky);
            float dw = (float)(src.Width * k), dh = (float)(src.Height * k);
            // a rounding gap of under a pixel is stretched, not left white
            if (Math.Abs(dw - w) < 1.5f) dw = w;
            if (Math.Abs(dh - h) < 1.5f) dh = h;
            using (Graphics g = Graphics.FromImage(b))
            using (var wrap = new ImageAttributes())
            {
                g.Clear(format == PixelFormat.Format24bppRgb ? Color.White : Color.Transparent);
                if (w == src.Width && h == src.Height) { g.CompositingMode = CompositingMode.SourceOver; g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel); return b; } // not resampled
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                wrap.SetWrapMode(WrapMode.TileFlipXY); // no pale border
                var dst = new[] { new PointF((w - dw) / 2, (h - dh) / 2), new PointF((w + dw) / 2, (h - dh) / 2), new PointF((w - dw) / 2, (h + dh) / 2) };
                g.DrawImage(src, dst, new RectangleF(0, 0, src.Width, src.Height), GraphicsUnit.Pixel, wrap);
            }
            return b;
        }

        // ---------- output files ----------

        // name + suffix + ext in the folder, then "name-suffix 2.ext"…; CreateNew means nothing is ever overwritten.
        static string WriteNew(string source, string outDir, string suffix, string ext, byte[] data)
        {
            string dir = outDir ?? Path.GetDirectoryName(source);
            string stem = Path.GetFileNameWithoutExtension(source) + suffix;
            for (int i = 1; ; i++)
            {
                string target = Path.Combine(dir, stem + (i == 1 ? "" : " " + i) + ext);
                if (File.Exists(target) || Directory.Exists(target)) continue;
                FileStream fs;
                try { fs = new FileStream(target, FileMode.CreateNew); }
                catch (IOException) { if (File.Exists(target)) continue; throw; }
                try { using (fs) fs.Write(data, 0, data.Length); }
                catch { try { File.Delete(target); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } throw; } // only our own half-written file
                return target;
            }
        }

        // ---------- convert ----------

        // Returns the files made. Everything chosen for PDF goes into one document (images one per page, PDFs merged
        // as page pictures); otherwise a PDF becomes one image per page.
        public static List<string> Convert(string[] files, string format, bool a4, string outDir)
        {
            var made = new List<string>();
            if (format == "pdf")
            {
                string[] chosen = files.Where(Accepted).ToArray();
                if (chosen.Length == 0) throw new IOException("Choose images or PDFs");
                if (chosen.Length == 1 && IsPdf(chosen[0])) throw new IOException("Already a PDF: pick an image format, or several files to merge");
                var pages = new List<PdfPage>();
                foreach (string f in chosen)
                    if (IsPdf(f))
                        PdfPages.Render(f, (bmp, ptW, ptH, i, n) =>
                        {
                            using (Bitmap flat = Flatten(bmp, bmp.Width, bmp.Height, false))
                                pages.Add(new PdfPage { Jpeg = Jpeg(flat, 90), Width = flat.Width, Height = flat.Height, PtW = ptW, PtH = ptH });
                        });
                    else
                        foreach (Bitmap frame in Frames(f, true))
                            using (frame)
                            using (Bitmap flat = Flatten(frame, frame.Width, frame.Height, false))
                                pages.Add(new PdfPage { Jpeg = Jpeg(flat, 92), Width = flat.Width, Height = flat.Height });
                made.Add(WriteNew(chosen[0], outDir, chosen.Any(IsPdf) ? "-merged" : "", ".pdf", Pdf(pages, a4)));
                return made;
            }
            foreach (string f in files)
            {
                if (IsPdf(f)) { made.AddRange(PdfToImages(f, format, outDir)); continue; }
                using (Bitmap src = Load(f)) made.Add(WriteNew(f, outDir, "", "." + format, Encode(src, format)));
            }
            return made;
        }

        static byte[] Encode(Bitmap src, string format)
        {
            using (var ms = new MemoryStream())
            {
                if (format == "png") src.Save(ms, ImageFormat.Png);
                else if (format == "gif") src.Save(ms, ImageFormat.Gif); // first frame, 256 colours
                else
                    using (Bitmap flat = Flatten(src, src.Width, src.Height, false))
                    {
                        flat.SetResolution(src.HorizontalResolution, src.VerticalResolution);
                        if (format == "jpg") return Jpeg(flat, 92);
                        if (format == "bmp") flat.Save(ms, ImageFormat.Bmp);
                        else if (format == "tiff")
                        {
                            ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Tiff.Guid);
                            using (var p = new EncoderParameters(1))
                            {
                                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Compression, (long)EncoderValue.CompressionLZW);
                                flat.Save(ms, codec, p);
                            }
                        }
                        else throw new IOException("Unknown format " + format);
                    }
                return ms.ToArray();
            }
        }

        static List<string> PdfToImages(string path, string format, string outDir)
        {
            var made = new List<string>();
            PdfPages.Render(path, (bmp, ptW, ptH, i, n) => made.Add(WriteNew(path, outDir, n > 1 ? "-page" + (i + 1) : "", "." + format, Encode(bmp, format))));
            return made;
        }

        internal sealed class PdfPage { public byte[] Jpeg; public int Width, Height; public double PtW, PtH; } // PtW 0: sized from the pixels

        // A minimal PDF 1.4: each page shows one JPEG (DCTDecode). a4: A4 paper turned to match the picture, with a margin.
        internal static byte[] Pdf(List<PdfPage> pages, bool a4)
        {
            var inv = CultureInfo.InvariantCulture;
            var ms = new MemoryStream();
            var offsets = new List<long>();
            Action<string> put = s => { byte[] b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); };
            Action begin = () => { offsets.Add(ms.Position); put(offsets.Count + " 0 obj\n"); };
            put("%PDF-1.4\n");
            ms.Write(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' }, 0, 6);
            begin(); put("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
            begin(); put("<< /Type /Pages /Count " + pages.Count + " /Kids [" + string.Join(" ", Enumerable.Range(0, pages.Count).Select(i => (3 + i * 3) + " 0 R").ToArray()) + "] >>\nendobj\n");
            for (int i = 0; i < pages.Count; i++)
            {
                PdfPage p = pages[i];
                double pw = p.Width * 72.0 / 96, ph = p.Height * 72.0 / 96, w = pw, h = ph;
                if (p.PtW > 0) { pw = w = p.PtW; ph = h = p.PtH; } // a page from a PDF keeps its size
                else if (a4)
                {
                    bool wide = p.Width > p.Height;
                    pw = wide ? 841.89 : 595.28; ph = wide ? 595.28 : 841.89;
                    double k = Math.Min((pw - 48) / p.Width, (ph - 48) / p.Height);
                    w = p.Width * k; h = p.Height * k;
                }
                else
                {
                    double k = Math.Min(1, 14400 / Math.Max(pw, ph)); // the largest page readers accept
                    pw *= k; ph *= k; w = pw; h = ph;
                }
                int n = 3 + i * 3;
                begin(); put("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + pw.ToString("0.##", inv) + " " + ph.ToString("0.##", inv) + "] /Resources << /XObject << /Im0 " + (n + 2) + " 0 R >> >> /Contents " + (n + 1) + " 0 R >>\nendobj\n");
                string draw = "q " + w.ToString("0.##", inv) + " 0 0 " + h.ToString("0.##", inv) + " " + ((pw - w) / 2).ToString("0.##", inv) + " " + ((ph - h) / 2).ToString("0.##", inv) + " cm /Im0 Do Q";
                begin(); put("<< /Length " + draw.Length + " >>\nstream\n" + draw + "\nendstream\nendobj\n");
                begin(); put("<< /Type /XObject /Subtype /Image /Width " + p.Width + " /Height " + p.Height + " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + p.Jpeg.Length + " >>\nstream\n");
                ms.Write(p.Jpeg, 0, p.Jpeg.Length);
                put("\nendstream\nendobj\n");
            }
            long xref = ms.Position;
            put("xref\n0 " + (offsets.Count + 1) + "\n0000000000 65535 f \n");
            foreach (long o in offsets) put(o.ToString("0000000000") + " 00000 n \n");
            put("trailer\n<< /Size " + (offsets.Count + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
            return ms.ToArray();
        }
    }

    // Runs the tools on a background thread, one job at a time, and reports the outcome.
    static class ImageJobs
    {
        static readonly object gate = new object();
        static int running;
        public static bool Busy { get { return running > 0; } }
        public static volatile string LastReduce, LastConvert; // shown in the widget panels and island cards
        public static volatile string LastNotice;              // set when the last reduce had to lower quality or resolution

        public static void Reduce(string[] files)
        {
            files = (files ?? new string[0]).Where(ImageTools.Accepted).ToArray();
            if (files.Length == 0) { IslandForm.ImageToast("No images or PDFs", "", false); return; }
            int kb = ImageTools.TargetKb;
            Size exact; ImageTools.TryParseSize(ImageTools.PixelSize, out exact);
            bool crop = ImageTools.Crop; string dir = ImageTools.OutDir;
            Run("Reducing…", delegate
            {
                int ok = 0, lowered = 0; long before = 0, after = 0; ImageResult last = null; string error = null, notice = null;
                LastNotice = null;
                foreach (string f in files)
                {
                    try
                    {
                        last = ImageTools.IsPdf(f) ? ImageTools.ReducePdf(f, kb, dir) : ImageTools.Reduce(f, kb, exact, crop, dir);
                        ok++; before += last.Before; after += last.After;
                        if (last.Notice != null) { lowered++; notice = last.Notice; }
                        Program.Log("image reduce: " + last.Path + " " + last.After + " bytes, " + last.How + (last.Notice == null ? "" : " (" + last.Notice + ")"));
                    }
                    catch (Exception ex) { Exception e = ex.GetBaseException(); error = e.Message; Program.Log("image reduce: " + e.Message); }
                }
                string sizes = ImageTools.Bytes(before) + " → " + ImageTools.Bytes(after);
                if (lowered > 1) notice = "Quality or resolution lowered on " + lowered + " files";
                LastNotice = notice;
                LastReduce = ok == 0 ? error : sizes + (error != null ? " · " + (files.Length - ok) + " failed" : ok > 1 ? " · " + ok + " files" : " · " + last.How);
                if (ok == 0) IslandForm.ImageToast("Reduce failed", error, false);
                else if (notice != null) IslandForm.ImageToast(Short(notice), sizes + (ok == 1 && last.Quality > 0 ? " · q" + last.Quality : ""), true, true);
                else IslandForm.ImageToast(ok == files.Length ? "Reduced" : "Reduced " + ok + " of " + files.Length, sizes + (ok == 1 && last.Quality > 0 ? " · q" + last.Quality : ""), true);
            });
        }

        // A pop-up title short enough to sit beside the sizes; the panels show the full notice.
        static string Short(string notice)
        {
            return notice.StartsWith("Pages saved") ? "Saved as pictures" : notice.Contains("esolution lowered") ? "Resolution lowered"
                : notice.Contains("uality") ? "Quality lowered" : "Saved as JPEG";
        }

        public static void Convert(string[] files)
        {
            files = (files ?? new string[0]).Where(ImageTools.Accepted).ToArray();
            if (files.Length == 0) { IslandForm.ImageToast("No images", "", false); return; }
            string format = ImageTools.Format, dir = ImageTools.OutDir; bool a4 = ImageTools.A4;
            Run("Converting…", delegate
            {
                try
                {
                    List<string> made = ImageTools.Convert(files, format, a4, dir);
                    foreach (string m in made) Program.Log("image convert: " + m);
                    string name = Path.GetFileName(made[0]);
                    if (name.Length > 24) name = name.Substring(0, 12) + "…" + name.Substring(name.Length - 9);
                    LastConvert = made.Count == 1 ? name : made.Count + " files made";
                    IslandForm.ImageToast("Converted", LastConvert, true);
                }
                catch (Exception ex)
                {
                    Exception e = ex.GetBaseException();
                    Program.Log("image convert: " + e.Message);
                    LastConvert = e.Message;
                    IslandForm.ImageToast("Convert failed", e.Message, false);
                }
            });
        }

        static void Run(string label, Action work)
        {
            Interlocked.Increment(ref running);
            IslandForm.ImageToast(label, "", true);
            var t = new Thread(delegate ()
            {
                try { lock (gate) work(); }
                catch (Exception ex) { Program.Log(ex); }
                finally { Interlocked.Decrement(ref running); }
            });
            t.IsBackground = true;
            t.Start();
        }
    }
}
