// The island's typing box: it springs out of the island pill, takes the keyboard, and holds either Quick Note
// (with the saved notes under it) or Calculate. A separate window because the island itself never takes focus.
// Return saves / copies the answer, Tab switches, Esc or clicking elsewhere closes.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class IslandEntry : Form
    {
        static IslandEntry open;
        public static bool IsOpen { get { return open != null && !open.IsDisposed && !open.handedBack; } }
        public static Action HandBack; // the island draws its idle pill and shows again, before the box goes away
        bool handedBack;

        public static void Open(bool calc, int startW, int startH, int idleW, int idleH, float scale)
        {
            if (IsOpen) { open.SetTab(calc); open.TakeFocus(); return; }
            if (open != null && !open.IsDisposed) open.Close();
            open = new IslandEntry(calc, startW, startH, idleW, idleH, scale);
            IntPtr created = open.Handle;
            open.Redraw(); // a layered window shows what was last presented: draw before it appears
            open.Show();
            open.TakeFocus();
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        readonly float Ds;
        readonly int idleW, idleH, canvasW, canvasH;
        bool calc, closing, allSelected, translating;
        string text = "", result, resultNote = "", message = "";
        int caret;
        readonly List<string[]> history = new List<string[]>(); // question, answer (this session)
        static readonly List<string[]> saved = new List<string[]>();
        Spring sw, sh;
        double targetW, targetH;
        readonly Timer timer = new Timer { Interval = 15 };
        readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        double lastT;
        VsyncDriver frames; // the open / resize springs run once per display refresh; the timer only covers rest
        int blink;
        Surface surface;
        readonly List<KeyValuePair<Rectangle, Action>> hits = new List<KeyValuePair<Rectangle, Action>>();
        readonly Font input = Typography.Text(13f);
        readonly Font small = Typography.Text(9f, Weight.Medium);
        readonly Font body = Typography.Secondary();
        readonly Font big = Typography.Display(20f, Weight.Semibold);
        Action onFx;

        readonly float us = IslandCfg.Scale; // the island's user size
        new Point PointToClient(Point screenPoint) { Point p = base.PointToClient(screenPoint); return new Point((int)(p.X / us), (int)(p.Y / us)); }

        IslandEntry(bool calc, int startW, int startH, int idleW, int idleH, float scale)
        {
            this.calc = calc; this.idleW = idleW; this.idleH = idleH; Ds = scale;
            canvasW = (int)(440 * Ds) + 24; canvasH = (int)(340 * Ds) + 24;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = "MacDock island entry";
            Rectangle screen = TopBar.BarScreen().Bounds;
            int winW = (int)Math.Ceiling(canvasW * us), winH = (int)Math.Ceiling(canvasH * us);
            Bounds = new Rectangle(screen.Left + (screen.Width - winW) / 2, screen.Top, winW, winH);
            history.AddRange(saved);
            sw = new Spring(startW); sh = new Spring(Math.Min(startH, canvasH - 12));
            Retarget();
            onFx = () => { try { BeginInvoke((Action)(() => { Evaluate(); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } };
            IslandCalc.Updated += onFx;
            timer.Tick += (s, e) => Step();
            timer.Start();
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x8; return cp; } // layered, tool window, topmost
        }

        void TakeFocus() { Activate(); SetForegroundWindow(Handle); Focus(); }

        double lostAt = -1;

        // Focus can blink away for an instant right after opening, so close only if it stays away.
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            lostAt = watch.Elapsed.TotalSeconds;
            timer.Interval = 15;
        }

        void CheckFocus()
        {
            if (lostAt < 0 || closing || watch.Elapsed.TotalSeconds - lostAt < 0.35) return;
            lostAt = -1;
            if (Win32.GetForegroundWindow() == Handle) { Activate(); Focus(); return; }
            Program.Log("island entry closed: focus moved at " + (int)watch.ElapsedMilliseconds + " ms");
            Dismiss();
        }

        void Dismiss()
        {
            if (closing) return;
            closing = true;
            targetW = idleW; targetH = idleH;
            timer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                IslandCalc.Updated -= onFx;
                saved.Clear(); saved.AddRange(history);
                timer.Dispose();
                if (frames != null) frames.Dispose();
                if (fx != null) fx.Dispose();
                if (surface != null) surface.Dispose();
            }
            if (open == this) open = null;
            base.Dispose(disposing);
        }

        void SetTab(bool toCalc)
        {
            if (calc == toCalc) return;
            calc = toCalc;
            text = ""; caret = 0; allSelected = false; message = "";
            Evaluate();
        }

        int Rows { get { return calc ? Math.Min(4, history.Count) : Math.Min(5, IslandNotes.Count); } }

        void Retarget()
        {
            if (closing) return;
            targetW = 440 * Ds;
            double h = 44 + 44 + 24;           // tabs, field, hint line
            if (calc && (result != null || translating)) h += 40;
            h += Rows * 28 + 10;
            targetH = h * Ds;
        }

        void Step()
        {
            double now = watch.Elapsed.TotalSeconds, dt = Math.Min(0.05, Math.Max(0.001, now - lastT));
            lastT = now;
            CheckFocus();
            sw.Step(targetW, 19, 1.0, dt);
            sh.Step(targetH, 19, 1.0, dt);
            if (closing && sw.Value < idleW + 3 && sh.Value < idleH + 3)
            {
                if (frames != null) frames.Sleep();
                timer.Stop();
                handedBack = true;
                if (HandBack != null) HandBack();
                Close();
                return;
            }
            bool settled = sw.IsSettled(targetW, 0.3) && sh.IsSettled(targetH, 0.3);
            if (settled) { sw.Snap(targetW); sh.Snap(targetH); }
            if (settled)
            {
                if (frames != null) frames.Sleep();
                timer.Interval = 100; timer.Start();
            }
            else
            {
                if (frames == null) frames = new VsyncDriver(this, Step);
                timer.Stop();
                if (!frames.Active) frames.Wake();
            }
            if (!settled || ++blink % 5 == 0) Redraw();
        }

        // ---------- input ----------

        void Evaluate()
        {
            if (calc && !translating)
            {
                if (text.Trim().Length == 0) { result = null; resultNote = ""; }
                else result = IslandCalc.Evaluate(text, out resultNote);
            }
            else if (!calc)
            {
                result = null; resultNote = "";
                IslandNote n = IslandNotes.Parse(text, DateTime.Now);
                if (n != null && n.Due != DateTime.MinValue) resultNote = "Reminder: " + n.When;
            }
            Retarget();
            Changed();
        }

        void Changed() { blink = 0; Redraw(); if (!closing && (frames == null || !frames.Active)) { timer.Interval = 15; timer.Start(); } }

        void Submit()
        {
            if (text.Trim().Length == 0) return;
            if (!calc)
            {
                IslandNote n = IslandNotes.Add(text);
                if (n == null) return;
                message = n.Due == DateTime.MinValue ? "Note saved" : "Reminder set for " + n.When;
                text = ""; caret = 0; Evaluate();
                return;
            }
            if (IslandCalc.IsTranslation(text))
            {
                if (translating) return;
                translating = true; result = "Translating…"; resultNote = ""; Retarget(); Changed();
                string asked = text;
                IslandCalc.Translate(asked, (answer, note) =>
                {
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            translating = false; result = answer; resultNote = note;
                            if (answer != null) Keep(asked, answer);
                            Retarget(); Changed();
                        }));
                    }
                    catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                });
                return;
            }
            if (result == null) return;
            Keep(text, result);
            Copy(result);
            Retarget(); Changed();
        }

        void Keep(string q, string a)
        {
            history.RemoveAll(h => h[0] == q);
            history.Insert(0, new[] { q, a });
            if (history.Count > 12) history.RemoveAt(history.Count - 1);
        }

        void Copy(string s)
        {
            try { Clipboard.SetText(s, TextDataFormat.UnicodeText); message = "Copied " + (s.Length > 30 ? s.Substring(0, 29) + "…" : s); }
            catch { message = "Clipboard is busy"; }
            Changed();
        }

        void Insert(string s)
        {
            if (allSelected) { text = ""; caret = 0; allSelected = false; }
            if (text.Length + s.Length > 300) s = s.Substring(0, Math.Max(0, 300 - text.Length));
            text = text.Insert(caret, s);
            caret += s.Length;
            message = "";
            Evaluate();
        }

        int WordStart()
        {
            int i = caret;
            while (i > 0 && text[i - 1] == ' ') i--;
            while (i > 0 && text[i - 1] != ' ') i--;
            return i;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (closing) return true;
            bool ctrl = (keyData & Keys.Control) != 0 && (keyData & Keys.Alt) == 0; // AltGr types characters
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Escape: Dismiss(); return true;
                case Keys.Return: Submit(); return true;
                case Keys.Tab: if (calc ? IslandNotes.On : IslandCalc.On) SetTab(!calc); return true;
                case Keys.Left: caret = allSelected ? 0 : ctrl ? WordStart() : Math.Max(0, caret - (caret > 1 && char.IsLowSurrogate(text[caret - 1]) ? 2 : 1)); allSelected = false; Changed(); return true;
                case Keys.Right: caret = allSelected || ctrl ? text.Length : Math.Min(text.Length, caret + (caret < text.Length - 1 && char.IsHighSurrogate(text[caret]) ? 2 : 1)); allSelected = false; Changed(); return true;
                case Keys.Home: caret = 0; allSelected = false; Changed(); return true;
                case Keys.End: caret = text.Length; allSelected = false; Changed(); return true;
                case Keys.Back:
                case Keys.Delete:
                    if (allSelected) { text = ""; caret = 0; allSelected = false; }
                    else if ((keyData & Keys.KeyCode) == Keys.Back && caret > 0)
                    {
                        int from = ctrl ? WordStart() : caret - (caret > 1 && char.IsLowSurrogate(text[caret - 1]) ? 2 : 1);
                        text = text.Remove(from, caret - from); caret = from;
                    }
                    else if ((keyData & Keys.KeyCode) == Keys.Delete && caret < text.Length)
                        text = text.Remove(caret, caret < text.Length - 1 && char.IsHighSurrogate(text[caret]) ? 2 : 1);
                    message = ""; Evaluate(); return true;
                case Keys.A: if (ctrl) { allSelected = text.Length > 0; Changed(); return true; } break;
                case Keys.C:
                case Keys.X:
                    if (ctrl)
                    {
                        string s = allSelected ? text : (result ?? text);
                        if (s.Length > 0) Copy(s);
                        if ((keyData & Keys.KeyCode) == Keys.X && allSelected) { text = ""; caret = 0; allSelected = false; Evaluate(); }
                        return true;
                    }
                    break;
                case Keys.V:
                    if (ctrl)
                    {
                        try { if (Clipboard.ContainsText()) Insert(Clipboard.GetText().Replace("\r", "").Replace('\n', ' ').Replace('\t', ' ').Trim()); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                        return true;
                    }
                    break;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (closing || char.IsControl(e.KeyChar)) return;
            Insert(e.KeyChar.ToString());
            e.Handled = true;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            e = new MouseEventArgs(e.Button, e.Clicks, (int)(e.X / us), (int)(e.Y / us), e.Delta); // unscaled, like the layout
            base.OnMouseUp(e);
            if (fx != null) fx.Up();
            if (closing || e.Button != MouseButtons.Left) return;
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].Key.Contains(e.Location)) { Fx.Fade(surface); hits[i].Value(); return; }
        }

        // ---------- drawing ----------

        void Redraw()
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (surface == null) surface = IslandCfg.NewSurface(Width, Height);
            hits.Clear();
            using (Graphics g = surface.Begin())
            {
                g.ScaleTransform(us, us);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Typography.Prepare(g);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float w = (float)sw.Value, h = (float)sh.Value;
                var pill = new RectangleF((canvasW - w) / 2f, 4, w, h);
                float radius = Math.Min(pill.Height / 2f, 28f);
                IslandGlass.Shadow(g, pill, radius, (float)((w - 120 * Ds) / (targetW - 120 * Ds)));
                using (var path = Layered.RoundedRect(pill, radius))
                using (var fill = new SolidBrush(Color.Black))
                {
                    g.FillPath(fill, path);
                }
                double open = closing ? 0 : Math.Max(0, Math.Min(1, (w - 120 * Ds) / (targetW - 120 * Ds)));
                if (open > 0.05)
                {
                    g.SetClip(RectangleF.Inflate(pill, -1, -1));
                    DrawContent(g, new RectangleF((float)Math.Round((canvasW - targetW) / 2), 4, (float)targetW, (float)targetH), (int)(255 * open * open));
                }
            }
            float gw = (float)sw.Value, gh = (float)sh.Value;
            IslandGlass.Apply(this, surface, new RectangleF((canvasW - gw) / 2f, 4, gw, gh), Math.Min(gh / 2f, 28f), closing ? 0 : (gw - 120 * Ds) / (targetW - 120 * Ds), us);
            if (fx != null) fx.Apply(surface, us, new Rectangle(0, 0, surface.Width, surface.Height));
            surface.Present(Handle, Left, Top);
        }

        static Color A(Color c, int alpha) { return Color.FromArgb(c.A * alpha / 255, c); }

        void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var path = Layered.RoundedRect(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, path);
        }

        void DrawContent(Graphics g, RectangleF p, int a)
        {
            using (var white = new SolidBrush(A(Color.White, a)))
            using (var gray = new SolidBrush(A(Color.FromArgb(150, 255, 255, 255), a)))
            using (var dim = new SolidBrush(A(Color.FromArgb(90, 255, 255, 255), a)))
            using (var accent = new SolidBrush(A(calc ? Color.FromArgb(255, 159, 10) : Color.FromArgb(255, 214, 10), a)))
            using (var left = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var right = new StringFormat(left) { Alignment = StringAlignment.Far })
            using (var mid = new StringFormat(left) { Alignment = StringAlignment.Center })
            {
                float y = p.Top + 10 * Ds;

                // segmented control
                var names = new List<string>();
                if (IslandNotes.On) names.Add("Quick Note");
                if (IslandCalc.On) names.Add("Calculate");
                float tw = 110 * Ds, th = 24 * Ds, tx = p.Left + (p.Width - names.Count * tw) / 2f;
                foreach (string name in names)
                {
                    bool isCalc = name == "Calculate";
                    var r = new RectangleF(tx, y, tw, th);
                    if (isCalc == calc) Fill(g, r, th / 2f, A(Color.FromArgb(56, 255, 255, 255), a));
                    g.DrawStringAA(name, small, isCalc == calc ? white : gray, r, mid);
                    hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(r), () => SetTab(isCalc)));
                    tx += tw;
                }
                y += 34 * Ds;

                // field
                var field = new RectangleF(p.Left + 16, y, p.Width - 32, 36 * Ds);
                Fill(g, field, 12, A(Color.FromArgb(30, 255, 255, 255), a));
                var inner = new RectangleF(field.Left + 12, field.Top, field.Width - 24, field.Height);
                if (!calc)
                {
                    // iOS-style Done: saves what is typed and closes (Esc closes without saving)
                    var done = new RectangleF(field.Right - 56 * Ds, field.Top, 52 * Ds, field.Height);
                    g.DrawStringAA("Done", small, accent, done, mid);
                    hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(done), () => { Submit(); Dismiss(); }));
                    inner.Width -= 52 * Ds;
                }
                string shown = Typography.Safe(text);
                Font f = Typography.FontFor(input, shown);
                if (shown.Length != text.Length) shown = text; // keep the caret in step
                if (text.Length == 0)
                    g.DrawStringAA(calc ? "12% of 80,  10 km to mi,  $20 to inr" : "Note, or “call Sam in 20 min”", input, dim, inner, left);
                var st = g.Save();
                g.SetClip(RectangleF.Inflate(inner, 2, 0), CombineMode.Intersect);
                using (var typo = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
                {
                    typo.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                    float cx = caret == 0 ? 0 : g.MeasureString(shown.Substring(0, caret), f, 100000, typo).Width;
                    float all = text.Length == 0 ? 0 : g.MeasureString(shown, f, 100000, typo).Width;
                    float scroll = Math.Max(0, cx - inner.Width + 4);
                    if (allSelected) Fill(g, new RectangleF(inner.Left - scroll - 2, field.Top + 7 * Ds, all + 4, field.Height - 14 * Ds), 4, A(Color.FromArgb(150, 10, 132, 255), a));
                    g.DrawStringAA(shown, f, white, new RectangleF(inner.Left - scroll, inner.Top, all + 20, inner.Height), typo);
                    if (blink % 10 < 5) g.FillRectangle(accent, inner.Left - scroll + cx, field.Top + 9 * Ds, 2, field.Height - 18 * Ds);
                }
                g.Restore(st);
                y += 40 * Ds;

                if (calc && (result != null || translating))
                {
                    var r = new RectangleF(p.Left + 22, y, p.Width - 44, 38 * Ds);
                    string t = Typography.Safe(result ?? "");
                    Font rf = g.MeasureString(t, big).Width > r.Width ? input : big;
                    g.DrawStringAA(t, Typography.FontFor(rf, t), accent, r, right);
                    string value = result;
                    if (value != null) hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(r), () => Copy(value)));
                    y += 40 * Ds;
                }

                string hint = message.Length > 0 ? message : resultNote.Length > 0 ? resultNote : calc ? "Return copies the answer" : "Return saves  ·  add “at 5pm” for a reminder";
                g.DrawStringAA(Typography.Safe(hint), small, gray, new RectangleF(p.Left + 22, y, p.Width - 44, 20 * Ds), left);
                y += 24 * Ds;

                float row = 28 * Ds;
                Point cur = PointToClient(Cursor.Position);
                for (int i = 0; i < Rows; i++, y += row)
                {
                    var r = new RectangleF(p.Left + 12, y, p.Width - 24, row - 2);
                    bool hot = r.Contains(cur);
                    if (hot && !PressFx.On) Fill(g, r, 9, A(Color.FromArgb(30, 255, 255, 255), a));
                    if (calc)
                    {
                        string q = Typography.Safe(history[i][0]), ans = Typography.Safe(history[i][1]), raw = history[i][1];
                        g.DrawStringAA(q, Typography.FontFor(body, q), gray, new RectangleF(r.Left + 10, r.Top, r.Width * 0.5f, r.Height), left);
                        g.DrawStringAA(ans, Typography.FontFor(body, ans), white, new RectangleF(r.Left + 10 + r.Width * 0.5f, r.Top, r.Width * 0.5f - 20, r.Height), right);
                        hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(r), () => Copy(raw)));
                    }
                    else
                    {
                        IslandNote n = IslandNotes.Items[i];
                        string t = Typography.Safe(n.Text);
                        float ww = n.When.Length > 0 ? 120 * Ds : 0;
                        g.DrawStringAA(t, Typography.FontFor(body, t), white, new RectangleF(r.Left + 10, r.Top, r.Width - 40 - ww, r.Height), left);
                        if (ww > 0) g.DrawStringAA(n.When, small, n.Due > DateTime.Now ? (Brush)accent : gray, new RectangleF(r.Right - 30 - ww, r.Top, ww, r.Height), right);
                        string whole = n.Text;
                        hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(r), () => Copy(whole)));
                        var x = new RectangleF(r.Right - 24, r.Top + (r.Height - 16) / 2f, 16, 16);
                        using (var pen = new Pen(A(Color.FromArgb(hot ? 230 : 90, 255, 255, 255), a), 1.5f))
                        {
                            g.DrawLine(pen, x.Left + 4, x.Top + 4, x.Right - 4, x.Bottom - 4);
                            g.DrawLine(pen, x.Right - 4, x.Top + 4, x.Left + 4, x.Bottom - 4);
                        }
                        hits.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Round(RectangleF.Inflate(x, 6, 6)), () => { IslandNotes.Remove(n); message = "Deleted"; Retarget(); Changed(); }));
                    }
                }
            }
        }
    }
}
