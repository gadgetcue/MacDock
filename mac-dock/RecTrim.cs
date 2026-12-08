// Trim a recording: a filmstrip with two handles, saved as a new MP4 (Windows.Media.Editing, off the UI thread).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Media.Editing;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MacDock
{
    sealed class RecTrim : Form
    {
        const int Shots = 10;
        readonly string path;
        readonly float sc;
        readonly Button save = new Button(), cancel = new Button();
        readonly List<Bitmap> strip = new List<Bitmap>();
        MediaComposition film;
        double length, from, to = 1;
        int drag = -1; // 0: start, 1: end
        string status = "Loading…";

        public static void Open(string path)
        {
            var f = new RecTrim(path);
            f.Show();
            f.Activate();
        }

        RecTrim(string path)
        {
            this.path = path;
            sc = Dpi.Of(Screen.FromPoint(Cursor.Position));
            Text = "Trim " + Typography.Safe(Path.GetFileName(path));
            AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; MaximizeBox = false;
            MacLook.Sheet(this, false); StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(P(720), P(180));
            BackColor = Color.FromArgb(30, 30, 34); ForeColor = Color.White;
            Font = Typography.Text(9f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            Style(save, "Save Trimmed Copy", P(720 - 170), P(158));
            Style(cancel, "Cancel", P(720 - 262), P(82));
            save.Enabled = false;
            save.Click += (s, e) => Save();
            cancel.Click += (s, e) => Close();
            Load();
        }

        int P(float v) { return (int)Math.Round(v * sc); }

        void Style(Button b, string text, int x, int w)
        {
            b.Text = text; b.Bounds = new Rectangle(x, P(134), w, P(30));
            SetUi.Apply(SetUi.WantDark()); MacLook.Pill(b, b == save);
            Controls.Add(b);
        }

        void Ui(Action a) { try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }

        new void Load()
        {
            Shown += (s, e) => Task.Run(() =>
            {
                try
                {
                    StorageFile file = WinRt.Wait(StorageFile.GetFileFromPathAsync(path));
                    var clip = WinRt.Wait(MediaClip.CreateFromFileAsync(file));
                    var c = new MediaComposition();
                    c.Clips.Add(clip);
                    double total = clip.OriginalDuration.TotalSeconds;
                    Ui(() => { film = c; length = total; status = null; save.Enabled = true; Invalidate(); });
                    for (int i = 0; i < Shots && !IsDisposed; i++)
                    {
                        var at = TimeSpan.FromSeconds(total * (i + 0.5) / Shots);
                        using (var stream = WinRt.Wait(c.GetThumbnailAsync(at, 192, 0, VideoFramePrecision.NearestKeyFrame)))
                        using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                        using (var s2 = new MemoryStream(WinRt.Read(reader, (uint)stream.Size)))
                        using (var img = Image.FromStream(s2))
                        {
                            var b = new Bitmap(img);
                            Ui(() => { strip.Add(b); Invalidate(); });
                        }
                    }
                }
                catch (Exception ex) { Program.Log("Trim: " + ex.Message); Ui(() => { if (film == null) status = "This video can't be opened"; Invalidate(); }); }
            });
        }

        Rectangle Track { get { return new Rectangle(P(24), P(20), ClientSize.Width - P(48), P(76)); } }
        int X(double k) { return Track.Left + (int)(k * Track.Width); }
        static string Time(double s) { return ((int)s / 60) + ":" + (s % 60).ToString("00.0"); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Typography.Prepare(g);
            Rectangle t = Track;
            g.FillRectangle(Brushes.Black, t);
            float w = t.Width / (float)Shots;
            for (int i = 0; i < strip.Count; i++) g.DrawImage(strip[i], new RectangleF(t.Left + i * w, t.Top, w + 1, t.Height));
            using (var shade = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
            {
                g.FillRectangle(shade, t.Left, t.Top, X(from) - t.Left, t.Height);
                g.FillRectangle(shade, X(to), t.Top, t.Right - X(to), t.Height);
            }
            using (var yellow = new Pen(Color.FromArgb(255, 204, 0), P(3))) g.DrawRectangle(yellow, X(from), t.Top, X(to) - X(from), t.Height);
            using (var b = new SolidBrush(Color.FromArgb(255, 204, 0)))
            {
                g.FillRectangle(b, X(from) - P(9), t.Top - P(2), P(10), t.Height + P(4));
                g.FillRectangle(b, X(to) - P(1), t.Top - P(2), P(10), t.Height + P(4));
            }
            string text = status ?? Time(from * length) + " – " + Time(to * length) + "   (" + Time((to - from) * length) + ")";
            using (var b = new SolidBrush(Color.FromArgb(220, 255, 255, 255))) g.DrawStringAA(text, Font, b, P(20), P(112));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (film == null || !save.Enabled || e.Y > Track.Bottom + P(6)) return;
            drag = Math.Abs(e.X - X(from)) <= Math.Abs(e.X - X(to)) ? 0 : 1;
            OnMouseMove(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (drag < 0) return;
            double k = Math.Max(0, Math.Min(1, (e.X - Track.Left) / (double)Track.Width)), min = Math.Min(1, 0.5 / Math.Max(0.5, length));
            if (drag == 0) from = Math.Max(0, Math.Min(k, to - min)); else to = Math.Min(1, Math.Max(k, from + min));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e) { drag = -1; }

        void Save()
        {
            save.Enabled = false; status = "Saving…"; Invalidate();
            MediaComposition c = film;
            var start = TimeSpan.FromSeconds(from * length);
            var end = TimeSpan.FromSeconds((1 - to) * length);
            Task.Run(() =>
            {
                try
                {
                    c.Clips[0].TrimTimeFromStart = start;
                    c.Clips[0].TrimTimeFromEnd = end;
                    StorageFolder dir = WinRt.Wait(StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)));
                    StorageFile output = WinRt.Wait(dir.CreateFileAsync(Path.GetFileNameWithoutExtension(path) + " trimmed.mp4", CreationCollisionOption.GenerateUniqueName));
                    TranscodeFailureReason result = WinRt.Wait(c.RenderToFileAsync(output, MediaTrimmingPreference.Precise), 600000);
                    if (result != TranscodeFailureReason.None) throw new InvalidOperationException(result.ToString());
                    string saved = output.Path;
                    Ui(() => { Close(); CaptureAfter.File(saved); });
                }
                catch (Exception ex) { Program.Log("Trim save: " + ex.Message); Ui(() => { status = "Couldn't save the trimmed video"; save.Enabled = true; Invalidate(); }); }
            });
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { foreach (Bitmap b in strip) b.Dispose(); strip.Clear(); base.OnFormClosed(e); }
    }
}
