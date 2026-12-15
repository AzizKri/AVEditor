namespace VideoEditor
{
    /// <summary>
    /// Window layout. The left column and the Video/Audio panels keep their width; the preview, timeline and
    /// log take the rest of the window. The preview keeps a 16:9 box when there's room, the log gets the
    /// remaining height, and the Audio panel's track list grows downwards.
    /// </summary>
    public partial class MainForm
    {
        private readonly System.Windows.Forms.Timer resizeSettled = new() { Interval = 250 };
        private int thumbnailsWidth;

        private void InitializeDynamicLayout()
        {
            // Positioned by LayoutMain; the designer's stretch anchors would fight it.
            foreach (Control c in new Control[] { fileInput, fileSize, button1, outputFile, progressBar, log })
                c.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            tracksPanel.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            SizeChanged += (_, _) =>
            {
                LayoutMain();
                resizeSettled.Stop();
                resizeSettled.Start();
            };

            // Work that's too slow to redo on every pixel of a drag: re-decode the preview at its new size and
            // regenerate the thumbnails if the timeline got noticeably wider or narrower.
            resizeSettled.Tick += (_, _) =>
            {
                resizeSettled.Stop();
                if (WindowState == FormWindowState.Minimized) return;
                player?.SurfaceResized();
                if (inputPathString != null && mediaInfo != null && thumbnailsWidth > 0 &&
                    Math.Abs(timelineControl.Width - thumbnailsWidth) > thumbnailsWidth * 0.15)
                {
                    _ = LoadThumbnailsAsync(inputPathString, mediaInfo);
                }
            };
        }

        private void LayoutMain()
        {
            if (audioGroup == null || WindowState == FormWindowState.Minimized) return;
            Size cs = ClientSize;
            if (cs.Width == 0 || cs.Height == 0) return;

            // The layout was designed at 96 DPI; the panels are scaled with the form, so measure the factor off one.
            float k = videoGroup.Width / 266f;
            int M(int v) => (int)Math.Round(v * k);

            SuspendLayout();

            // Right column: fixed width, Audio panel takes the height below the Video panel.
            int rw = videoGroup.Width;
            int rx = cs.Width - M(12) - rw;
            videoGroup.Location = new Point(rx, M(4));
            // Theme buttons in a row along the bottom, right-aligned under the Audio panel.
            int themeY = cs.Height - M(8) - btnThemeDark.Height;
            btnThemeDark.Location = new Point(rx + rw - btnThemeDark.Width, themeY);
            btnThemeLight.Location = new Point(btnThemeDark.Left - M(3) - btnThemeLight.Width, themeY);
            btnThemeSystem.Location = new Point(btnThemeLight.Left - M(3) - btnThemeSystem.Width, themeY);
            lblTheme.Location = new Point(btnThemeSystem.Left - M(6) - lblTheme.Width, themeY + (btnThemeDark.Height - lblTheme.Height) / 2);

            int audioTop = videoGroup.Bottom + M(4);
            audioGroup.SetBounds(rx, audioTop, rw, Math.Max(M(120), themeY - M(6) - audioTop));

            // Centre: preview, transport row and timeline, between the left column and the right panels.
            int x0 = picPreview.Left;
            int x1 = rx - M(12);
            int cw = Math.Max(M(200), x1 - x0);
            int belowPreview = M(5) + btnPlay.Height + M(5) + timelineControl.Height + M(8);
            int minLog = Math.Max(M(110), cs.Height / 5); // the log keeps a fifth of the height on big windows
            int maxPreviewH = cs.Height - M(8) - minLog - belowPreview - M(10);
            int ph = Math.Clamp(cw * 9 / 16, M(60), Math.Max(M(60), maxPreviewH));

            picPreview.SetBounds(x0, M(10), cw, ph);
            int ty = picPreview.Bottom + M(5);
            btnPlay.Location = new Point(x0, ty);
            lblTime.Location = new Point(btnPlay.Right + M(6), ty + M(5));
            btnSetEnd.Location = new Point(x0 + cw - btnSetEnd.Width, ty);
            btnSetStart.Location = new Point(btnSetEnd.Left - M(3) - btnSetStart.Width, ty);
            timelineControl.SetBounds(x0, btnPlay.Bottom + M(5), cw, timelineControl.Height);

            // Log: under the left column and the timeline, down to the bottom.
            int logTop = Math.Max(btnCopyOutput.Bottom + M(11), timelineControl.Bottom + M(8));
            log.SetBounds(log.Left, logTop, x1 - log.Left, Math.Max(M(40), cs.Height - M(8) - logTop));

            ResumeLayout(true);
        }

        /// <summary>
        /// Once the form has been scaled for the screen's DPI: never smaller than the designed size, then
        /// the saved size (if any).
        /// </summary>
        private void ApplyInitialWindowSize()
        {
            MinimumSize = Size;
            if (appSettings.WindowWidth is int w && appSettings.WindowHeight is int h)
            {
                Rectangle area = Screen.FromPoint(Location).WorkingArea;
                Size = new Size(Math.Clamp(w, MinimumSize.Width, Math.Max(MinimumSize.Width, area.Width)),
                                Math.Clamp(h, MinimumSize.Height, Math.Max(MinimumSize.Height, area.Height)));
            }
            if (appSettings.WindowMaximized)
                WindowState = FormWindowState.Maximized;
            LayoutMain();
        }
    }
}
