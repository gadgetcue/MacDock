// Activity Monitor's row text, each piece rendered once and then copied: GDI text costs about 0.2 ms a string on this
// PC, so drawing a screen of rows afresh took over 20 ms and scrolling dropped frames.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    sealed class TextBlitCache : IDisposable
    {
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

        sealed class Held : IDeviceContext { public IntPtr Dc; public IntPtr GetHdc() { return Dc; } public void ReleaseHdc() { } public void Dispose() { } }

        public struct Item { public string Text; public Rectangle R; public Color Fore, Back; public TextFormatFlags Flags; }

        const int Most = 1500; // bitmaps kept; past this the lot is dropped and rebuilt from what is on screen
        readonly Dictionary<string, IntPtr> made = new Dictionary<string, IntPtr>();
        IntPtr mem, stock;

        // Draws the items onto g; "origin" is the point of the items' coordinates that sits at g's top left pixel.
        public void Draw(Graphics g, Font f, List<Item> items, Point origin)
        {
            IntPtr dc = g.GetHdc();
            try
            {
                if (mem == IntPtr.Zero) mem = Native.CreateCompatibleDC(dc);
                foreach (Item it in items)
                {
                    int w = it.R.Width, h = it.R.Height;
                    if (w <= 0 || h <= 0) continue;
                    string key = w + "," + h + "," + it.Fore.ToArgb() + "," + it.Back.ToArgb() + "," + (int)it.Flags + "," + f.Name + "," + f.Size + "," + (int)f.Style + "," + it.Text;
                    IntPtr bmp;
                    if (made.TryGetValue(key, out bmp)) { IntPtr was = Native.SelectObject(mem, bmp); if (stock == IntPtr.Zero) stock = was; }
                    else
                    {
                        if (made.Count >= Most) Clear();
                        bmp = CreateCompatibleBitmap(dc, w, h);
                        if (bmp == IntPtr.Zero) continue;
                        IntPtr was = Native.SelectObject(mem, bmp); if (stock == IntPtr.Zero) stock = was;
                        var held = new Held { Dc = mem };
                        // filled with the row's colour so ClearType blends against it
                        using (var back = Graphics.FromHdc(mem)) using (var b = new SolidBrush(it.Back)) back.FillRectangle(b, 0, 0, w, h);
                        TextRenderer.DrawText(held, it.Text, f, new Rectangle(0, 0, w, h), it.Fore, it.Flags);
                        made[key] = bmp;
                    }
                    BitBlt(dc, it.R.X - origin.X, it.R.Y - origin.Y, w, h, mem, 0, 0, 0x00CC0020);
                }
            }
            finally { g.ReleaseHdc(dc); }
        }

        void Clear()
        {
            if (mem != IntPtr.Zero && stock != IntPtr.Zero) Native.SelectObject(mem, stock);
            foreach (IntPtr b in made.Values) Native.DeleteObject(b);
            made.Clear();
        }

        public void Dispose()
        {
            Clear();
            if (mem != IntPtr.Zero) Native.DeleteDC(mem);
            mem = stock = IntPtr.Zero;
        }
    }
}
