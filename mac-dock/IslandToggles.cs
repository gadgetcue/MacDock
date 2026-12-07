// Island quick toggles: Wi-Fi, Bluetooth, Night Light and volume in a strip under the hovered island's header.
// Uses the same calls as Control Center. Setting (dock.txt): island-toggles.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading.Tasks;

namespace MacDock
{
    sealed partial class IslandForm
    {
        static bool TogglesOn { get { return SetCfg.GetBool("island-toggles", true); } }
        static int ToggleH { get { return TogglesOn ? (int)(30 * Ds) + IslandTheme.CardInset + 1 : 0; } }

        // null: not read yet, or Windows exposes no such switch. Order: Wi-Fi, Bluetooth, Night Light.
        readonly bool?[] togState = new bool?[3];
        readonly Spring[] togAnim = { new Spring(0), new Spring(0), new Spring(0) };
        volatile bool togReading;
        DateTime togRead = DateTime.MinValue, togHold = DateTime.MinValue;
        Rectangle togSlider;
        bool togDrag;
        float togVolume;
        bool togMuted;

        void TogglesRefresh()
        {
            if (togReading || (DateTime.Now - togRead).TotalSeconds < 3 || DateTime.Now < togHold) return;
            togReading = true;
            Task.Run(() =>
            {
                var s = new bool?[3];
                try { s[0] = DeviceFeed.RadioOn("WiFi"); s[1] = DeviceFeed.RadioOn("Bluetooth"); s[2] = NightLight.IsOn(); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (DateTime.Now >= togHold) Array.Copy(s, togState, 3);
                        togRead = DateTime.Now; togReading = false; Wake();
                    });
                }
                catch { togReading = false; }
            });
        }

        void ToggleFlip(int i)
        {
            if (togState[i] == null) return;
            bool want = !togState[i].Value;
            togState[i] = want;
            togHold = DateTime.Now.AddSeconds(4); // don't overwrite the new state before Windows catches up
            Task.Run(() =>
            {
                try
                {
                    if (i == 2) NightLight.Set(want);
                    else DeviceFeed.SetRadio(i == 0 ? "WiFi" : "Bluetooth", want);
                }
                catch (Exception e) { Program.Log(e); }
                togRead = DateTime.MinValue;
            });
            Wake();
        }

        bool StepToggles(double dt)
        {
            bool busy = false;
            for (int i = 0; i < 3; i++)
            {
                double to = togState[i] == true ? 1 : 0;
                if (togAnim[i].IsSettled(to, 0.004)) togAnim[i].Snap(to);
                else { togAnim[i].Step(to, 20, 0.8, dt); busy = true; }
            }
            return busy;
        }

        bool ToggleMouseDown(MouseEventArgs e)
        {
            if (!TogglesOn || !togSlider.Contains(e.Location)) return false;
            togDrag = true;
            ToggleSlide(e.X);
            Wake();
            return true;
        }

        bool ToggleMouseMove(MouseEventArgs e)
        {
            if (!togDrag) return false;
            if (e.Button != MouseButtons.Left) { togDrag = false; return false; }
            return true; // Step() follows the pointer once per frame
        }

        bool ToggleMouseUp()
        {
            if (!togDrag) return false;
            togDrag = false;
            Wake();
            return true;
        }

        void ToggleSlide(int x)
        {
            if (togSlider.IsEmpty) return;
            float h = togSlider.Height;
            float v = Math.Max(0, Math.Min(1, (x - togSlider.Left - h / 2f) / Math.Max(1, togSlider.Width - h)));
            lastHover = DateTime.Now;
            if (v == togVolume && !togMuted) return;
            Audio.SetLatest(v);
            togVolume = v;
            togMuted = false;
            dragDirty = true;
        }

        void DrawToggles(Graphics g, RectangleF pill, float y, int alpha)
        {
            TogglesRefresh();
            panelLayout = pill; togY = y; togBand = new RectangleF(pill.Left, pill.Top + y, pill.Width, ToggleH);
            float d = 30 * Ds, gap = 10 * Ds, x = pill.Left + 18, top = pill.Top + y + 2;
            string[] glyph = { "wifi", "bluetooth", "warm" };
            for (int i = 0; i < 3; i++)
            {
                var r = new RectangleF(x + i * (d + gap), top, d, d);
                float k = (float)Math.Max(0, Math.Min(1, togAnim[i].Value));
                Color off = Color.FromArgb(46, 255, 255, 255), on = CcGlyphs.Accent(glyph[i]);
                Color fill = Color.FromArgb((int)(off.A + (255 - off.A) * k), (int)(255 + (on.R - 255) * k), (int)(255 + (on.G - 255) * k), (int)(255 + (on.B - 255) * k));
                int ga = togState[i] == null ? alpha / 3 : alpha;
                using (var b = new SolidBrush(A(fill, ga))) g.FillEllipse(b, r);
                // the glyph pops a little while the state changes
                float pop = 1f + 0.18f * (float)Math.Sin(Math.PI * k);
                IslandSharp.Cc(g, glyph[i], r.X + d / 2f, r.Y + d / 2f, d / 36f * pop, A(Color.White, ga));
                int index = i;
                hits.Add(new Hit { Rect = Rectangle.Round(r), Click = () => ToggleFlip(index) });
            }

            if (!togDrag && !Audio.Writing)
            {
                try { togVolume = Audio.Volume; togMuted = Audio.Muted; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
            float sx = x + 3 * (d + gap) + 4 * Ds;
            var s = new RectangleF(sx, top, pill.Right - 18 - sx, d);
            var mute = new Rectangle((int)s.X, (int)s.Y, (int)d, (int)d);
            hits.Add(new Hit { Rect = mute, Click = () => { try { Audio.Muted = !Audio.Muted; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } } });
            togSlider = new Rectangle((int)(s.X + d), (int)s.Y, (int)(s.Width - d), (int)d);
            float level = togMuted ? 0 : Math.Max(0, Math.Min(1, togVolume));
            var line = new RectangleF(togSlider.Left + d / 2f, s.Y + d / 2f - 3 * Ds, togSlider.Width - d, 6 * Ds);
            Color rest = A(Color.FromArgb(46, 255, 255, 255), alpha), white = A(Color.White, alpha);
            using (var path = Layered.RoundedRect(line, line.Height / 2))
            using (var b = new SolidBrush(rest)) g.FillPath(b, path);
            if (level > 0)
                using (var path = Layered.RoundedRect(new RectangleF(line.X, line.Y, Math.Max(line.Height, line.Width * level), line.Height), line.Height / 2))
                using (var b = new SolidBrush(white)) g.FillPath(b, path);
            if (alpha >= 128) SliderKnob.Draw(g, line, level, togDrag, Ds, white, rest, "toggles", () => { dragDirty = true; Wake(); });
            string speaker = togMuted || togVolume <= 0.001f ? "mute" : togVolume < 0.34f ? "speakerwave1" : togVolume < 0.67f ? "speakerwave2" : "speakerwave";
            IslandSharp.Cc(g, speaker, s.X + d / 2f + 2, s.Y + d / 2f, d / 38f, white);
        }
    }
}
