// Bluetooth pairing in the Island: when a device asks to pair (BtScan, started from Control Center > Bluetooth > Nearby devices),
// the Island card shows the request with every option (Pair / Decline, the code to compare, the code to type on the device,
// or a PIN keypad) instead of a Windows message box. Public WinRT pairing API only (DeviceInformationCustomPairing), no hooks.
// Setting (dock.txt): island-btpair (on by default). Off, or the Island unavailable: BtScan falls back to its old dialogs.

using System;
using System.Drawing;
using System.Threading;

namespace MacDock
{
    // One pairing question. The pairing worker waits on Done; the Island fills in the answer.
    sealed class BtAsk
    {
        public string Kind, Name, Pin, Typed = "";
        public volatile bool Accepted, Finished;
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public void Finish(bool ok) { if (Finished) return; Accepted = ok; Finished = true; Done.Set(); }
    }

    static class BtPrompt
    {
        // Worker thread. Null when the Island cannot show it (caller uses its own dialogs); otherwise the answer.
        // "DisplayPin" has nothing to answer: the card stays up until End().
        public static BtAsk Request(string kind, string name, string pin)
        {
            var a = new BtAsk { Kind = kind, Name = name, Pin = pin };
            if (!IslandForm.BtPairShow(a)) return null;
            if (kind == "DisplayPin") return a;
            if (!a.Done.WaitOne(90000)) a.Finish(false);
            IslandForm.BtPairEnd();
            return a;
        }

        public static void End() { IslandForm.BtPairEnd(); }
    }

    sealed partial class IslandForm
    {
        const int ToastBtPair = 45;
        BtAsk btAsk;
        readonly Font btCodeFont = Typography.Text(22f, Weight.Semibold);

        internal static bool BtPairShow(BtAsk a)
        {
            IslandForm f = live;
            try
            {
                if (f == null || !Enabled || !SetCfg.GetBool("island-btpair", true) || !f.IsHandleCreated || f.IsDisposed) return false;
                f.BeginInvoke((Action)delegate { f.BtPairOpen(a); });
                return true;
            }
            catch { return false; }
        }

        internal static void BtPairEnd()
        {
            IslandForm f = live;
            try { if (f != null && f.IsHandleCreated && !f.IsDisposed) f.BeginInvoke((Action)delegate { f.BtPairClose(); }); }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // UI thread.
        void BtPairOpen(BtAsk a)
        {
            btAsk = a;
            toastText = a.Name; toastSub = ""; toastColor = Color.White; toastKind = ToastBtPair; toastBar = -1; toastGlyph = "bluetooth"; toastClick = null;
            toastMoving = false;
            mode = Mode.Toast;
            until = DateTime.Now.AddSeconds(5);
            Wake();
            Redraw();
        }

        void BtPairClose()
        {
            BtAsk a = btAsk;
            btAsk = null;
            if (a != null) a.Finish(false);
            if (mode == Mode.Toast && toastKind == ToastBtPair) mode = Mode.Idle;
            Wake();
        }

        // The card stays while a question is open; another pop-up that took the island is pushed aside again.
        bool BtPairHold()
        {
            BtAsk a = btAsk;
            if (a == null) return false;
            if (a.Finished) { btAsk = null; return false; }
            if (mode == Mode.Toast && toastKind != ToastBtPair) BtPairOpen(a);
            until = DateTime.Now.AddSeconds(5);
            return true;
        }

        int BtPairWidth { get { return 380; } }
        int BtPairHeight
        {
            get
            {
                BtAsk a = btAsk;
                if (a == null || a.Kind == "ConfirmOnly") return 104;
                return a.Kind == "ProvidePin" ? 174 : 140;
            }
        }

        void BtAnswer(bool ok)
        {
            BtAsk a = btAsk;
            if (a == null) return;
            a.Finish(ok);
            btAsk = null;
            if (mode == Mode.Toast && toastKind == ToastBtPair) mode = Mode.Idle;
            Wake();
        }

        // style: 0 grey, 1 accent, 2 unavailable (drawn dim, no click)
        void BtPill(Graphics g, RectangleF r, string text, int style, int alpha, Action click, Font font)
        {
            if (style != 2) hits.Add(new Hit { Rect = Rectangle.Round(r), Click = click });
            using (var path = Layered.RoundedRect(r, r.Height / 2))
            using (var fill = new SolidBrush(A(style == 1 ? IslandTheme.Accent : IslandTheme.Button, alpha)))
                g.FillPath(fill, path);
            using (var ink = new SolidBrush(A(style == 2 ? IslandTheme.TextSecondary : Color.White, alpha)))
                PopLine(g, text, font, ink, r.Left, r.Width, (float)Math.Round(r.Top + r.Height / 2f + PopCap(g, font) / 2), StringAlignment.Center);
        }

        void DrawBtPair(Graphics g, RectangleF pill, int alpha)
        {
            BtAsk a = btAsk;
            if (a == null) return;
            float left = pill.Left + 16, right = pill.Right - 16, inner = right - left;

            // Header: Bluetooth well, device name and what is being asked.
            const float d = 36;
            float cy = pill.Top + 14 + d / 2f;
            using (var well = new SolidBrush(A(IslandTheme.Button, alpha))) g.FillEllipse(well, left, cy - d / 2, d, d);
            IslandSharp.Cc(g, "bluetooth", left + d / 2, cy, 0.8f, A(IslandTheme.Accent, alpha));
            string sub = a.Kind == "ConfirmOnly" ? "Wants to pair with this PC"
                : a.Kind == "ConfirmPinMatch" ? "Check this code matches the device"
                : a.Kind == "DisplayPin" ? "Type this code on the device"
                : "Enter the PIN for the device";
            float x = left + d + IslandTheme.PopGap;
            float ca = PopCap(g, boldFont), cb = PopCap(g, nameFont), top = cy - (ca + IslandTheme.PopLineGap + cb) / 2;
            float first = (float)Math.Round(top + ca), second = (float)Math.Round(first + IslandTheme.PopLineGap + cb);
            using (var title = new SolidBrush(A(IslandTheme.TextPrimary, alpha)))
            using (var dim = new SolidBrush(A(IslandTheme.TextSecondary, alpha)))
            {
                PopLine(g, Typography.Safe(a.Name), boldFont, title, x, right - x, first);
                PopLine(g, sub, nameFont, dim, x, right - x, second);
            }

            float rowH = 32, bottom = pill.Bottom - 14, row = bottom - rowH;
            if (a.Kind == "ConfirmOnly" || a.Kind == "ConfirmPinMatch" || a.Kind == "DisplayPin")
            {
                if (a.Kind != "ConfirmOnly")
                {
                    string pin = a.Pin ?? "";
                    string shown = pin.Length == 6 ? pin.Substring(0, 3) + " " + pin.Substring(3) : pin;
                    float mid = pill.Top + 72;
                    using (var ink = new SolidBrush(A(IslandTheme.TextPrimary, alpha)))
                        PopLine(g, shown, btCodeFont, ink, left, inner, (float)Math.Round(mid + PopCap(g, btCodeFont) / 2), StringAlignment.Center);
                }
                if (a.Kind == "DisplayPin")
                    BtPill(g, new RectangleF(left, row, inner, rowH), "Close", 0, alpha, delegate { BtAnswer(false); }, boldFont);
                else
                {
                    float w = (inner - 8) / 2;
                    BtPill(g, new RectangleF(left, row, w, rowH), "Decline", 0, alpha, delegate { BtAnswer(false); }, boldFont);
                    BtPill(g, new RectangleF(left + w + 8, row, w, rowH), "Pair", 1, alpha, delegate { BtAnswer(true); }, boldFont);
                }
                return;
            }

            // PIN keypad: the typed digits as dots, one row of digits, then Cancel / Delete / Pair.
            string typed = a.Typed ?? "";
            float dotsY = pill.Top + 68;
            if (typed.Length == 0)
                using (var dim = new SolidBrush(A(IslandTheme.TextSecondary, alpha)))
                    PopLine(g, "Enter PIN", nameFont, dim, left, inner, (float)Math.Round(dotsY + PopCap(g, nameFont) / 2), StringAlignment.Center);
            else
            {
                float step = 14, start = pill.Left + pill.Width / 2f - (typed.Length - 1) * step / 2f;
                using (var dot = new SolidBrush(A(IslandTheme.TextPrimary, alpha)))
                    for (int i = 0; i < typed.Length; i++) g.FillEllipse(dot, start + i * step - 4, dotsY - 4, 8, 8);
            }
            float kw = (inner - 9 * 4) / 10f, ky = pill.Top + 88;
            for (int i = 0; i < 10; i++)
            {
                string digit = ((i + 1) % 10).ToString();
                BtPill(g, new RectangleF(left + i * (kw + 4), ky, kw, 30), digit, 0, alpha, delegate { if (btAsk != null && btAsk.Typed.Length < 16) { btAsk.Typed += digit; Redraw(); } }, boldFont);
            }
            float tw = (inner - 16) / 3;
            BtPill(g, new RectangleF(left, row, tw, rowH), "Cancel", 0, alpha, delegate { BtAnswer(false); }, boldFont);
            BtPill(g, new RectangleF(left + tw + 8, row, tw, rowH), "Delete", typed.Length == 0 ? 2 : 0, alpha,
                delegate { if (btAsk != null && btAsk.Typed.Length > 0) { btAsk.Typed = btAsk.Typed.Substring(0, btAsk.Typed.Length - 1); Redraw(); } }, boldFont);
            BtPill(g, new RectangleF(left + 2 * (tw + 8), row, tw, rowH), "Pair", typed.Length == 0 ? 2 : 1, alpha, delegate { BtAnswer(true); }, boldFont);
        }
    }
}
