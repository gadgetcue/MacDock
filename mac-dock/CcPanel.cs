// The Control Center panel built from CcLayout, the privacy pill above it, and the menu bar side of "Edit Controls".

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MacDock
{
    // Apps using the camera, microphone (PrivacyScan) or location right now. Kind: 0 mic, 1 camera, 3 location.
    static class CcPrivacy
    {
        public static bool On { get { return SetCfg.GetBool("cc-privacy", true); } }
        public static volatile List<CapUse> Last = new List<CapUse>();

        public static List<CapUse> Read()
        {
            if (!On) return Last = new List<CapUse>();
            List<CapUse> list = PrivacyScan.Run().Where(u => u.Kind < 2).ToList();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location"))
                    if (k != null) Location(k, list, 0);
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            return Last = list.OrderByDescending(u => u.Kind == 1).ToList();
        }

        static void Location(RegistryKey k, List<CapUse> list, int depth)
        {
            foreach (string n in k.GetSubKeyNames())
                using (RegistryKey s = k.OpenSubKey(n))
                {
                    if (s == null) continue;
                    if (n == "NonPackaged" && depth == 0) { Location(s, list, 1); continue; }
                    object a = s.GetValue("LastUsedTimeStart"), b = s.GetValue("LastUsedTimeStop");
                    if (!(a is long && b is long && (long)a > 0 && (long)b == 0)) continue;
                    string name;
                    if (depth == 1)
                    {
                        string exe = Path.GetFileNameWithoutExtension(n.Replace('#', '\\'));
                        Process[] running = Process.GetProcessesByName(exe);
                        foreach (Process p in running) p.Dispose();
                        if (running.Length == 0) continue;
                        name = exe;
                    }
                    else { int cut = n.IndexOf('_'); name = cut > 0 ? n.Substring(0, cut) : n; name = name.Substring(name.LastIndexOf('.') + 1); }
                    list.Add(new CapUse { Kind = 3, App = Typography.Safe(name) });
                }
        }

        public static string SettingsPage(int kind)
        {
            return kind == 0 ? "ms-settings:privacy-microphone" : kind == 1 ? "ms-settings:privacy-webcam" : "ms-settings:privacy-location";
        }

        public static string Label(List<CapUse> uses)
        {
            List<string> apps = uses.Select(u => u.App).Distinct().ToList();
            return apps[0] + (apps.Count > 1 ? " +" + (apps.Count - 1) : "");
        }

        // The pill: a coloured dot with a glyph per capability in use, then the app's name. Centred in "area".
        public static RectangleF Draw(Graphics g, List<CapUse> uses, RectangleF area, Font font, float s, Action<RectangleF> background)
        {
            var kinds = new[] { 1, 0, 3 }.Where(k => uses.Any(u => u.Kind == k)).ToList();
            string text = Label(uses);
            float dot = 18 * s, textW = Math.Min(area.Width - kinds.Count * (dot + 3 * s) - 24 * s, g.MeasureString(text, Typography.FontFor(font, text), 4000, StringFormat.GenericTypographic).Width + 2);
            float w = 6 * s + kinds.Count * (dot + 3 * s) + 4 * s + textW + 10 * s;
            var pill = new RectangleF(area.Left + (area.Width - w) / 2, area.Top, w, area.Height);
            if (background != null) background(pill);
            float x = pill.Left + 5 * s, cy = pill.Top + pill.Height / 2f;
            foreach (int k in kinds)
            {
                Color c = k == 1 ? Color.FromArgb(48, 209, 88) : k == 0 ? Color.FromArgb(255, 159, 10) : Color.FromArgb(10, 132, 255);
                using (var b = new SolidBrush(c)) g.FillEllipse(b, x, cy - dot / 2, dot, dot);
                if (k == 3)
                {
                    float mx = x + dot / 2, u = s;
                    using (var b = new SolidBrush(Color.White))
                        g.FillPolygon(b, new[] { new PointF(mx + 4.6f * u, cy - 4.6f * u), new PointF(mx - 0.2f * u, cy + 5.2f * u), new PointF(mx - 0.6f * u, cy + 0.6f * u), new PointF(mx - 5.2f * u, cy + 0.2f * u) });
                }
                else CcGlyphs.Draw(g, k == 1 ? "video.fill" : "mic.fill", x + dot / 2, cy, 0.56f * s, Color.White);
                x += dot + 3 * s;
            }
            using (var b = new SolidBrush(Theme.Light && background != null && !CcEditor.Active ? Color.FromArgb(28, 28, 30) : Color.White)) // on its own glass pill it follows the theme
            using (var f = Typography.Format())
                g.DrawStringAA(text, Typography.FontFor(font, text), b, new RectangleF(x + 4 * s, pill.Top, textW + 2, pill.Height), f);
            return pill;
        }
    }

    sealed partial class GlassPanel
    {
        // Set while Edit Controls hands back to the panel, which then appears in place without animating.
        internal static bool NextInstant;
        readonly bool instant = NextInstant;
        internal void CutAway() { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => { if (!IsDisposed) Close(); })); }
        // Edit mode shows only its own tiles: no Control Center panel (open or still fading) may stay underneath.
        internal static void CutAllControlPanels()
        {
            foreach (GlassPanel p in System.Windows.Forms.Application.OpenForms.OfType<GlassPanel>().ToList())
                if (p.glass) { p.Hide(); p.CutAway(); }
        }
        internal Point AnchorPoint { get { return anchor; } }
        internal int BarBottom { get { return barHeight; } }
        internal static Bitmap Snapshot(Rectangle r) { try { return CaptureBlur(r); } catch { return null; } }
    }

    static partial class Panels
    {
        // A control in the catalog: Build gives one tile, or two round buttons sharing a 2x1 cell.
        sealed class CcTile
        {
            public string Id, Name;
            public Func<CcState, PanelRow[]> Build;
        }

        sealed class CcState { public bool? Wifi, Bluetooth; public string Ssid; }

        static readonly List<CcTile> CcCatalog = BuildCcCatalog();

        static List<CcTile> BuildCcCatalog()
        {
            Func<string, string, Action, PanelRow> round = (glyph, name, click) => new PanelRow { Kind = RowKind.Round, Glyph = glyph, Text = name, Click = click };
            var l = new List<CcTile>();
            l.Add(new CcTile { Id = "wifi", Build = s =>
            {
                PanelRow w = RadioTile("Wi-Fi", "WiFi", s.Wifi, "wifi", "ms-settings:network-wifi");
                if (s.Wifi == true && !string.IsNullOrWhiteSpace(s.Ssid)) w.Sub = Typography.Safe(s.Ssid.Trim());
                w.Extra = Go("wifi");
                return new[] { w };
            } });
            l.Add(new CcTile { Id = "now", Build = s => new[] { new PanelRow { Kind = RowKind.Media, Text = "Now Playing" } } });
            l.Add(new CcTile { Id = "bluetooth", Build = s => { PanelRow b = RadioTile("Bluetooth", "Bluetooth", s.Bluetooth, "bluetooth", "ms-settings:bluetooth"); b.Extra = Go("bluetooth"); return new[] { b }; } });
            l.Add(new CcTile { Id = "localsend", Build = s => new[] { PanelRow.Tile("LocalSend", "", "localsend", false, false, Go("localsend")) } });
            l.Add(new CcTile { Id = "stage", Build = s => new[] {
                round("stage", "Stage", () => WinUtil.Combo(WinUtil.VK_LWIN, 0x09)),
                round("mirror", "Mirroring", Go("cast")) } });
            l.Add(new CcTile { Id = "stagemanager", Build = s => { bool on = StageManager.On; return new[] { PanelRow.Tile("Stage Manager", on ? "On" : "Off", "stage", on, true, () => StageManager.Set(!StageManager.On)) }; } });
            l.Add(new CcTile { Id = "cast", Build = s => new[] { CastTile() } });
            l.Add(new CcTile { Id = "focus", Build = s => new[] { DndTile() } });
            l.Add(new CcTile { Id = "widgets", Build = s => new[] {
                round("grid", "Widgets", () => WinUtil.Combo(WinUtil.VK_LWIN, (byte)'A')),
                round("sidebar", "Sidebar", () => WinUtil.Combo(WinUtil.VK_LWIN, (byte)'W')) } });
            l.Add(new CcTile { Id = "nightlight", Build = s => new[] { NightLightTile() } });
            l.Add(new CcTile { Id = "project", Build = s => new[] { PanelRow.Tile("Project", "", "project", false, false, () => WinUtil.Combo(WinUtil.VK_LWIN, (byte)'P')) } });
            l.Add(new CcTile { Id = "saver", Build = s => new[] { BatterySaverTile() } });
            l.Add(new CcTile { Id = "airplane", Build = s => new[] { AirplaneTile(s.Wifi, s.Bluetooth) } });
            l.Add(new CcTile { Id = "shot", Build = s => new[] { CaptureTile(false) } });
            l.Add(new CcTile { Id = "rec", Build = s => new[] { CaptureTile(true) } });
            l.Add(new CcTile { Id = "dark", Build = s => new[] { DarkModeTile() } });
            l.Add(new CcTile { Id = "mute", Build = s => new[] { MuteTile() } });
            l.Add(new CcTile { Id = "lock", Build = s => new[] { PanelRow.Tile("Lock Screen", "", "lock", false, false, Saver.Lock) } });
            l.Add(new CcTile { Id = "battery", Build = s => new[] { PanelRow.Tile(SystemInfo.HasBattery ? SystemInfo.BatteryPercent + "%" : "Battery", "", "battery.full", false, false, Go("battery")) } });
            AddExtraTiles(l);
            foreach (CcTile t in l) t.Name = CcLayout.Info(t.Id).Name;
            return l;
        }

        // Adds/removes a tile and keeps the Screenshot / Screen Record Settings toggles in step with it.
        public static void CcSetMember(string id, bool member)
        {
            List<CcItem> cur = CcLayout.Load();
            if (!member) cur.RemoveAll(i => i.Id == id);
            else if (!cur.Any(i => i.Id == id)) { Size s = CcLayout.Info(id).Sizes[0]; cur.Add(new CcItem(id, s.Width, s.Height)); }
            CcLayout.Save(cur);
            if (id == "shot") ScreenCapture.TileShot = member;
            else if (id == "rec") ScreenCapture.TileRec = member;
        }

        public static bool CcHas(string id) { return CcLayout.Load().Any(i => i.Id == id); }

        // Custom tile names: persisted as "id=name|id=name" in the "ccnames" setting.
        public static string CcName(string id)
        {
            foreach (string p in (SetCfg.Get("ccnames") ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int i = p.IndexOf('=');
                if (i > 0 && i < p.Length - 1 && p.Substring(0, i) == id) return Typography.Safe(p.Substring(i + 1));
            }
            return null;
        }

        public static void CcRename(string id)
        {
            string name = CcLayout.Info(id).Name;
            string n = MacBox.Input("Tile name (leave empty to reset):", "Rename tile", CcName(id) ?? name);
            if (string.IsNullOrEmpty(n)) return;
            n = n.Replace("|", " ").Replace("=", " ").Replace("\r", " ").Replace("\n", " ").Trim();
            var all = (SetCfg.Get("ccnames") ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith(id + "=")).ToList();
            if (n.Length > 0 && n != name) all.Add(id + "=" + n);
            SetCfg.Set("ccnames", all.Count == 0 ? null : string.Join("|", all.ToArray()), true);
        }

        // A menu bar item for a control: the same action its tile has.
        public static void CcRun(string id, Action<string> openPanel)
        {
            if (id == "sound") { openPanel("sound"); return; }
            if (id == "now") { Task.Run(() => MediaFeed.TogglePlayPause()); return; }
            if (id == "display") { Open("ms-settings:display")(); return; }
            Task.Run(() =>
            {
                try
                {
                    var st = new CcState();
                    if (id == "airplane") { st.Wifi = DeviceFeed.RadioOn("WiFi"); st.Bluetooth = DeviceFeed.RadioOn("Bluetooth"); }
                    PanelRow r = CcCatalog.First(c => c.Id == id).Build(st)[0];
                    Action act = id == "cast" || id == "localsend" || id == "airdrop" || id == "nightlight" || id == "accessibility" || id == "hearing" ? () => openPanel(id) : r.Click;
                    if (act == null) return;
                    DockForm dock = DockForm.Instance;
                    if (dock != null && dock.IsHandleCreated) dock.BeginInvoke(act);
                }
                catch (Exception ex) { Program.Log(ex); }
            });
        }

        static volatile bool ccWarm;
        static bool? ccWifi, ccBt;
        static string ccSsid;
        static int ccBright = -1;

        // Called once at startup (background): loads WinRT/WMI/Wi-Fi so the first click on Control Center is instant.
        public static void WarmControlCenter()
        {
            Task.Run(() => { try { ControlRows(null); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
            Task.Run(() => { try { WifiRows(null); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
            Task.Run(() => { try { BluetoothRows(null); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
            Task.Run(() => { try { SoundDeviceRows(null); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
            OutputList.Refresh(true); // sizes the expanded Sound panel
            Task.Run(() => CcFocus.Resume());
            if (CcHas("cast")) Task.Run(() => { try { CastRows(null); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } });
        }

        // Control Center's drawing scale: the screen's, shrunk a little when the column would otherwise reach the dock.
        internal static float CcScale(Point anchor)
        {
            float dpi = Math.Max(1f, Dpi.Of(new Rectangle(anchor, new Size(1, 1))));
            List<CcItem> items = CcLayout.Load();
            items.RemoveAll(i => (i.Id == "shot" && !ScreenCapture.TileShot) || (i.Id == "rec" && !ScreenCapture.TileRec));
            int screens = Math.Max(1, Displays.Shown().Count);
            foreach (CcItem i in items) if (i.Id == "display") i.H = screens;
            int rows = CcLayout.Pack(items).Select(c => c.Bottom).DefaultIfEmpty(0).Max();
            int high = rows * (CcLayout.Unit + CcLayout.Gap) + 28; // the tiles, then the Edit Controls button
            if (CcPrivacy.On && CcPrivacy.Last.Count > 0) high += 28 + CcLayout.Gap;
            if (items.Any(i => i.Id == "display") && Displays.Shown().Count(d => d.Supported) > 1) high += 28 + CcLayout.Gap;
            float room = DockForm.ClearBottom(System.Windows.Forms.Screen.FromPoint(anchor)) - (anchor.Y + 6) - 2;
            return Math.Min(dpi, Math.Max(dpi * 0.75f, room / high));
        }

        static List<PanelRow> ControlRows(GlassPanel panel, bool quick = false)
        {
            List<CcItem> items = CcLayout.Load();
            Func<string, bool> has = id => items.Any(i => i.Id == id);
            var st = new CcState();
            int brightness;
            if (quick)
            {
                st.Wifi = ccWifi; st.Bluetooth = ccBt; st.Ssid = ccSsid; brightness = ccBright;
            }
            else
            {
                if (has("wifi") || has("airplane")) st.Wifi = DeviceFeed.RadioOn("WiFi");
                if (has("bluetooth") || has("airplane")) st.Bluetooth = DeviceFeed.RadioOn("Bluetooth");
                if (st.Wifi == true && has("wifi"))
                    try { WifiNetwork cur = Wifi.Scan().FirstOrDefault(n => n.Connected); if (cur != null) st.Ssid = cur.Name; } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
                brightness = Brightness.GetInternal();
                Displays.WaitList(1500);
                if (has("cast")) castSeen = Tuple.Create(Mirror.ConnectedName(), Mirror.Mode());
                CcPrivacy.Read();
                ccWifi = st.Wifi; ccBt = st.Bluetooth; ccSsid = st.Ssid; ccBright = brightness; ccWarm = true;
            }
            float volume = Audio.Volume;

            List<DisplayInfo> screens = Displays.Shown();
            if (screens.Count == 0 && brightness >= 0) screens.Add(new DisplayInfo { Id = "internal", Internal = true, Supported = true, Percent = brightness });
            items.RemoveAll(i => (i.Id == "shot" && !ScreenCapture.TileShot) || (i.Id == "rec" && !ScreenCapture.TileRec)
                || (i.Id == "display" && screens.Count == 0) || (i.Id == "sound" && volume < 0));
            foreach (CcItem i in items) if (i.Id == "display") i.H = screens.Count; // one slider row per screen

            int W = Sx(CcLayout.Width), U = Sx(CcLayout.Unit), Step = Sx(CcLayout.Unit + CcLayout.Gap), Gap = Sx(CcLayout.Gap);
            var rows = new List<PanelRow>();
            Action refresh = () => { if (panel != null) Background(panel, () => ControlRows(panel)); };

            int top = 0;
            List<CapUse> uses = CcPrivacy.On ? CcPrivacy.Last : new List<CapUse>();
            if (uses.Count > 0)
            {
                int page = uses[0].Kind;
                rows.Add(PanelRow.At(new PanelRow { Kind = RowKind.Chip, Key = "privacy", Glyph = "privacy", Text = CcPrivacy.Label(uses), Click = Open(CcPrivacy.SettingsPage(page)) }, 0, 0, W, Sx(28)));
                top = Sx(28) + Gap;
            }

            Rectangle[] cells = CcLayout.Pack(items);
            int bottom = top;
            for (int n = 0; n < items.Count; n++)
            {
                CcItem item = items[n];
                string id = item.Id;
                Rectangle c = cells[n];
                int x = c.X * Step, y = top + c.Y * Step, w = c.Width * Step - Gap, h = c.Height * Step - Gap;
                bottom = Math.Max(bottom, y + h);
                if (id == "display")
                {
                    for (int k = 0; k < screens.Count; k++)
                        rows.Add(PanelRow.At(CcDisplayRow(screens[k], screens.Count, quick, brightness), x, y + k * Step, w, U));
                    continue;
                }
                if (id == "sound")
                {
                    PanelRow sound = VolumeSlider(volume);
                    sound.Card = true; sound.Text = "Sound"; sound.Key = id;
                    if (c.Width == CcLayout.Cols) sound.Extra = Open("ms-settings:sound");
                    rows.Add(PanelRow.At(sound, x, y, w, h));
                    continue;
                }
                PanelRow[] built = CcCatalog.First(t => t.Id == id).Build(st);
                for (int i = 0; i < built.Length; i++)
                {
                    PanelRow r = built[i];
                    r.Key = id + "#" + i;
                    int rx = x, rw = w;
                    if (built.Length == 2) { rw = U; rx = x + i * Step; }
                    else
                    {
                        string custom = CcName(id);
                        if (custom != null && r.Kind != RowKind.Media) r.Text = custom;
                        if (c.Width == 1 && r.Kind == RowKind.Tile) { r.Kind = RowKind.Round; if (r.Click == null) r.Click = r.Extra; r.Extra = null; }
                    }
                    rows.Add(PanelRow.At(r, rx, y, rw, h));
                }
            }
            int y5 = bottom + Gap;
            if (has("display") && screens.Count(d => d.Supported) > 1)
            {
                rows.Add(PanelRow.At(new PanelRow { Kind = RowKind.Chip, Text = Displays.Linked ? "Unlink Displays" : "Link All Displays", KeepOpen = true,
                    Click = () => { SetCfg.SetBool(Displays.LinkKey, !Displays.Linked); refresh(); } }, (W - Sx(164)) / 2, y5, Sx(164), Sx(28)));
                y5 += Sx(28) + Gap;
            }
            Point at = panel != null ? panel.AnchorPoint : Point.Empty;
            int bar = panel != null ? panel.BarBottom : 0;
            rows.Add(PanelRow.At(new PanelRow { Kind = RowKind.Chip, Text = "Edit Controls", KeepOpen = true,
                // The grid appears exactly over the panel, which then goes at once: nothing moves.
                Click = () => { CcEditor.Open(at, bar); if (CcEditor.Active && panel != null) panel.CutAway(); } }, (W - Sx(124)) / 2, y5, Sx(124), Sx(28)));
            return rows;
        }

        static PanelRow CcDisplayRow(DisplayInfo screen, int count, bool quick, int brightness)
        {
            string id = screen.Id;
            int pct = screen.Internal && !quick && brightness >= 0 ? brightness : screen.Percent;
            PanelRow sun = PanelRow.Slider(Math.Max(0, pct) / 100.0, null);
            sun.Key = "display#" + id;
            sun.Sun = true; sun.Card = true; sun.Text = !Displays.PerDisplay || (count == 1 && screen.Internal) ? "Display" : Typography.Safe(screen.Name);
            if (screen.Supported)
            {
                PanelRow row = sun;
                bool external = !screen.Internal;
                sun.ValueChanged = v =>
                {
                    if (external) row.Value = Math.Max(Displays.Min / 100.0, v);
                    int want = (int)Math.Round(row.Value * 100);
                    if (Displays.PercentOf(id) < 0) Brightness.SetLatest(want); else Displays.Set(id, want);
                };
                int seen = Displays.PercentOf(id);
                sun.Sync = () => // follows brightness keys and the linked slider
                {
                    int now = Displays.PercentOf(id);
                    if (now < 0 || now == seen) return false;
                    seen = now; row.Value = now / 100.0; return true;
                };
            }
            else { sun.Off = true; sun.Sub = "No DDC/CI"; }
            return sun;
        }
    }

    sealed partial class TopBar
    {
        internal static TopBar CcHost;

        internal void CcRefresh() { lastKey = null; Redraw(); }

        // Controls dragged to the menu bar. Click runs the control; right-click (or any click while editing) removes it.
        void DrawCcBar(Graphics g, ref float right)
        {
            foreach (string each in CcLayout.Bar())
            {
                string id = each;
                right -= 18;
                CcGlyphs.Draw(g, CcLayout.Info(id).Glyph, right + 9, 14, 0.7f, Color.FromArgb(240, 255, 255, 255));
                if (CcEditor.Active)
                {
                    using (var b = new SolidBrush(Color.FromArgb(235, 110, 110, 116))) g.FillEllipse(b, right - 3, 2, 10, 10);
                    using (var p = new Pen(Color.White, 1.4f)) g.DrawLine(p, right - 0.5f, 7, right + 4.5f, 7);
                }
                Action remove = () => { if (BarLayout.Locked) return; CcLayout.RemoveFromBar(id); CcRefresh(); };
                var rect = new RectangleF(right - 5, 0, 28, BarHeight);
                iconRects["cc:" + id] = rect;
                hits.Add(new Hit { Rect = rect, RightClick = remove, Click = () =>
                {
                    if (CcEditor.Active) { remove(); return; }
                    ClosePanel();
                    Panels.CcRun(id, p => { if (!IsDisposed) TogglePanel(p); });
                } });
                right -= 11;
            }
        }

        // While editing, a "+" next to the Control Center icon shows or hides the Edit Controls sheet.
        void DrawCcPlus(Graphics g, ref float right)
        {
            CcHost = this;
            if (!CcEditor.Active) return;
            right -= 30;
            using (var path = Layered.RoundedRect(new RectangleF(right, 4, 30, BaseHeight - 9), 6))
            using (var fill = new SolidBrush(Color.FromArgb(CcEditor.SheetShown ? 60 : 24, 255, 255, 255)))
            using (var rim = new Pen(Color.FromArgb(150, 255, 255, 255), 1f))
            { g.FillPath(fill, path); g.DrawPath(rim, path); }
            using (var p = new Pen(Color.White, 1.5f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
            { g.DrawLine(p, right + 10, 13.5f, right + 20, 13.5f); g.DrawLine(p, right + 15, 8.5f, right + 15, 18.5f); }
            AddHit("ccplus", right - 3, 36, CcEditor.ToggleSheet);
            right -= 8;
        }
    }
}
