// The name MacDock shows for the user (profile menu, Settings). Display only: the Windows account is never renamed.
// Saved as "@profile-name = X" in dock.txt; no line = the Windows user name.
using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    static class ProfileName
    {
        const string Key = "profile-name";
        public const int MaxLength = 64;

        public static string Current()
        {
            string v = SetCfg.Get(Key);
            return string.IsNullOrEmpty(v) ? Environment.UserName : v;
        }

        // Empty, or the Windows name itself, goes back to following the Windows name.
        public static void Set(string name)
        {
            string v = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (v.Length > MaxLength) v = v.Substring(0, char.IsHighSurrogate(v[MaxLength - 1]) ? MaxLength - 1 : MaxLength).Trim();
            if (v.Length == 0 || v == Environment.UserName) v = null;
            string old = SetCfg.Get(Key);
            if (v == (string.IsNullOrEmpty(old) ? null : old)) return;
            SetCfg.Set(Key, v, true);
            Avatars.NameChanged(); // repaints the menu bar, Settings sidebar and the initial picture
        }
    }

    // macOS-style text field laid over the name in the profile menu. The menu itself never takes focus, so typing needs
    // this small window of its own. Return saves, Esc cancels, clicking elsewhere saves.
    sealed class NameEditor : Form
    {
        [DllImport("user32.dll")] static extern bool CreateCaret(IntPtr h, IntPtr bitmap, int width, int height);
        [DllImport("user32.dll")] static extern bool ShowCaret(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        readonly TextBox box = new TextBox();
        readonly Action<string> done; // null = cancelled
        bool finished;
        bool boxed; // the older outlined look, still used by the other caller (Clock.cs)

        public NameEditor(Rectangle screen, string text, Font font, bool light, Action<string> done)
            : this(screen, text, font, light, light ? Color.White : Color.FromArgb(30, 30, 32), done)
        {
            boxed = true;
            box.SetBounds(8, box.Top, screen.Width - 16, box.Height);
        }

        public NameEditor(Rectangle screen, string text, Font font, bool light, Color back, Action<string> done)
        {
            this.done = done;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = back; // the menu's own colour, so the field has no visible box
            box.BorderStyle = BorderStyle.None;
            box.BackColor = BackColor;
            box.ForeColor = light ? Color.FromArgb(28, 28, 30) : Color.FromArgb(240, 240, 244);
            box.Font = font; // cached font: not disposed
            box.MaxLength = ProfileName.MaxLength;
            box.Text = text;
            Controls.Add(box);
            Bounds = screen;
            box.SetBounds(5, Math.Max(3, (screen.Height - box.PreferredHeight) / 2), screen.Width - 10, box.PreferredHeight);
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; } // tool window
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = boxed ? 3 : 1, none = unchecked((int)0xFFFFFFFE); // plain field: no rounded-window outline or border
            try { DwmSetWindowAttribute(Handle, 33, ref round, 4); if (!boxed) DwmSetWindowAttribute(Handle, 34, ref none, 4); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // macOS-style hairline caret, whatever width Windows is set to. Call once the box has focus.
        internal static void ThinCaret(TextBox t)
        {
            if (CreateCaret(t.Handle, IntPtr.Zero, Math.Max(2, (int)Math.Round(t.DeviceDpi / 96.0)), t.Font.Height)) ShowCaret(t.Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SetForegroundWindow(Handle);
            Activate();
            box.Focus();
            if (boxed) box.SelectAll();
            else
            {
                box.Select(box.TextLength, 0); // macOS: no selection block
                ThinCaret(box);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!boxed) return;
            using (var p = new Pen(Color.FromArgb(10, 132, 255), 2f)) e.Graphics.DrawRectangle(p, 1, 1, Width - 2, Height - 2);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Enter) { Finish(true); return true; }
            if (keyData == Keys.Escape) { Finish(false); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Finish(true); }

        public void Finish(bool save)
        {
            if (finished) return;
            finished = true;
            done(save ? box.Text : null);
            if (IsHandleCreated) BeginInvoke(new Action(Close)); // not from inside the activation or key message
        }
    }

    sealed partial class GlassPanel
    {
        NameEditor nameEditor;

        void ClickProfile(PanelRow r, Point at)
        {
            if (r.AvatarRect.Contains(at)) { BeginClose(); SettingsForm.ShowSettings("profile"); return; }
            if (nameEditor != null || closing || Opening) return;
            var field = Rectangle.FromLTRB(r.NameRect.Left, r.NameRect.Top, r.Rect.Right - 2, r.NameRect.Bottom);
            Rectangle on = RectangleToScreen(field);
            Color back = Theme.Light ? Color.White : Color.FromArgb(30, 30, 32);
            try
            {
                using (var px = new Bitmap(1, 1))
                using (var g = Graphics.FromImage(px)) { g.CopyFromScreen(on.Right - 3, on.Top + 3, 0, 0, px.Size); back = px.GetPixel(0, 0); }
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } // locked desktop: keep the theme colour
            nameEditor = new NameEditor(on, ProfileName.Current(), big, Theme.Light, back, text =>
            {
                nameEditor = null;
                wasEscape = true; // the Esc that cancelled the field must not also close the menu
                if (text != null) ProfileName.Set(text);
                if (IsDisposed) return;
                r.Text = ProfileName.Current();
                RenderContent();
                Compose();
            });
            nameEditor.Show(this);
        }
    }
}
