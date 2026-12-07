// Smart Stack "Shortcuts" card in the style of Lenovo Vantage: battery conservation and rapid charge as round
// buttons, plus a pop-up when the charge mode changes elsewhere. Settings (dock.txt): island-lenovo (default on only
// when the Lenovo driver answers), island-lenovo-pop.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandForm
    {
        const int ToastLenovo = 41;
        static bool LenovoOn { get { return SetCfg.GetBool("island-lenovo", lenovoDetected); } }
        static volatile bool lenovoDetected;

        // Order of the buttons.
        const int LvSave = 0, LvRapid = 1, LvSaver = 2;
        static readonly string[] lvLabel = { "Conservation", "Rapid Charge", "Battery Saver" };
        static readonly string[] lvGlyph = { "leaf", "bolt", "saver" };
        static readonly Color lvYellow = Color.FromArgb(255, 214, 10); // Windows' saver, iOS Low Power yellow
        bool lvSaverOn, lvSaverLive;
        static readonly Color lvBlue = Color.FromArgb(147, 197, 250); // Vantage's "on" blue
        static readonly Color[] lvTint = { Color.FromArgb(48, 209, 88), Color.FromArgb(255, 159, 10) }; // pop-up

        readonly Spring[] lvAnim = { new Spring(0), new Spring(0), new Spring(0) };
        ChargeMode lvCharge = ChargeMode.Unknown;   // shown by the buttons
        ChargeMode lvSeen = ChargeMode.Unknown;     // last read, for the pop-up
        volatile bool lvBusy;
        DateTime lvRead = DateTime.MinValue;
        string lvNote;
        DateTime lvNoteUntil;

        int LenovoH { get { return (int)(106 * Ds); } }

        void RegisterLenovoCard()
        {
            IslandStack.Register(new IslandCard("lenovo", 55, () => LenovoOn, s => LenovoH, DrawLenovo));
        }

        // From TickFeatures: reads often while the panel is open, otherwise every few seconds for the pop-up.
        void TickLenovo()
        {
            double every = mode == Mode.Panel ? 2 : 5;
            if (lvBusy || (DateTime.Now - lvRead).TotalSeconds < every) return;
            lvRead = DateTime.Now;
            LenovoRun(null);
        }

        // Runs an optional change and then re-reads the mode, off the UI thread.
        void LenovoRun(Func<bool> change)
        {
            lvBusy = true;
            Task.Run(() =>
            {
                bool ok = true;
                ChargeMode charge = ChargeMode.Unknown;
                bool saverOn = false, saverLive = false;
                try { saverLive = BatterySaver.Live; saverOn = BatterySaver.IsOn; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                try
                {
                    if (change != null) ok = change();
                    lenovoDetected = Lenovo.Available;
                    if (lenovoDetected && LenovoOn) charge = Lenovo.ReadCharge();
                }
                catch (Exception e) { ok = false; Program.Log(e); }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        lvBusy = false;
                        lvSaverOn = saverOn; lvSaverLive = saverLive;
                        LenovoApply(charge);
                        if (!ok) { lvNote = "The PC did not accept that change"; lvNoteUntil = DateTime.Now.AddSeconds(4); }
                        Wake();
                    });
                }
                catch { lvBusy = false; }
            });
        }

        void LenovoApply(ChargeMode charge)
        {
            ChargeMode before = lvSeen;
            lvCharge = lvSeen = charge;
            // Changes made elsewhere (Lenovo Vantage). ShowToast does nothing while the panel is open.
            if (before == ChargeMode.Unknown || charge == ChargeMode.Unknown || before == charge || !SetCfg.GetBool("island-lenovo-pop", true)) return;
            bool on = charge != ChargeMode.Normal;
            int i = (on ? charge : before) == ChargeMode.Rapid ? LvRapid : LvSave;
            ShowToast(i == LvRapid ? "Rapid Charge" : "Conservation", on ? "On" : "Off", on ? lvTint[i] : Color.White,
                ToastLenovo, -1, 2.2, lvGlyph[i], null);
        }

        void LenovoClick(int i)
        {
            lastHover = DateTime.Now;
            if (i == LvSaver) { SaverClick(); return; }
            if (lvBusy || lvCharge == ChargeMode.Unknown) return;
            ChargeMode mine = i == LvSave ? ChargeMode.Conservation : ChargeMode.Rapid;
            ChargeMode want = lvCharge == mine ? ChargeMode.Normal : mine;
            lvCharge = want; // optimistic; the read after the change corrects it
            lvSeen = ChargeMode.Unknown; // our own change: no pop-up
            lvNote = want == ChargeMode.Conservation ? "Charging stops around 60-80% to protect the battery" : null;
            lvNoteUntil = DateTime.Now.AddSeconds(4);
            LenovoRun(() => Lenovo.SetCharge(want));
            Wake();
        }

        void SaverClick()
        {
            if (lvBusy) return;
            bool want = !lvSaverOn;
            lvSaverOn = want; // optimistic; the read after the change corrects it
            lvNote = want && SystemInfo.OnAc ? "Battery Saver starts when you unplug" : null;
            lvNoteUntil = DateTime.Now.AddSeconds(4);
            LenovoRun(() => { BatterySaver.Set(want); return true; });
            Wake();
        }

        bool LenovoLit(int i) { return i == LvSaver ? lvSaverOn || lvSaverLive : lvCharge == (i == LvSave ? ChargeMode.Conservation : ChargeMode.Rapid); }

        readonly Spring[] lvPress = { new Spring(0), new Spring(0), new Spring(0) };
        readonly float[] lvPressTo = new float[3];

        bool StepLenovo(double dt)
        {
            bool busy = false;
            for (int i = 0; i < lvAnim.Length; i++)
            {
                double to = LenovoLit(i) ? 1 : 0;
                if (lvAnim[i].IsSettled(to, 0.004)) lvAnim[i].Snap(to);
                else { lvAnim[i].Step(to, 20, 0.8, dt); busy = true; }
                double pt = lvPressTo[i];
                if (lvPress[i].IsSettled(pt, 0.004)) lvPress[i].Snap(pt);
                else { lvPress[i].Step(pt, 40, 0.8, dt); busy = true; }
            }
            return busy;
        }

        // iOS-style tiles: rounded squares in an even row, tinted and filled when on, grey when off, label below.
        void DrawLenovo(IslandCardContext c, RectangleF r)
        {
            Graphics g = c.G;
            float s = c.Scale;
            var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
            r = new RectangleF(r.Left, r.Top + 6 * s, r.Width, r.Height); // title, tiles and labels centred in the card
            CardHeader(c, new RectangleF(r.Left, r.Top - 2 * s, r.Width, r.Height), "battery", "Shortcuts", SysGreen);
            bool large = IslandCfg.TileScale > 1; // less side room: the labels need it
            float edge = large ? 4 : 18, d = 34 * s, slot = (r.Width - 2 * edge) / 3f, top = r.Top + 29 * s;
            Color[] tint = { SysGreen, SysOrange, lvYellow };
            for (int i = 0; i < 3; i++)
            {
                bool usable = i == LvSaver || lvCharge != ChargeMode.Unknown;
                float cx = r.Left + edge + slot * (i + 0.5f);
                var o = new RectangleF(cx - d / 2f, top, d, d);
                float k = (float)Math.Max(0, Math.Min(1, lvAnim[i].Value));
                bool down = !PressFx.On && usable && Control.MouseButtons == MouseButtons.Left && o.Contains(c.Cursor);
                lvPressTo[i] = down ? 1f : 0f;
                float pk = (float)Math.Max(0, Math.Min(1, lvPress[i].Value));
                float sc = 1f - 0.06f * pk;
                Color off = Color.FromArgb(46, 255, 255, 255), on = tint[i];
                Color fill = Color.FromArgb((int)(off.A + (255 - off.A) * k), (int)(off.R + (on.R - off.R) * k), (int)(off.G + (on.G - off.G) * k), (int)(off.B + (on.B - off.B) * k));
                GraphicsState st = g.Save();
                g.TranslateTransform(cx, top + d / 2f);
                g.ScaleTransform(sc, sc);
                g.TranslateTransform(-cx, -(top + d / 2f));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Layered.RoundedRect(o, 10 * s))
                {
                    using (var b = new SolidBrush(c.Fade(fill))) g.FillPath(b, path);
                    if (!PressFx.On && usable && o.Contains(c.Cursor)) using (var b = new SolidBrush(c.Fade(Color.FromArgb(22, 255, 255, 255)))) g.FillPath(b, path);
                    if (pk > 0.01f) using (var b = new SolidBrush(c.Fade(Color.FromArgb((int)(40 * pk), 0, 0, 0)))) g.FillPath(b, path);
                }
                // white glyph; dark on the yellow tile; it pops a little while the state changes
                float pop = 1f + 0.15f * (float)Math.Sin(Math.PI * k);
                Color dark = i == LvSaver ? Color.FromArgb(40, 40, 40) : Color.White;
                Color ink = Color.FromArgb(usable ? 255 : 80, (int)(255 + (dark.R - 255) * k), (int)(255 + (dark.G - 255) * k), (int)(255 + (dark.B - 255) * k));
                if (i == LvSaver) IslandSharp.Cc(g, "saver", cx, top + d / 2f, d / 40f * pop, c.Fade(ink));
                else LenovoGlyph(g, lvGlyph[i], cx, top + d / 2f, d / 40f * pop, c.Fade(ink));
                g.Restore(st);
                g.DrawStringAA(lvLabel[i], nameFont, usable ? (k > 0.5f ? c.White : c.Gray) : c.Gray, new RectangleF(cx - slot / 2f, o.Bottom + 7 * s, slot, 16 * s), center);
                int index = i;
                if (usable) c.AddHit(Rectangle.Round(new RectangleF(cx - slot / 2f, o.Top, slot, d + 23 * s)), () => LenovoClick(index));
            }
            string note = DateTime.Now < lvNoteUntil && lvNote != null ? lvNote
                : !lenovoDetected ? (Lenovo.IsLenovoPc ? "Lenovo power driver not available" : "Charge modes need a Lenovo PC") : null;
            if (note != null) g.DrawStringAA(note, nameFont, c.Gray, new RectangleF(r.Left + 10, top + d + 22 * s, r.Width - 20, 14 * s), center);
        }

        static void LenovoGlyph(Graphics g, string name, float cx, float cy, float scale, Color color)
        {
            IslandSharp.Run(g, cx, cy, 30 * scale, color, (o, x, y, k) => LenovoGlyphArt(o, name, x, y, scale, k));
        }

        static void LenovoGlyphArt(Graphics g, string name, float cx, float cy, float scale, Color color)
        {
            if (name == "bolt") { IslandGlyphs.Draw(g, name, cx, cy, scale, color); return; }
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(scale, scale);
            using (var b = new SolidBrush(color))
            using (var p = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var leaf = new GraphicsPath())
            {
                leaf.AddBezier(-6f, 5f, -10f, -4f, -1f, -8f, 9f, -9f);
                leaf.AddBezier(9f, -9f, 9f, 2f, 3f, 10f, -6f, 5f);
                g.FillPath(b, leaf);
                g.DrawLine(p, -9f, 9f, -6f, 5f);
            }
            g.Restore(state);
        }
    }

    sealed partial class SettingsForm
    {
        void LenovoSettings()
        {
            Head("Lenovo shortcuts");
            SetCard c = NewCard();
            HubToggle(c, "Shortcuts card (conservation mode, rapid charge)", "island-lenovo", Lenovo.Available);
            HubToggle(c, "Pop-up when the charge mode changes", "island-lenovo-pop", true);
            Note(Lenovo.Available ? "Conservation mode limits charging to protect the battery."
                : "Unavailable: no Lenovo power driver on this PC.");
        }
    }
}
