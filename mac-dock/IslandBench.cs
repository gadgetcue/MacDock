// "MacDock.exe --island-bench <out.txt>": opens and closes a separate island 15 times through its real frame loop and
// writes frame gap, paint and step times. No input is sent, nothing is saved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        List<double>[] benchData; // open: gap, paint, step, first; close: the same
        int benchPhase = -1;
        double benchLast;
        bool benchFirst;

        void BenchFrame()
        {
            if (benchPhase < 0) return;
            double now = IslandTime.Now;
            bool arrived = springW.IsSettled(targetW, 0.3) && springH.IsSettled(targetH, 0.3);
            int b = benchPhase * 4;
            if (benchFirst) benchData[b + 3].Add((now - benchLast) * 1000);
            else { benchData[b].Add((now - benchLast) * 1000); benchData[b + 1].Add(frameCost * 1000); benchData[b + 2].Add((now - stepStart) * 1000); }
            benchFirst = false; benchLast = now;
            if (arrived) benchPhase = -1;
        }

        public static int Bench(string outPath)
        {
            Application.EnableVisualStyles();
            Typography.Configure(AppPaths.Config);
            var f = new IslandForm();
            f.benchData = new List<double>[8];
            for (int i = 0; i < 8; i++) f.benchData[i] = new List<double>();
            if (outPath.EndsWith("idle.txt")) return f.BenchRest(outPath);
            if (outPath.EndsWith("moves.txt")) return f.BenchMoves(outPath);
            if (outPath.EndsWith("stack.txt")) return f.BenchStack(outPath);
            int n = 0; double cpu = 0;
            var t = new System.Windows.Forms.Timer { Interval = 1300 };
            t.Tick += (s, e) =>
            {
                if (n == 2) { foreach (var l in f.benchData) l.Clear(); cpu = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds; } // the first cycle warms up
                if (n == 32)
                {
                    t.Stop();
                    var lines = new List<string>();
                    string[] what = { "gap", "paint", "step", "first frame" };
                    for (int i = 0; i < 8; i++) lines.Add(BenchStats((i < 4 ? "open " : "close ") + what[i % 4], f.benchData[i]));
                    lines.Add("CPU ms per open+close: " + ((Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds - cpu) / 15).ToString("0"));
                    lines.Add("panel " + f.benchSize + ", refresh " + (f.vsyncDt * 1000).ToString("0.00") + " ms");
                    File.WriteAllLines(outPath, lines.ToArray());
                    Application.Exit();
                    return;
                }
                bool open = n % 2 == 0;
                if (!open) f.benchSize = (int)f.targetW + "x" + (int)f.targetH + " scale " + (IslandCfg.Scale).ToString("0.00");
                f.mode = open ? Mode.Panel : Mode.Idle;
                f.lastHover = open ? DateTime.Now.AddSeconds(30) : DateTime.MinValue;
                f.gestureShut = !open;
                f.benchPhase = open ? 0 : 1; f.benchFirst = true; f.benchLast = IslandTime.Now;
                f.Wake();
                n++;
            };
            t.Start();
            Application.Run(f);
            return 0;
        }

        string benchSize;

        // Frame gap and paint times per kind of motion while the built-in demo (card and tab swipes, edit mode) runs twice.
        System.Collections.Generic.SortedDictionary<string, List<double>> moves;
        double movesLast; string benchWhy;

        void BenchKind(string kind)
        {
            if (moves == null) return;
            double now = IslandTime.Now;
            if (kind != null && movesLast > 0)
            {
                string k = kind + (kind == "content moving" ? " " + benchWhy : "");
                Add(kind + " gap", (now - movesLast) * 1000); Add(kind + " paint", frameCost * 1000);
                if (kind == "content moving") Add("why " + k, frameCost * 1000);
            }
            movesLast = kind == null ? 0 : now;
        }
        void Add(string k, double v) { List<double> l; if (!moves.TryGetValue(k, out l)) moves[k] = l = new List<double>(); l.Add(v); }

        int BenchMoves(string outPath)
        {
            moves = new System.Collections.Generic.SortedDictionary<string, List<double>>();
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scratch");
            Directory.CreateDirectory(dir);
            int second = 0;
            var t = new System.Windows.Forms.Timer { Interval = 1000 };
            t.Tick += (s, e) =>
            {
                second++;
                if (second == 2 || second == 24) { File.WriteAllText(Path.Combine(dir, "island.trigger"), "demo"); }
                if (second == 47)
                {
                    var lines = new List<string>();
                    foreach (var kv in moves) lines.Add(BenchStats(kv.Key, kv.Value));
                    File.WriteAllLines(outPath, lines.ToArray()); Application.Exit();
                }
            };
            t.Start();
            Application.Run(this);
            return 0;
        }

        // CPU of the closed island over 10 s: resting dot, then the compact pill with a stand-in song playing.
        int BenchRest(string outPath)
        {
            var lines = new List<string>();
            int second = 0; double cpu = 0; int steps = 0;
            var t = new System.Windows.Forms.Timer { Interval = 1000 };
            t.Tick += (s, e) =>
            {
                second++;
                double now = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
                if (second == 3 || second == 17) { cpu = now; steps = frame; }
                if (second == 13 || second == 27)
                {
                    lines.Add((second == 13 ? "resting dot" : "music playing") + ": CPU " + ((now - cpu) / 100).ToString("0.0") + "% of a core, " + (frame - steps) / 10 + " steps/s, compact " + compact);
                    if (second == 13) Feed.Media = new MediaInfo { Title = "Stand-in song", Artist = "Bench", Playing = true };
                    else
                    {
                        using (var b = new System.Drawing.Bitmap(surface.Width, 80))
                        {
                            using (var g = System.Drawing.Graphics.FromImage(b)) { g.Clear(System.Drawing.Color.FromArgb(90, 120, 160)); g.DrawImage(surface.Bitmap, 0, 0, surface.Width, surface.Height); }
                            b.Save(outPath + ".png");
                        }
                        File.WriteAllLines(outPath, lines.ToArray()); Application.Exit();
                    }
                }
            };
            t.Start();
            Application.Run(this);
            return 0;
        }

        static string BenchStats(string name, List<double> v)
        {
            if (v.Count == 0) return name + ": n=0";
            var s = new List<double>(v); s.Sort();
            double mean = 0; foreach (double x in s) mean += x;
            return string.Format("{0}: n={1} mean={2:0.00} p50={3:0.00} p95={4:0.00} p99={5:0.00} max={6:0.00}", name, s.Count, mean / s.Count,
                s[s.Count / 2], s[(int)(s.Count * 0.95)], s[Math.Min(s.Count - 1, (int)(s.Count * 0.99))], s[s.Count - 1]);
        }
    }
}
