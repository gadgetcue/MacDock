// Google Drive draws its own pop-up (not a Windows toast), so the banner feed never sees it. With "toast-banners" on,
// its text and buttons are read through UI Automation, the pop-up is moved off screen, and a MacDock banner stands in
// for it: its buttons press Drive's own, and dismissing the banner closes the pop-up. No hooks, nothing injected.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace MacDock
{
    static class DriveNotices
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        const int Away = -32000;
        static Timer timer;
        static bool busy;
        static readonly HashSet<IntPtr> shown = new HashSet<IntPtr>(); // pop-ups a banner stands in for

        // UI thread.
        public static void Start()
        {
            if (timer != null) return;
            timer = new Timer { Interval = 700 };
            timer.Tick += (s, e) => Look();
            timer.Start();
        }

        static void Look()
        {
            if (busy || !ToastMirror.On || !IslandRules.Allows("notif")) return;
            shown.RemoveWhere(h => !Native.IsWindow(h) || !Native.IsWindowVisible(h));
            IntPtr popup = Find(IntPtr.Zero);
            while (popup != IntPtr.Zero && shown.Contains(popup)) popup = Find(popup);
            if (popup == IntPtr.Zero) return;
            busy = true;
            var ui = System.Threading.SynchronizationContext.Current;
            Task.Run(() =>
            {
                var texts = new List<string>();
                var buttons = new List<AutomationElement>();
                var labels = new List<string[]>();
                string exe = null;
                try
                {
                    int pid; GetWindowThreadProcessId(popup, out pid);
                    exe = Process.GetProcessById(pid).MainModule.FileName;
                    foreach (AutomationElement el in AutomationElement.FromHandle(popup).FindAll(TreeScope.Descendants, Condition.TrueCondition))
                    {
                        string name = el.Current.Name;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (el.Current.ControlType == ControlType.Text) texts.Add(name);
                        else if (el.Current.ControlType == ControlType.Button && buttons.Count < 2) { buttons.Add(el); labels.Add(new[] { name, null }); }
                    }
                }
                catch (Exception ex) { Program.Log("drive notice: " + ex.Message); }
                ui.Post(_ =>
                {
                    busy = false;
                    if (texts.Count > 1 && texts[0] == "Google Drive") texts.RemoveAt(0); // the card's app name
                    // Not readable yet (the page is still loading): Drive's pop-up stays, and the next tick tries again.
                    if (texts.Count > 0 && buttons.Count > 0) Show(popup, exe, texts, buttons, labels);
                }, null);
            });
        }

        // The next visible pop-up window of Drive: a top-level window holding its notification page.
        static IntPtr Find(IntPtr after)
        {
            for (IntPtr h = FindWindowEx(IntPtr.Zero, after, null, null); h != IntPtr.Zero; h = FindWindowEx(IntPtr.Zero, h, null, null))
            {
                if (!Native.IsWindowVisible(h)) continue;
                bool page = false;
                // Only a direct look at child titles: cheap, and no message is sent to hung apps.
                EnumChildWindows(h, (c, l) =>
                {
                    var s = new StringBuilder(32);
                    GetWindowText(c, s, 32);
                    page = s.ToString() == "notification_dialog.html";
                    return !page;
                }, IntPtr.Zero);
                if (page) return h;
            }
            return IntPtr.Zero;
        }

        static void Show(IntPtr popup, string exe, List<string> texts, List<AutomationElement> buttons, List<string[]> labels)
        {
            var info = new NotificationInfo
            {
                App = "Google Drive", Title = texts[0], Body = string.Join(" ", texts.GetRange(1, texts.Count - 1)),
                Actions = labels, Time = DateTime.Now
            };
            // The rounded frame behind the page is a window of its own around it.
            var windows = new List<IntPtr> { popup };
            RECT inner, outer;
            int pid, other;
            GetWindowRect(popup, out inner); GetWindowThreadProcessId(popup, out pid);
            for (IntPtr h = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "DriveFsRoundedFrame", null); h != IntPtr.Zero; h = FindWindowEx(IntPtr.Zero, h, "DriveFsRoundedFrame", null))
            {
                GetWindowThreadProcessId(h, out other); GetWindowRect(h, out outer);
                if (other == pid && Native.IsWindowVisible(h) && outer.Left <= inner.Left && outer.Top <= inner.Top && outer.Right >= inner.Right && outer.Bottom >= inner.Bottom) windows.Add(h);
            }

            bool pressed = false;
            using (var icon = ShellIcons.Load(exe, 128))
                UpdateToast.Mirror(info, icon, () => { }, i =>
                {
                    pressed = true;
                    AutomationElement button = buttons[i];
                    Task.Run(() =>
                    {
                        try { ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke(); }
                        catch (Exception ex) { Program.Log("drive notice: " + ex.Message); }
                    });
                }, () => { if (!pressed && Native.IsWindow(popup)) PostMessage(popup, 0x10 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); });
            shown.Add(popup);
            foreach (IntPtr h in windows) Native.SetWindowPos(h, IntPtr.Zero, Away, Away, 0, 0, 0x1 | 0x4 | 0x10 | 0x4000); // no size, z-order or activation; async
        }
    }
}
