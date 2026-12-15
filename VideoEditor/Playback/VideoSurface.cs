using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace VideoEditor.Playback
{
    /// <summary>
    /// Shows raw BGRA frames. Frames are copied into one reusable bitmap (no per-frame allocations),
    /// and can be pushed from any thread.
    /// </summary>
    public sealed class VideoSurface : Control
    {
        private readonly object gate = new();
        private Bitmap? frame;
        private int invalidatePending;

        public VideoSurface()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Black;
        }

        /// <summary>Copies a BGRA frame (width*4 bytes per row) and schedules a repaint. Thread-safe.</summary>
        public void SetFrame(byte[] data, int width, int height)
        {
            lock (gate)
            {
                if (frame == null || frame.Width != width || frame.Height != height)
                {
                    frame?.Dispose();
                    frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
                }

                var bd = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    int rowBytes = width * 4;
                    if (bd.Stride == rowBytes)
                    {
                        Marshal.Copy(data, 0, bd.Scan0, rowBytes * height);
                    }
                    else
                    {
                        for (int y = 0; y < height; y++)
                            Marshal.Copy(data, y * rowBytes, bd.Scan0 + y * bd.Stride, rowBytes);
                    }
                }
                finally
                {
                    frame.UnlockBits(bd);
                }
            }

            RequestRepaint();
        }

        public void Clear()
        {
            lock (gate)
            {
                frame?.Dispose();
                frame = null;
            }
            RequestRepaint();
        }

        private void RequestRepaint()
        {
            // Coalesce: at most one pending repaint, however fast frames arrive.
            if (Interlocked.Exchange(ref invalidatePending, 1) == 1)
                return;
            if (!IsHandleCreated || IsDisposed)
            {
                invalidatePending = 0;
                return;
            }
            try
            {
                BeginInvoke(() => { invalidatePending = 0; Invalidate(); });
            }
            catch (InvalidOperationException)
            {
                invalidatePending = 0; // handle went away
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            lock (gate)
            {
                if (frame == null) return;

                float scale = Math.Min((float)ClientSize.Width / frame.Width, (float)ClientSize.Height / frame.Height);
                float w = frame.Width * scale, h = frame.Height * scale;
                var dest = new RectangleF((ClientSize.Width - w) / 2, (ClientSize.Height - h) / 2, w, h);

                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(frame, dest);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (gate)
                {
                    frame?.Dispose();
                    frame = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}
