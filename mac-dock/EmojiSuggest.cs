// "Suggest emoji while typing" (Settings, off by default): after ":" and two letters in another app, a small glass list
// of matching emoji appears at the caret. No keyboard hook: a background thread asks UI Automation for the few
// characters before the caret, only after new input. Enter, Tab, Esc, Up and Down are RegisterHotKey keys that exist
// only while the list is on screen. Password fields are never read, and nothing typed is kept or logged.
// Setting (dock.txt): emoji-typing.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

namespace MacDock
{
    static class EmojiSuggest
    {
        public const string CfgKey = "emoji-typing";
        public static bool On { get { return SetCfg.GetBool(CfgKey, false); } set { SetCfg.SetBool(CfgKey, value); Apply(); } }

        [StructLayout(LayoutKind.Sequential)] struct LastInput { public uint Size, Time; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        sealed class Token { public string Text; public IntPtr Window; public Rectangle Caret; } // Text: ":query"

        static readonly Regex Typed = new Regex(@"(?:^|\s)(:[A-Za-z][A-Za-z_\-]{1,30})$");
        static SuggestList list;
        static volatile int run; // a newer number stops the older thread
        static string dismissed; // Esc: stay away until a different word is typed

        // UI thread: at startup and after the switch changes.
        public static void Apply()
        {
            try
            {
                int mine = ++run;
                if (list != null) list.Away();
                if (!On) return;
                if (list == null) { list = new SuggestList(); var h = list.Handle; }
                var t = new Thread(() => Watch(mine)) { IsBackground = true, Name = "emoji typing" };
                t.SetApartmentState(ApartmentState.MTA);
                t.Start();
            }
            catch (Exception e) { Program.Log("Emoji typing: " + e.Message); }
        }

        static void Watch(int mine)
        {
            uint seen = 0;
            int again = 0; // one more look after the input stops: apps publish their text a little late
            string shown = null;
            int ours = Process.GetCurrentProcess().Id;
            while (mine == run)
            {
                Thread.Sleep(140);
                var input = new LastInput { Size = 8 };
                if (!GetLastInputInfo(ref input)) continue;
                if (input.Time != seen) { seen = input.Time; again = 2; }
                if (again == 0) continue;
                again--;
                Token token = Read(ours);
                string now = token == null ? null : token.Window + token.Text + token.Caret;
                if (now == shown) continue;
                shown = now;
                try { list.BeginInvoke((Action)(() => { if (mine == run) Offer(token); })); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct GuiInfo { public int Size, Flags; public IntPtr Active, Focus, Capture, Menu, Move, Caret; public RECT At; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder name, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] static extern IntPtr SendMessageText(IntPtr h, int msg, IntPtr w, System.Text.StringBuilder l, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object acc);

        static readonly HashSet<IntPtr> woken = new HashSet<IntPtr>();

        // Chromium apps (Chrome, Edge, Electron) build their accessibility tree only once a client has asked for it.
        static void Wake(IntPtr window)
        {
            if (!woken.Add(window)) return;
            IntPtr page = FindWindowEx(window, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
            if (page == IntPtr.Zero) return;
            Guid accessible = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");
            object acc;
            AccessibleObjectFromWindow(page, 0xFFFFFFFC, ref accessible, out acc); // OBJID_CLIENT
            try { AutomationElement.FromHandle(page).FindFirst(TreeScope.Children, Condition.TrueCondition); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // The ":word" that ends at the caret of the focused text field, or null.
        static Token Read(int ours)
        {
            try
            {
                IntPtr window = Win32.GetForegroundWindow();
                if (window == IntPtr.Zero) return null;
                uint pid;
                uint thread = GetWindowThreadProcessId(window, out pid);
                var gui = new GuiInfo(); gui.Size = Marshal.SizeOf(gui);
                GetGUIThreadInfo(thread, ref gui);
                var name = new System.Text.StringBuilder(128);
                if (gui.Focus != IntPtr.Zero) GetClassName(gui.Focus, name, 128);
                string cls = name.ToString().ToUpperInvariant();
                // Classic Windows text boxes answer for themselves (MacDock's own included).
                if (cls == "EDIT" || cls.StartsWith("WINDOWSFORMS10.EDIT")) return ReadEdit(window, gui);
                if (pid == (uint)ours) return null; // MacDock's drawn fields share no text
                Wake(window);
                return ReadAutomation(window, gui);
            }
            catch { return null; } // the field went away, or the app does not answer
        }

        static Token ReadEdit(IntPtr window, GuiInfo gui)
        {
            IntPtr field = gui.Focus, result;
            if ((GetWindowLong(field, -16) & 0x20) != 0) return null; // ES_PASSWORD
            if (SendMessageTimeout(field, 0xD2, IntPtr.Zero, IntPtr.Zero, 2, 100, out result) == IntPtr.Zero || result != IntPtr.Zero) return null; // EM_GETPASSWORDCHAR
            if (SendMessageTimeout(field, 0xB0, IntPtr.Zero, IntPtr.Zero, 2, 100, out result) == IntPtr.Zero) return null; // EM_GETSEL
            int from = (int)((long)result & 0xFFFF), to = (int)(((long)result >> 16) & 0xFFFF);
            if (from != to || to == 0 || to >= 30000) return null;
            var text = new System.Text.StringBuilder(to + 1);
            SendMessageText(field, 0x0D, (IntPtr)(to + 1), text, 2, 100, out result); // WM_GETTEXT
            if (text.Length < to) return null;
            int start = Math.Max(0, to - 34);
            Match m = Typed.Match(text.ToString(start, to - start));
            if (!m.Success) return null;
            Rectangle caret;
            return CaretOf(gui, out caret) ? new Token { Text = m.Groups[1].Value, Window = window, Caret = caret } : null;
        }

        static bool CaretOf(GuiInfo gui, out Rectangle caret)
        {
            var p = new Point(gui.At.L, gui.At.T);
            bool has = gui.Caret != IntPtr.Zero && ClientToScreen(gui.Caret, ref p);
            caret = new Rectangle(p.X, p.Y, 1, Math.Max(1, gui.At.B - gui.At.T));
            return has;
        }

        static Token ReadAutomation(IntPtr window, GuiInfo gui)
        {
            AutomationElement field = AutomationElement.FocusedElement;
            object pattern;
            if (field == null || field.Current.IsPassword || !field.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return null;
            TextPatternRange[] selection = ((TextPattern)pattern).GetSelection();
            if (selection.Length == 0 || selection[0].CompareEndpoints(TextPatternRangeEndpoint.Start, selection[0], TextPatternRangeEndpoint.End) != 0) return null;
            TextPatternRange before = selection[0].Clone();
            before.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -34);
            Match m = Typed.Match(before.GetText(80));
            if (!m.Success) return null;
            // An empty range has no rectangle: measure the character just typed; else the system caret, else the field.
            TextPatternRange last = selection[0].Clone();
            last.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1);
            System.Windows.Rect[] boxes = last.GetBoundingRectangles();
            Rectangle caret;
            if (boxes.Length > 0) { var box = boxes[boxes.Length - 1]; caret = new Rectangle((int)box.Right, (int)box.Top, 1, (int)box.Height); }
            else if (!CaretOf(gui, out caret))
            {
                var all = field.Current.BoundingRectangle;
                if (all.IsEmpty) return null;
                caret = new Rectangle((int)all.Left + 20, (int)all.Top, 1, (int)Math.Min(all.Height, 40));
            }
            return new Token { Text = m.Groups[1].Value, Window = window, Caret = caret };
        }

        static List<EmojiItem> Matches(string query)
        {
            string q = query.Replace('_', ' ').Replace('-', ' ').ToLowerInvariant();
            return EmojiFont.Items.Select(i => new { i, name = i.Name.ToLowerInvariant() })
                .Select(o => new { o.i, rank = o.name.StartsWith(q) ? 0 : o.name.Contains(" " + q) ? 1 : o.name.Contains(q) ? 2 : 3 })
                .Where(o => o.rank < 3).OrderBy(o => o.rank).Select(o => o.i).Where(i => EmojiFont.Has(i.Text)).Take(6).ToList();
        }

        static Token current;

        static void Offer(Token token)
        {
            if (token == null) { dismissed = null; list.Away(); return; }
            if (dismissed != null && token.Text.StartsWith(dismissed)) { list.Away(); return; }
            dismissed = null;
            List<EmojiItem> found = Matches(token.Text.Substring(1));
            if (found.Count == 0 || Win32.GetForegroundWindow() != token.Window) { list.Away(); return; }
            current = token;
            list.Offer(found, token.Caret);
        }

        // key: the key that asked for it (0 for a click), handed back to the app if the word is no longer there.
        static void Take(EmojiItem item, ushort key)
        {
            Token want = current;
            list.Away(); // frees the keys before anything is sent
            int ours = Process.GetCurrentProcess().Id;
            ThreadPool.QueueUserWorkItem(o =>
            {
                Token now = Read(ours);
                var keys = new List<Input>();
                if (want != null && now != null && now.Window == want.Window && now.Text == want.Text)
                {
                    for (int i = 0; i < want.Text.Length; i++) Press(keys, 0x08, '\0');
                    foreach (char c in item.Text) Press(keys, 0, c);
                }
                else if (key != 0) Press(keys, key, '\0');
                if (keys.Count > 0) SendInput((uint)keys.Count, keys.ToArray(), Marshal.SizeOf(typeof(Input)));
            });
        }

        [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public KeyInput Key; public long Pad; }
        [DllImport("user32.dll")] static extern uint SendInput(uint n, Input[] inputs, int size);

        static void Press(List<Input> keys, ushort vk, char c)
        {
            for (int up = 0; up < 2; up++)
                keys.Add(new Input { Type = 1, Key = new KeyInput { Vk = vk, Scan = c, Flags = (uint)((vk == 0 ? 4 : 0) | (up == 1 ? 2 : 0)) } });
        }

        // The list never takes the focus: the app being typed in keeps its caret.
        sealed class SuggestList : Form
        {
            const int Wide = 280, Row = 34, Pad = 6, Radius = 12;
            [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
            [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
            static readonly uint[] Keys0 = { 0x0D, 0x09, 0x1B, 0x26, 0x28 }; // Enter, Tab, Esc, Up, Down

            List<EmojiItem> items = new List<EmojiItem>();
            Surface surface;
            float s = 1;
            int selected;
            bool held;

            public SuggestList()
            {
                FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; AutoScaleMode = AutoScaleMode.None; StartPosition = FormStartPosition.Manual;
            }

            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams
            {
                get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x8; return cp; } // layered, tool, no-activate, topmost
            }

            public void Offer(List<EmojiItem> found, Rectangle caret)
            {
                items = found; selected = 0;
                Screen screen = Screen.FromRectangle(caret);
                float scale = Dpi.Of(screen);
                var size = new Size((int)(Wide * scale), (int)((found.Count * Row + Pad * 2) * scale));
                Rectangle area = screen.WorkingArea;
                int x = Math.Max(area.Left, Math.Min(area.Right - size.Width, caret.X - (int)(20 * scale)));
                int y = caret.Bottom + 6 + size.Height <= area.Bottom ? caret.Bottom + 6 : caret.Top - size.Height - 6;
                if (surface != null && (surface.Width != size.Width || surface.Height != size.Height)) { surface.Dispose(); surface = null; }
                s = scale;
                Bounds = new Rectangle(x, y, size.Width, size.Height);
                if (!Visible) Show();
                Hold(true);
                Redraw();
            }

            public void Away()
            {
                Hold(false);
                if (Visible) Hide();
            }

            void Hold(bool on)
            {
                if (on == held) return;
                held = on;
                for (int i = 0; i < Keys0.Length; i++)
                    if (on) RegisterHotKey(Handle, i + 1, i < 3 ? 0x4000u : 0u, Keys0[i]);
                    else UnregisterHotKey(Handle, i + 1);
            }

            void Redraw()
            {
                if (surface == null) { surface = new Surface(Width, Height); surface.Bitmap.SetResolution(96, 96); }
                using (Graphics g = surface.Begin())
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    Typography.Prepare(g);
                    var edge = new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f);
                    using (GraphicsPath path = Layered.RoundedRect(edge, Radius * s))
                    {
                        int a = LiveBlur.Here ? 215 : 255;
                        using (var b = new SolidBrush(Theme.Light ? Color.FromArgb(a, 246, 246, 249) : Color.FromArgb(a, 36, 37, 43))) g.FillPath(b, path);
                        if (Theme.Light) using (var pen = new Pen(Color.FromArgb(28, 0, 0, 0))) g.DrawPath(pen, path);
                    }
                    if (GlassRim.On) GlassRim.Draw(g, edge, Radius * s, 1f, false, null, GlassRim.Soft);
                    g.ScaleTransform(s, s);
                    using (var format = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        for (int i = 0; i < items.Count; i++)
                        {
                            var row = new RectangleF(Pad, Pad + i * Row, Wide - Pad * 2, Row);
                            if (i == selected)
                                using (GraphicsPath p = Layered.RoundedRect(row, 8))
                                using (var b = new SolidBrush(Color.FromArgb(10, 132, 255))) g.FillPath(b, p);
                            Bitmap picture = EmojiFont.Image(items[i].Text, (int)Math.Round(22 * s));
                            if (picture != null) g.DrawImage(picture, new RectangleF(row.X + 8, row.Y + 6, 22, 22));
                            using (var ink = new SolidBrush(i == selected ? Color.White : Theme.Light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(242, 242, 246)))
                                g.DrawStringAA(items[i].Name, Typography.Text(9.5f), ink, new RectangleF(row.X + 38, row.Y, row.Width - 44, row.Height), format);
                        }
                }
                LiveBlur.Set(this, new GlassShape(new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f), Radius * s));
                surface.Present(Handle, Left, Top, 255);
            }

            int RowAt(int y) { int i = (int)Math.Floor((y / s - Pad) / Row); return i >= 0 && i < items.Count ? i : -1; }

            protected override void OnMouseMove(MouseEventArgs e) { int i = RowAt(e.Y); if (i >= 0 && i != selected) { selected = i; Redraw(); } }
            protected override void OnMouseUp(MouseEventArgs e) { int i = RowAt(e.Y); if (i >= 0 && e.Button == MouseButtons.Left) Take(items[i], 0); }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; } // WM_MOUSEACTIVATE: MA_NOACTIVATE
                if (m.Msg == 0x0312 && Visible)
                {
                    int id = m.WParam.ToInt32() - 1;
                    if (id < 2) Take(items[selected], (ushort)Keys0[id]);
                    else if (id == 2) { dismissed = current == null ? null : current.Text; Away(); }
                    else { selected = (selected + (id == 3 ? items.Count - 1 : 1)) % items.Count; Redraw(); }
                    return;
                }
                base.WndProc(ref m);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && surface != null) { surface.Dispose(); surface = null; }
                base.Dispose(disposing);
            }
        }
    }
}
