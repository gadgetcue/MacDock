// PC Manager's scrolling. Redrawing the whole window took about 28 ms a frame, so when a scroll starts the page is
// drawn once at full height and each frame only copies the visible part, which keeps up with a 120 Hz screen.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed partial class PCManagerApp
    {
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

        IntPtr filmDc, filmBmp, filmStock;
        int filmHeight, filmFrom;   // the picture's height; the offset the click targets were last laid out for
        bool filming;               // Draw is making the picture: full height, no scroll bar upkeep
        System.Windows.Forms.Timer settle;

        void DropFilm()
        {
            if (filmDc != IntPtr.Zero) { Native.SelectObject(filmDc, filmStock); Native.DeleteDC(filmDc); }
            if (filmBmp != IntPtr.Zero) Native.DeleteObject(filmBmp);
            filmDc = filmBmp = IntPtr.Zero;
        }

        bool MakeFilm()
        {
            int w = ClientSize.Width, h = Math.Max(ClientSize.Height, Top_ + content + P(16));
            if (w < 1 || h > 16000) return false;
            IntPtr screen = GetDC(Handle);
            filmDc = Native.CreateCompatibleDC(screen);
            filmBmp = CreateCompatibleBitmap(screen, w, h);
            ReleaseDC(Handle, screen);
            if (filmBmp == IntPtr.Zero) { DropFilm(); return false; }
            filmStock = Native.SelectObject(filmDc, filmBmp);
            filmHeight = h; filmFrom = scroll;
            int at = scroll;
            var kept = new System.Collections.Generic.List<Hot>(hots);
            scroll = 0; filming = true;
            try { using (Graphics g = Graphics.FromHdc(filmDc)) Draw(g); }
            finally { scroll = at; filming = false; hots.Clear(); hots.AddRange(kept); }
            return true;
        }

        // The scrolled part of the picture; past either end (the soft stretch) the window's own colour shows.
        void Present(IntPtr dc)
        {
            int x = Side + 1, w = ClientSize.Width - x, view = ClientSize.Height - Top_;
            int above = Math.Max(0, -scroll), below = Math.Max(0, Top_ + scroll + view - filmHeight);
            if (view - above - below > 0) BitBlt(dc, x, Top_ + above, w, view - above - below, filmDc, x, Top_ + scroll + above, 0x00CC0020);
            if (above > 0 || below > 0)
                using (Graphics g = Graphics.FromHdc(dc))
                using (var b = new SolidBrush(Back))
                {
                    if (above > 0) g.FillRectangle(b, x, Top_, w, Math.Min(view, above));
                    if (below > 0) g.FillRectangle(b, x, ClientSize.Height - below, w, below);
                }
        }

        // A repaint asked for mid-scroll (a scan's spinner) shows the picture too: drawing afresh would miss frames.
        bool PaintFilm(Graphics g)
        {
            if (filmDc == IntPtr.Zero || smooth == null || !smooth.Active || run != null || ghosts.Count > 0) return false;
            IntPtr dc = g.GetHdc();
            BitBlt(dc, 0, 0, ClientSize.Width, ClientSize.Height, filmDc, 0, 0, 0x00CC0020); // side bar and heading
            Present(dc);
            g.ReleaseHdc(dc);
            return true;
        }

        // Drawn ahead of time, a moment after the page last changed, so a scroll starts without waiting for it.
        System.Windows.Forms.Timer ahead;
        void FilmSoon()
        {
            if (filming) return;
            if (ahead == null)
            {
                ahead = new System.Windows.Forms.Timer { Interval = 200 };
                ahead.Tick += (s, e) =>
                {
                    ahead.Stop();
                    if (!IsDisposed && Visible && !working && run == null && ghosts.Count == 0 && filmDc == IntPtr.Zero && content > ClientSize.Height - Top_) MakeFilm();
                };
                Disposed += (s, e) => { ahead.Dispose(); DropFilm(); };
            }
            ahead.Stop(); ahead.Start();
        }

        // One scroll frame. Anything that is moving by itself takes the ordinary repaint instead.
        void ScrollFrame()
        {
            if (run != null || ghosts.Count > 0 || !Visible || (filmDc == IntPtr.Zero && !MakeFilm())) { Invalidate(); return; }
            IntPtr dc = GetDC(Handle);
            Present(dc);
            ReleaseDC(Handle, dc);
            // once the list rests, one full repaint puts the click targets and hover where the rows now are
            if (settle == null)
            {
                settle = new System.Windows.Forms.Timer { Interval = 120 };
                settle.Tick += (s, e) => { settle.Stop(); if (!IsDisposed) Invalidate(); };
                Disposed += (s, e) => { settle.Dispose(); DropFilm(); };
            }
            settle.Stop(); settle.Start();
        }
    }
}
