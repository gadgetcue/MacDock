// Spotlight-style search in the island: apps, files from the Windows Search index, maths and unit conversion.
// Nothing here uses the network. Switch (dock.txt): island-search.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        static bool SearchOn { get { return SetCfg.GetBool("island-search", true); } }

        void RegisterSearchCard()
        {
            More("search", 23, () => SearchOn, DrawSearchCard);
            IslandSheet.Register("search", () => new SearchView());
        }

        void DrawSearchCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            CardHeader(c, r, "search", "Search", SysBlue);
            var box = new RectangleF(r.Left + 18, r.Top + 38 * s, r.Width - 36, 34 * s);
            using (var p = Layered.RoundedRect(Rectangle.Round(box), (int)(box.Height / 2)))
            using (var b = new SolidBrush(c.Fade(Color.FromArgb(!PressFx.On && box.Contains(c.Cursor) ? 60 : 40, 255, 255, 255)))) c.G.FillPath(b, p);
            CardText(c, "Apps, files, maths and units", bodyFont, Secondary, box.Left + 16, box.Top, box.Width - 32, box.Height);
            c.AddHit(Rectangle.Round(box), () => ExpandCard("search"));
            ExpandTap("search", r);
        }

        internal sealed class SearchView : SheetView
        {
            sealed class Row { public string Name, Kind; public Action Open; }
            public override string Title { get { return "Search"; } }
            public override string Symbol { get { return "search"; } }
            public override Color Tint { get { return SysBlue; } }

            string query = "";
            string filesFor = "";
            List<Spotlight.Result> files = new List<Spotlight.Result>();
            volatile bool searching;
            readonly List<Row> rows = new List<Row>();
            int selected;

            public override void Opened()
            {
                var t = new Thread(() => { try { AppDirectory.Build(); } catch (Exception ex) { Program.Log(ex); } }) { IsBackground = true };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }

            readonly LineInput input = new LineInput(80);
            public override int RefreshMs { get { return 530; } }
            public override void Typed(char ch) { input.Type(ch); SetQuery(input.Text); }

            public override bool Key(Keys key)
            {
                if (key == Keys.Down) { selected = Math.Min(rows.Count - 1, selected + 1); S.Changed(); return true; }
                if (key == Keys.Up) { selected = Math.Max(0, selected - 1); S.Changed(); return true; }
                if (key == Keys.Enter) { if (selected >= 0 && selected < rows.Count) rows[selected].Open(); return true; }
                if (!input.Key(key)) return false;
                if (input.Text != query) SetQuery(input.Text); else S.Changed();
                return true;
            }

            void SetQuery(string q) { query = q; selected = 0; Build(); S.Changed(); FindFiles(); }

            // One index query at a time; when it returns for older text, the newest text is asked next.
            void FindFiles()
            {
                string q = query.Trim();
                if (searching || q.Length < 2 || q == filesFor) return;
                searching = true;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    List<Spotlight.Result> found = Spotlight.SearchFiles(q);
                    try
                    {
                        S.BeginInvoke((Action)(() => { searching = false; files = found; filesFor = q; Build(); S.Changed(); FindFiles(); }));
                    }
                    catch { searching = false; }
                });
            }

            void Build()
            {
                rows.Clear();
                string q = query.Trim();
                if (q.Length == 0) return;
                string note, answer;
                IslandCalc.NoNetwork = true;
                try { answer = IslandCalc.Evaluate(q, out note); }
                finally { IslandCalc.NoNetwork = false; }
                if (answer != null && answer != q)
                    rows.Add(new Row { Name = answer, Kind = "Copy", Open = () => { try { Clipboard.SetText(answer); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } S.Dismiss(false); } });
                List<KeyValuePair<string, string>> apps;
                lock (AppDirectory.Names) apps = AppDirectory.Apps.ToList();
                foreach (var app in apps.Where(a => a.Key.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(a => a.Key.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(a => a.Key.Length).Take(4))
                {
                    string target = ShellIcons.AppsFolderPrefix + app.Value;
                    rows.Add(new Row { Name = app.Key, Kind = "App", Open = () => S.CloseThen(() => Pwa.Launch(target)) });
                }
                if (filesFor.Length > 0 && q.IndexOf(filesFor, StringComparison.OrdinalIgnoreCase) >= 0)
                    foreach (var f in files.Where(f => f.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).Take(8 - Math.Min(rows.Count, 4)))
                    {
                        string path = f.Path;
                        rows.Add(new Row { Name = f.Name, Kind = f.Kind, Open = () => S.CloseThen(() => { try { if (!CaptureOpen.FromDock(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ex) { Program.Log(ex); } }) });
                    }
            }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                float s = S.Ds, left = p.Left + 18, w = p.Width - 36, y = p.Top + 4 * s;
                var box = new RectangleF(left, y, w, 36 * s);
                S.Round(g, box, 12 * s, S.Fill(a));
                input.Draw(g, new RectangleF(box.Left + 14, box.Top, box.Width - 28, box.Height), S.Row, S.White(a), IslandSheet.A(SysBlue, a), S.Gray(a), "Type to search", true);
                S.AddHit(Rectangle.Round(box), () => { input.Click(S.Pointer.X); S.Changed(); });
                y += 46 * s;
                for (int i = 0; i < rows.Count && y + 36 * s <= p.Bottom; i++, y += 38 * s)
                {
                    Row row = rows[i];
                    var r = new RectangleF(left, y, w, 34 * s);
                    if (i == selected || !PressFx.On && r.Contains(S.Pointer)) S.Round(g, r, 10 * s, IslandSheet.A(Color.FromArgb(i == selected ? 90 : 44, SysBlue), a));
                    string name = Typography.Safe(row.Name);
                    S.Say(g, name, Typography.FontFor(S.Row, name), S.White(a), new RectangleF(r.Left + 12, r.Top, r.Width - 90 * s, r.Height));
                    S.Say(g, row.Kind, S.Caption, S.Gray(a), new RectangleF(r.Right - 76 * s, r.Top, 64 * s, r.Height), StringAlignment.Far);
                    S.AddHit(Rectangle.Round(r), () => row.Open());
                }
                if (query.Length > 0 && rows.Count == 0) S.Empty(g, p, searching ? "Searching…" : "No results", a);
            }
        }
    }
}
