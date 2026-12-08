// Manual live activity (a score, ride or delivery you update yourself) and the timers card: stopwatch laps and up to
// three extra timers. Switches (dock.txt): island-liveactivity, island-multitimer. File: island-live.txt.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MacDock
{
    static class LiveActivity
    {
        public static bool On { get { return SetCfg.GetBool("island-liveactivity", true); } }
        public static string Name = "", Detail = "";
        public static int Percent;
        public static bool Active;
        static bool loaded;
        static string FilePath { get { return Path.Combine(AppPaths.DataDir, "island-live.txt"); } }

        public static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!File.Exists(FilePath)) return;
                string[] l = File.ReadAllLines(FilePath);
                if (l.Length < 3) return;
                Name = l[0]; Detail = l[1];
                int.TryParse(l[2], out Percent);
                Active = true;
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        public static void Save()
        {
            try
            {
                if (Active) File.WriteAllLines(FilePath, new[] { Name, Detail, Percent.ToString() });
                else if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void Start(string name) { Name = name; Detail = ""; Percent = 0; Active = true; Save(); }
        public static void End() { Active = false; Save(); }
        public static void Step(int by) { Percent = Math.Max(0, Math.Min(100, Percent + by)); Save(); }
    }

    sealed partial class IslandForm
    {
        internal sealed class ExtraTimer { public DateTime End; public int Minutes; }
        internal static readonly List<ExtraTimer> extraTimers = new List<ExtraTimer>();
        static readonly Queue<int> extraDone = new Queue<int>(); // minutes of the ones the Island has not announced yet

        internal static void CheckExtraTimers()
        {
            for (int i = extraTimers.Count - 1; i >= 0; i--)
            {
                if (DateTime.Now < extraTimers[i].End) continue;
                extraDone.Enqueue(extraTimers[i].Minutes);
                extraTimers.RemoveAt(i);
                AlertSounds.Timer();
            }
        }
        static List<double> laps { get { return DeskArt.SharedWatch.Laps; } } // stopwatch seconds at each lap, newest last

        static bool MultiTimerOn { get { return IslandCfg.TimerOn && SetCfg.GetBool("island-multitimer", true); } }
        bool LiveShown { get { LiveActivity.Load(); return LiveActivity.On && LiveActivity.Active; } }

        void RegisterLiveCards()
        {
            More("liveactivity", 21, () => LiveActivity.On, DrawLiveCard);
            More("multitimer", 22, () => MultiTimerOn, DrawMultiTimerCard);
            IslandSheet.Register("liveactivity", () => new LiveView());
        }

        void TickExtraTimers()
        {
            if (!MultiTimerOn) { extraTimers.Clear(); return; }
            CheckExtraTimers();
            while (extraDone.Count > 0) ShowToast("Timer done", extraDone.Dequeue() + " min", SysOrange, 5, -1, 8, null, null);
        }

        void DrawLiveCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale;
            LiveActivity.Load();
            CardHeader(c, r, "hourglass", "Live activity", SysGreen);
            if (!LiveActivity.Active)
            {
                CardText(c, "Track a score, ride or delivery", bodyFont, Secondary, r.Left + 18, r.Top + 38 * s, r.Width - 120 * s, 20 * s);
                CardButton(c, r.Right - 18, r.Top + 48 * s, 62 * s, 24 * s, "New", () => ExpandCard("liveactivity"));
                ExpandTap("liveactivity", r);
                return;
            }
            string name = Typography.Safe(LiveActivity.Name), detail = Typography.Safe(LiveActivity.Detail);
            CardText(c, name, Typography.FontFor(boldFont, name), Color.White, r.Left + 18, r.Top + 27 * s, r.Width * 0.5f - 18, 20 * s);
            CardText(c, detail.Length > 0 ? detail : LiveActivity.Percent + "%", Typography.FontFor(boldFont, detail), SysGreen, r.Left + r.Width * 0.5f, r.Top + 27 * s, r.Width * 0.5f - 18, 20 * s, StringAlignment.Far);
            Bar(c, r.Left + 18, r.Top + 52 * s, r.Width - 36, 6 * s, LiveActivity.Percent / 100.0, SysGreen);
            float right = r.Right - 18, w = 52 * s, cy = r.Top + 74 * s;
            CardButton(c, right, cy, w, 22 * s, "End", LiveActivity.End);
            CardButton(c, right - w - 6, cy, w, 22 * s, "Edit", () => ExpandCard("liveactivity"));
            CardButton(c, right - 2 * (w + 6), cy, w, 22 * s, "+10", () => LiveActivity.Step(10));
            CardButton(c, right - 3 * (w + 6), cy, w, 22 * s, "−10", () => LiveActivity.Step(-10));
        }

        void DrawMultiTimerCard(IslandCardContext c, RectangleF r)
        {
            float s = c.Scale, right = r.Right - 18, w = 52 * s;
            CardHeader(c, r, "hourglass", "Timers and laps", SysOrange);
            CardText(c, Elapsed(SwElapsed), boldFont, swOn ? Color.White : Secondary, r.Left + 18, r.Top + 28 * s, 62 * s, 22 * s);
            if (laps.Count > 0)
            {
                int n = laps.Count;
                double last = laps[n - 1] - (n > 1 ? laps[n - 2] : 0);
                CardText(c, "Lap " + n + "  " + last.ToString("0.0") + " s", nameFont, Secondary, r.Left + 82 * s, r.Top + 28 * s, r.Width - 240 * s, 22 * s);
            }
            CardButton(c, right, r.Top + 39 * s, w, 22 * s, swRunning ? "Stop" : "Start", () => { if (!swOn) laps.Clear(); SwToggle(); });
            if (swRunning) CardButton(c, right - w - 6, r.Top + 39 * s, w, 22 * s, "Lap", () => { laps.Add(SwElapsed); if (laps.Count > 99) laps.RemoveAt(0); });
            else if (swOn) CardButton(c, right - w - 6, r.Top + 39 * s, w, 22 * s, "Reset", SwReset);

            // The strip: running timers on the left (tap to cancel), quick adds on the right.
            float x = r.Left + 18, tw = 58 * s, cy = r.Top + 71 * s;
            foreach (ExtraTimer t in extraTimers)
            {
                ExtraTimer timer_ = t;
                CardButton(c, x + tw, cy, tw, 22 * s, Clock(Math.Max(0, (t.End - DateTime.Now).TotalSeconds)) + " ×", () => extraTimers.Remove(timer_));
                x += tw + 6;
            }
            if (extraTimers.Count >= 3) return;
            float ax = right;
            foreach (int m in new[] { 10, 5, 1 })
            {
                int min = m;
                if (ax - 38 * s < x) break;
                CardButton(c, ax, cy, 38 * s, 22 * s, "+" + m, () => extraTimers.Add(new ExtraTimer { Minutes = min, End = DateTime.Now.AddMinutes(min) }));
                ax -= 38 * s + 6;
            }
        }

        // The editor: presets, two text fields (click one, then type) and a progress slider.
        internal sealed class LiveView : SheetView
        {
            public override string Title { get { return "Live activity"; } }
            public override string Symbol { get { return "hourglass"; } }
            public override Color Tint { get { return SysGreen; } }
            int field; // 0 name, 1 detail

            readonly LineInput[] inputs = { new LineInput(40), new LineInput(40) };
            public override int RefreshMs { get { return 530; } }

            void SyncInputs() { inputs[0].Sync(LiveActivity.Name); inputs[1].Sync(LiveActivity.Detail); }

            public override bool Key(Keys key)
            {
                if (key == Keys.Tab || key == Keys.Enter) { field = 1 - field; S.Changed(); return true; }
                SyncInputs();
                string before = inputs[field].Text;
                if (!inputs[field].Key(key)) return false;
                if (inputs[field].Text != before) Put(inputs[field].Text); else S.Changed();
                return true;
            }

            public override void Typed(char ch)
            {
                SyncInputs();
                inputs[field].Type(ch);
                Put(inputs[field].Text);
            }
            void Put(string text)
            {
                if (!LiveActivity.Active) LiveActivity.Start("");
                if (field == 0) LiveActivity.Name = text; else LiveActivity.Detail = text;
                LiveActivity.Save();
                S.Changed();
            }

            public override void Draw(Graphics g, RectangleF p, int a)
            {
                float s = S.Ds, left = p.Left + 18, w = p.Width - 36, y = p.Top + 6 * s;
                string[] presets = { "Delivery", "Ride", "Match", "Task" };
                float cw = (w - 24) / 4;
                for (int i = 0; i < 4; i++)
                {
                    string preset = presets[i];
                    S.Button(g, new RectangleF(left + i * (cw + 8), y, cw, 30 * s), preset, SysGreen, a, () => { LiveActivity.Start(preset); field = 1; S.Changed(); });
                }
                y += 46 * s;
                string[] labels = { "NAME", "SCORE OR STATUS" };
                for (int i = 0; i < 2; i++)
                {
                    int n = i;
                    S.Say(g, labels[i], S.Small, S.Gray(a), new RectangleF(left + 4, y, w, 18 * s)); y += 20 * s;
                    var box = new RectangleF(left, y, w, 34 * s);
                    S.Round(g, box, 10 * s, field == i ? IslandSheet.A(Color.FromArgb(60, 255, 255, 255), a) : S.Fill(a));
                    inputs[i].Sync(i == 0 ? LiveActivity.Name : LiveActivity.Detail);
                    inputs[i].Draw(g, new RectangleF(box.Left + 12, box.Top, box.Width - 24, box.Height), S.Row, S.White(a), IslandSheet.A(SysGreen, a), S.Faint(a), null, field == i);
                    S.AddHit(Rectangle.Round(box), () => { field = n; inputs[n].Click(S.Pointer.X); S.Changed(); });
                    y += 46 * s;
                }
                S.Say(g, "PROGRESS  " + LiveActivity.Percent + "%", S.Small, S.Gray(a), new RectangleF(left + 4, y, w, 18 * s)); y += 28 * s;
                S.Slider(g, new RectangleF(left + 6, y, w - 12, 8 * s), LiveActivity.Percent / 100f, IslandSheet.A(SysGreen, a), a,
                    v => { if (!LiveActivity.Active) LiveActivity.Start("Task"); LiveActivity.Percent = (int)Math.Round(v * 100); LiveActivity.Save(); });
                y += 34 * s;
                if (LiveActivity.Active) S.Button(g, new RectangleF(left, y, w, 32 * s), "End activity", SysRed, a, () => { LiveActivity.End(); S.Changed(); });
            }
        }
    }
}
