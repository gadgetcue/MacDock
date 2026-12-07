// AI assistants shared by the dock widgets, the Smart Stack card and Settings: the user's list, the default one,
// opening an installed desktop app or the web page, and the tile artwork.
// MacDock makes no network calls here: it only starts an app or hands an address to the default browser.
// Settings: ai-default (dock.txt); the list is ai-apps.txt next to it (an id per line, or custom<TAB>id<TAB>name<TAB>url).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed class AiEntry
    {
        public string Id, Name, Home;
        public string Prefill;          // address with {q} for the prompt, or null when the site takes none
        public string AppName;          // Start menu name of its desktop app, or null
        public string AppIdPrefix;      // AppUserModelID prefix of its desktop app, or null
        public bool Custom;
        public Color Back = Color.FromArgb(90, 90, 100);
    }

    static class AiApps
    {
        public const int Max = 20;
        public const string Placeholder = "{q}";

        static AiEntry E(string id, string name, Color back, string home, string prefill, string app, string prefix)
        {
            return new AiEntry { Id = id, Name = name, Back = back, Home = home, Prefill = prefill, AppName = app, AppIdPrefix = prefix };
        }

        public static readonly AiEntry[] BuiltIn =
        {
            E("claude", "Claude", Color.FromArgb(217, 119, 87), "https://claude.ai/new", "https://claude.ai/new?q={q}", "Claude", "Claude_"),
            E("chatgpt", "ChatGPT", Color.FromArgb(16, 140, 110), "https://chatgpt.com/", "https://chatgpt.com/?q={q}", "ChatGPT", "OpenAI.ChatGPT-Desktop_"),
            E("gemini", "Gemini", Color.FromArgb(34, 36, 54), "https://gemini.google.com/app", null, null, null),
            E("copilot", "Copilot", Color.FromArgb(244, 244, 248), "https://copilot.microsoft.com/", "https://copilot.microsoft.com/?q={q}", "Copilot", "Microsoft.Copilot_"),
            E("perplexity", "Perplexity", Color.FromArgb(28, 112, 124), "https://www.perplexity.ai/", "https://www.perplexity.ai/search?q={q}", "Perplexity", null),
            E("grok", "Grok", Color.FromArgb(14, 14, 16), "https://grok.com/", "https://grok.com/?q={q}", null, null),
            E("deepseek", "DeepSeek", Color.FromArgb(77, 107, 254), "https://chat.deepseek.com/", null, null, null),
            E("metaai", "Meta AI", Color.FromArgb(246, 247, 250), "https://www.meta.ai/", null, null, null),
            E("mistral", "Le Chat", Color.FromArgb(28, 24, 20), "https://chat.mistral.ai/chat", "https://chat.mistral.ai/chat?q={q}", null, null),
            E("notebooklm", "NotebookLM", Color.FromArgb(40, 42, 46), "https://notebooklm.google.com/", null, null, null)
        };

        public static AiEntry Find(string id)
        {
            return List().FirstOrDefault(e => e.Id == id) ?? BuiltIn.FirstOrDefault(e => e.Id == id);
        }

        // ---------- the user's list ----------

        static string ListFile { get { return Path.Combine(AppPaths.DataDir, "ai-apps.txt"); } }
        static List<AiEntry> cached;
        static long cachedTicks = -1;
        static int checkedAt;

        public static List<AiEntry> List()
        {
            int now = Environment.TickCount;
            if (cached != null && unchecked(now - checkedAt) < 500) return cached;
            checkedAt = now;
            try
            {
                var fi = new FileInfo(ListFile);
                long ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
                if (cached != null && ticks == cachedTicks) return cached;
                var l = new List<AiEntry>();
                if (!fi.Exists) l.AddRange(BuiltIn);
                else
                    foreach (string line in File.ReadAllLines(ListFile, Encoding.UTF8))
                    {
                        string[] p = line.Split('\t');
                        AiEntry e = p.Length >= 4 && p[0] == "custom" ? CustomEntry(p[1], p[2], p[3]) : BuiltIn.FirstOrDefault(x => x.Id == line.Trim());
                        if (e != null && l.Count < Max && !l.Any(x => x.Id == e.Id)) l.Add(e);
                    }
                cached = l; cachedTicks = ticks;
            }
            catch (Exception ex) { Program.Log(ex); if (cached == null) cached = BuiltIn.ToList(); }
            return cached;
        }

        public static void Save(List<AiEntry> list)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                SettingsStore.WriteLines(ListFile, list.Select(e => e.Custom ? "custom\t" + e.Id + "\t" + e.Name + "\t" + (e.Prefill ?? e.Home) : e.Id).ToArray(), Encoding.UTF8);
                cached = list.ToList(); cachedTicks = new FileInfo(ListFile).LastWriteTimeUtc.Ticks; checkedAt = Environment.TickCount;
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static bool IsWeb(string url)
        {
            Uri u;
            return Uri.TryCreate((url ?? "").Replace(Placeholder, "x"), UriKind.Absolute, out u) && (u.Scheme == "http" || u.Scheme == "https");
        }

        // A user's own assistant. {q} in the address marks where the prompt goes; null when the address is not a web one.
        public static AiEntry CustomEntry(string id, string name, string url)
        {
            url = (url ?? "").Trim(); name = (name ?? "").Replace('\t', ' ').Trim();
            if (!IsWeb(url) || name.Length == 0) return null;
            bool ask = url.Contains(Placeholder);
            string home = url;
            if (ask) { var u = new Uri(url.Replace(Placeholder, "x")); home = u.GetLeftPart(UriPartial.Authority) + "/"; }
            return new AiEntry { Id = id, Name = name, Custom = true, Home = home, Prefill = ask ? url : null, Back = Color.FromArgb(94, 92, 230) };
        }

        public static AiEntry Default
        {
            get
            {
                List<AiEntry> l = List();
                string id = SetCfg.Get("ai-default");
                return l.FirstOrDefault(e => e.Id == id) ?? l.FirstOrDefault();
            }
        }

        // ---------- opening ----------

        // The AppUserModelID of the assistant's installed desktop app, or null.
        static string AppId(AiEntry e)
        {
            if (e.AppName == null && e.AppIdPrefix == null) return null;
            lock (AppDirectory.Names)
            {
                var apps = AppDirectory.Apps;
                // A real desktop app (package id or program path) by name first, then the known package.
                foreach (var a in apps)
                    if (string.Equals(a.Key, e.AppName, StringComparison.OrdinalIgnoreCase) && !Pwa.IsWebAppId(a.Value) && !IsWeb(a.Value)) return a.Value;
                if (e.AppIdPrefix != null)
                    foreach (var a in apps)
                        if (a.Value.StartsWith(e.AppIdPrefix, StringComparison.OrdinalIgnoreCase)) return a.Value;
            }
            return null;
        }

        static void Start(string target, string fallback)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
                catch (Exception ex)
                {
                    Program.Log("AI app open " + target.Split('?')[0] + ": " + ex.Message);
                    if (fallback != null) try { Process.Start(new ProcessStartInfo(fallback) { UseShellExecute = true }); } catch (Exception ex2) { Program.Log(ex2); }
                }
            });
        }

        public static void Open(AiEntry e)
        {
            if (e == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string app = null;
                try { AppDirectory.Build(); app = AppId(e); } catch (Exception ex) { Program.Log(ex); }
                Program.Log("AI app open " + e.Id + (app != null ? " (app " + app + ")" : " (web)"));
                Start(app != null ? Pwa.AppsFolder + app : e.Home, app != null ? e.Home : null);
            });
        }

        // Call from the UI thread. The prompt always goes to the clipboard, for sites that take none from the address.
        public static void Ask(AiEntry e, string prompt)
        {
            if (e == null) return;
            prompt = (prompt ?? "").Trim();
            if (prompt.Length == 0) { Open(e); return; }
            try { Clipboard.SetText(prompt, TextDataFormat.UnicodeText); } catch (Exception ex) { Program.Log("AI prompt copy: " + ex.Message); }
            if (e.Prefill != null && prompt.Length <= 6000)
            {
                string q = Uri.EscapeDataString(prompt);
                if (q.Length <= 8000)
                {
                    Program.Log("AI app ask " + e.Id + " (address)");
                    Start(e.Prefill.Replace(Placeholder, q), null);
                    return;
                }
            }
            Open(e);
        }

        public static string Hint(AiEntry e)
        {
            if (e == null) return "Add an assistant in Settings > Widgets";
            return e.Prefill != null ? "Enter asks " + e.Name + " in your browser" : "Enter copies it and opens " + e.Name + ". Paste with Ctrl+V";
        }

        // ---------- artwork: simple vector marks on a continuous-corner tile ----------

        public static void Tile(Graphics g, AiEntry e, RectangleF r, int alpha = 255)
        {
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using (var p = IslandForm.Continuous(r, r.Width * 0.225f))
            using (var b = new LinearGradientBrush(RectangleF.Inflate(r, 1, 1), A(ControlPaint.Light(e.Back, 0.25f), alpha), A(e.Back, alpha), 90f))
                g.FillPath(b, p);
            // marks are drawn in a 100 x 100 box
            g.TranslateTransform(r.X, r.Y);
            g.ScaleTransform(r.Width / 100f, r.Height / 100f);
            Mark(g, e, alpha);
            g.Restore(state);
        }

        // The same tile in the chosen App icon style, for the dock widgets and their panel.
        static readonly Dictionary<string, Bitmap> plain = new Dictionary<string, Bitmap>();
        public static void StyledTile(Graphics g, AiEntry e, RectangleF r)
        {
            if (!IconGlass.Styled) { Tile(g, e, r); return; }
            string key = e.Id + "|" + e.Name + "|" + e.Back.ToArgb();
            Bitmap source;
            if (!plain.TryGetValue(key, out source))
            {
                plain[key] = source = new Bitmap(128, 128, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (Graphics sg = Graphics.FromImage(source)) Tile(sg, e, new RectangleF(0, 0, 128, 128));
            }
            GraphicsState state = g.Save();
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(IconGlass.Of(source), r);
            g.Restore(state);
        }

        static Color A(Color c, int alpha) { return Color.FromArgb(c.A * alpha / 255, c); }

        static Pen Round(Color c, float width) { return new Pen(c, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }; }

        static void Mark(Graphics g, AiEntry e, int a)
        {
            Color white = A(Color.White, a);
            switch (e.Custom ? "" : e.Id)
            {
                case "claude":
                    using (var pen = Round(white, 6.5f))
                        for (int i = 0; i < 11; i++)
                        {
                            double t = i * Math.PI * 2 / 11 - 1.4;
                            float len = i % 2 == 0 ? 31 : 25;
                            g.DrawLine(pen, 50 + 5 * (float)Math.Cos(t), 50 + 5 * (float)Math.Sin(t), 50 + len * (float)Math.Cos(t), 50 + len * (float)Math.Sin(t));
                        }
                    break;
                case "chatgpt":
                    using (var pen = Round(white, 5f))
                        for (int i = 0; i < 6; i++)
                        {
                            GraphicsState s = g.Save();
                            g.TranslateTransform(50, 50); g.RotateTransform(i * 60);
                            using (var p = Layered.RoundedRect(new RectangleF(-4, -31, 20, 33), 10)) g.DrawPath(pen, p);
                            g.Restore(s);
                        }
                    break;
                case "gemini":
                    using (var p = new GraphicsPath())
                    {
                        p.AddBezier(50, 16, 53, 38, 62, 47, 84, 50);
                        p.AddBezier(84, 50, 62, 53, 53, 62, 50, 84);
                        p.AddBezier(50, 84, 47, 62, 38, 53, 16, 50);
                        p.AddBezier(16, 50, 38, 47, 47, 38, 50, 16);
                        p.CloseFigure();
                        using (var b = new LinearGradientBrush(new RectangleF(14, 14, 72, 72), A(Color.FromArgb(66, 133, 244), a), A(Color.FromArgb(197, 138, 249), a), 45f))
                            g.FillPath(b, p);
                    }
                    break;
                case "copilot":
                    {
                        var box = new RectangleF(14, 14, 72, 72);
                        using (var b1 = new LinearGradientBrush(box, A(Color.FromArgb(0, 120, 212), a), A(Color.FromArgb(48, 209, 160), a), 90f))
                        using (var b2 = new LinearGradientBrush(box, A(Color.FromArgb(160, 80, 230), a), A(Color.FromArgb(255, 150, 70), a), 90f))
                        using (var p1 = Round(Color.Black, 20))
                        using (var p2 = Round(Color.Black, 20))
                        {
                            p1.Brush = b1; p2.Brush = b2;
                            g.DrawLine(p1, 42, 28, 31, 62);
                            g.DrawLine(p2, 69, 38, 58, 72);
                            using (var p3 = Round(A(Color.FromArgb(60, 150, 220), a), 9)) { g.DrawLine(p3, 42, 28, 62, 28); g.DrawLine(p3, 38, 72, 58, 72); }
                        }
                        break;
                    }
                case "perplexity":
                    using (var pen = Round(white, 4.5f))
                    {
                        g.DrawLine(pen, 50, 17, 50, 83);
                        g.DrawLines(pen, new[] { new PointF(28, 20), new PointF(50, 39), new PointF(72, 20), new PointF(72, 39) });
                        g.DrawLine(pen, 28, 20, 28, 39);
                        g.DrawLines(pen, new[] { new PointF(50, 39), new PointF(22, 39), new PointF(22, 66), new PointF(30, 66), new PointF(30, 80), new PointF(50, 61), new PointF(70, 80), new PointF(70, 66), new PointF(78, 66), new PointF(78, 39), new PointF(50, 39) });
                    }
                    break;
                case "grok":
                    using (var pen = Round(white, 7))
                    {
                        g.DrawArc(pen, 25, 25, 50, 50, -20, 320);
                        g.DrawLine(pen, 22, 78, 78, 22);
                    }
                    break;
                case "metaai":
                    using (var b = new LinearGradientBrush(new RectangleF(10, 25, 80, 50), A(Color.FromArgb(0, 100, 224), a), A(Color.FromArgb(160, 70, 230), a), 0f))
                    using (var pen = Round(Color.Black, 9))
                    {
                        pen.Brush = b;
                        using (var p = new GraphicsPath())
                        {
                            p.AddBezier(50, 50, 66, 22, 84, 28, 84, 52);
                            p.AddBezier(84, 52, 84, 76, 66, 74, 50, 50);
                            p.AddBezier(50, 50, 34, 22, 16, 28, 16, 52);
                            p.AddBezier(16, 52, 16, 76, 34, 74, 50, 50);
                            g.DrawPath(pen, p);
                        }
                    }
                    break;
                case "mistral":
                    {
                        string[] rows = { "1...1", "11.11", "11111", "1.1.1", "1...1" };
                        Color[] c = { Color.FromArgb(255, 216, 0), Color.FromArgb(255, 175, 0), Color.FromArgb(255, 130, 5), Color.FromArgb(250, 80, 15), Color.FromArgb(225, 5, 0) };
                        g.SmoothingMode = SmoothingMode.None;
                        for (int y = 0; y < 5; y++)
                            using (var b = new SolidBrush(A(c[y], a)))
                                for (int x = 0; x < 5; x++)
                                    if (rows[y][x] == '1') g.FillRectangle(b, 20 + x * 12, 22 + y * 11.2f, 12.3f, 11.5f);
                        break;
                    }
                case "notebooklm":
                    using (var pen = Round(white, 6.5f))
                    {
                        g.DrawArc(pen, 19, 27, 62, 62, 180, 180);
                        g.DrawArc(pen, 31, 41, 40, 48, 180, 180);
                        g.DrawArc(pen, 43, 55, 18, 34, 180, 180);
                        foreach (float x in new[] { 19f, 81f }) g.DrawLine(pen, x, 58, x, 73);
                    }
                    break;
                default:
                    {
                        string t = e.Id == "deepseek" && !e.Custom ? "DS" : Typography.Safe(e.Name.Substring(0, char.IsHighSurrogate(e.Name[0]) && e.Name.Length > 1 ? 2 : 1)).ToUpperInvariant();
                        float px = t.Length > 1 ? 40 : 52;
                        using (var f = Typography.Pixel(px, FontStyle.Bold, t))
                        using (var b = new SolidBrush(white))
                        using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                            g.DrawStringAA(t, f, b, new RectangleF(-20, 2, 140, 100), sf);
                        break;
                    }
            }
        }
    }
}
