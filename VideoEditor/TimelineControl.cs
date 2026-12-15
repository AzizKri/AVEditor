using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace VideoEditor
{
    /// <summary>
    /// Timeline with a time ruler, a thumbnail strip, trim handles and a playhead.
    /// Click or drag anywhere to scrub; drag the yellow handles to set start/end.
    /// </summary>
    public partial class TimelineControl : UserControl
    {
        private const int RulerHeight = 16;
        private const int HandleWidth = 8;
        private const int GrabTolerance = 7;
        private const double MinSelection = 0.1;

        private static readonly Color SelectionColor = Color.FromArgb(255, 196, 0);
        private static readonly Color CursorColor = Color.FromArgb(255, 60, 60);

        // Set at runtime from the loaded video, never in the designer.
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double Duration { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double StartTime { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double EndTime { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double CursorTime { get; set; }

        private enum DragMode { None, Start, End, Cursor }
        private DragMode dragMode = DragMode.None;

        private Image?[] thumbnails = Array.Empty<Image?>();

        /// <summary>The user moved the playhead (click, scrub, or dragging a handle).</summary>
        public event Action<double>? TimeChanged;
        public event Action<double>? StartTimeChanged;
        public event Action<double>? EndTimeChanged;

        public TimelineControl()
        {
            InitializeComponent();
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Font = new Font("Segoe UI", 7.5F);
        }

        /// <summary>Takes ownership of the images (disposes the previous set).</summary>
        public void SetThumbnails(Image?[] images)
        {
            foreach (var img in thumbnails) img?.Dispose();
            thumbnails = images;
            Invalidate();
        }

        private Rectangle Strip => new Rectangle(0, RulerHeight, Width, Math.Max(1, Height - RulerHeight - 1));

        private int ToX(double t) => Duration <= 0 ? 0 : (int)Math.Round(t / Duration * (Width - 1));

        private double ToTime(int x) => Duration <= 0 ? 0 : Math.Clamp(x / (double)(Width - 1) * Duration, 0, Duration);

        // ------------------------------------------------------------ painting

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.FromArgb(32, 32, 32));
            var strip = Strip;

            using (var stripBg = new SolidBrush(Color.FromArgb(55, 55, 55)))
                g.FillRectangle(stripBg, strip);

            if (Duration <= 0) return;

            DrawRuler(g);
            DrawThumbnails(g, strip);

            int startX = ToX(StartTime), endX = ToX(EndTime), cursorX = ToX(CursorTime);

            // Dim what gets cut
            using (var dim = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
            {
                if (startX > 0) g.FillRectangle(dim, 0, strip.Top, startX, strip.Height);
                if (endX < Width - 1) g.FillRectangle(dim, endX, strip.Top, Width - endX, strip.Height);
            }

            // Selection frame and handles
            using (var pen = new Pen(SelectionColor, 2))
                g.DrawRectangle(pen, startX + 1, strip.Top + 1, Math.Max(1, endX - startX - 2), strip.Height - 2);

            DrawHandle(g, new Rectangle(startX, strip.Top, HandleWidth, strip.Height));
            DrawHandle(g, new Rectangle(endX - HandleWidth + 1, strip.Top, HandleWidth, strip.Height));

            // Playhead
            using (var pen = new Pen(CursorColor, 2))
                g.DrawLine(pen, cursorX, 4, cursorX, Height);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(CursorColor))
                g.FillPolygon(brush, new[] { new Point(cursorX - 5, 2), new Point(cursorX + 5, 2), new Point(cursorX, 9) });
            g.SmoothingMode = SmoothingMode.None;

            if (Focused)
                ControlPaint.DrawFocusRectangle(g, new Rectangle(0, 0, Width, RulerHeight));
        }

        private void DrawRuler(Graphics g)
        {
            // Pick a tick interval that leaves ~70 px between labels
            double[] steps = { 0.1, 0.25, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 };
            double step = steps[^1];
            foreach (double s in steps)
            {
                if (s / Duration * Width >= 70) { step = s; break; }
            }

            using var tickPen = new Pen(Color.FromArgb(120, 120, 120));
            using var textBrush = new SolidBrush(Color.FromArgb(170, 170, 170));
            for (double t = 0; t <= Duration + 1e-9; t += step)
            {
                int x = ToX(t);
                g.DrawLine(tickPen, x, RulerHeight - 5, x, RulerHeight - 1);
                // minor tick halfway
                int xm = ToX(t + step / 2);
                if (t + step / 2 <= Duration) g.DrawLine(tickPen, xm, RulerHeight - 3, xm, RulerHeight - 1);

                if (x + 40 < Width)
                    g.DrawString(RulerLabel(t, step), Font, textBrush, x + 2, 0);
            }
        }

        private static string RulerLabel(double t, double step)
        {
            var ts = TimeSpan.FromSeconds(t);
            string baseText = ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
            if (step < 1)
                baseText += "." + (ts.Milliseconds / 100).ToString(CultureInfo.InvariantCulture);
            return baseText;
        }

        private void DrawThumbnails(Graphics g, Rectangle strip)
        {
            if (thumbnails.Length == 0) return;

            g.InterpolationMode = InterpolationMode.Bilinear;
            float cellW = (float)strip.Width / thumbnails.Length;
            for (int i = 0; i < thumbnails.Length; i++)
            {
                var img = thumbnails[i];
                if (img == null) continue;

                // Cover the cell, cropping the image's sides if needed
                var cell = new RectangleF(strip.Left + i * cellW, strip.Top, cellW, strip.Height);
                float srcW = img.Height * cell.Width / cell.Height;
                RectangleF src = srcW <= img.Width
                    ? new RectangleF((img.Width - srcW) / 2, 0, srcW, img.Height)
                    : new RectangleF(0, 0, img.Width, img.Height);
                g.DrawImage(img, cell, src, GraphicsUnit.Pixel);
            }
        }

        private static void DrawHandle(Graphics g, Rectangle r)
        {
            using (var brush = new SolidBrush(SelectionColor))
                g.FillRectangle(brush, r);
            using var grip = new Pen(Color.FromArgb(120, 80, 0));
            int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            g.DrawLine(grip, cx - 1, cy - 6, cx - 1, cy + 6);
            g.DrawLine(grip, cx + 1, cy - 6, cx + 1, cy + 6);
        }

        // ------------------------------------------------------------ mouse

        private DragMode HitTest(int x)
        {
            if (Duration <= 0) return DragMode.None;
            int startCenter = ToX(StartTime) + HandleWidth / 2;
            int endCenter = ToX(EndTime) - HandleWidth / 2;
            int dStart = Math.Abs(x - startCenter), dEnd = Math.Abs(x - endCenter);

            if (dStart <= GrabTolerance || dEnd <= GrabTolerance)
                return dStart < dEnd ? DragMode.Start : DragMode.End;
            return DragMode.Cursor;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left || Duration <= 0) return;

            // Grabbing a handle only works in the strip; the ruler is always for scrubbing.
            dragMode = e.Y >= RulerHeight ? HitTest(e.X) : DragMode.Cursor;
            ApplyDrag(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragMode == DragMode.None)
            {
                var hover = e.Y >= RulerHeight ? HitTest(e.X) : DragMode.Cursor;
                Cursor = hover is DragMode.Start or DragMode.End ? Cursors.SizeWE : Cursors.Default;
                return;
            }
            if (e.Button == MouseButtons.Left)
                ApplyDrag(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragMode = DragMode.None;
        }

        private void ApplyDrag(int x)
        {
            double time = ToTime(x);

            switch (dragMode)
            {
                case DragMode.Start:
                    StartTime = Math.Max(0, Math.Min(time, EndTime - MinSelection));
                    CursorTime = StartTime; // show the frame you're cutting at
                    StartTimeChanged?.Invoke(StartTime);
                    TimeChanged?.Invoke(CursorTime);
                    break;

                case DragMode.End:
                    EndTime = Math.Min(Duration, Math.Max(time, StartTime + MinSelection));
                    CursorTime = EndTime;
                    EndTimeChanged?.Invoke(EndTime);
                    TimeChanged?.Invoke(CursorTime);
                    break;

                case DragMode.Cursor:
                    CursorTime = time;
                    TimeChanged?.Invoke(CursorTime);
                    break;
            }

            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        // Let the form handle arrow keys instead of moving focus to the next control.
        protected override bool IsInputKey(Keys keyData) =>
            (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);
    }
}
