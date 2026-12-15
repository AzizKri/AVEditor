using System.Diagnostics;
using System.Globalization;
using VideoEditor.Encoding;
using VideoEditor.Playback;

namespace VideoEditor
{
    public partial class MainForm : Form
    {
        private readonly string? ffmpegPath;
        private readonly string? ffprobePath;

        private string? inputPathString;
        private string? outputPathString;
        private MediaInfo? mediaInfo;
        private CancellationTokenSource? encodeCts;

        private TimelineControl timelineControl = null!;
        private Button btnPlay = null!;
        private Button btnSetStart = null!;
        private Button btnSetEnd = null!;
        private Label lblTime = null!;
        private readonly ToolTip toolTip = new ToolTip();
        private bool isUpdatingFromTimeline = false;

        private FfmpegPlayer? player;
        private CancellationTokenSource? thumbnailCts;
        private double pendingUiPosition = -1;
        private int uiUpdatePending;

        private const string ShortcutHelp =
            "Space / K: play / pause    P: play the selection\n" +
            "\u2190 / \u2192: one frame    Shift+\u2190 / \u2192: one second    J / L: five seconds\n" +
            "I / O: set start / end at the playhead    Home / End: jump to start / end\n" +
            "Drop a video anywhere on the window to open it.";

        public MainForm(ReopenState? reopen = null)
        {
            reopenState = reopen;
            InitializeComponent();
            InitializeTimelineAndTransport();
            InitializeVideoPanel();
            InitializeAudioPanel();
            InitializeConvenience();
            InitializeThemeButtons();
            InitializeDynamicLayout();
            LoadAppSettings();

            ffmpegPath = FfmpegLocator.FindFfmpeg();
            ffprobePath = FfmpegLocator.FindFfprobe();

            if (ffmpegPath != null)
            {
                player = new FfmpegPlayer(ffmpegPath, picPreview);
                player.PositionChanged += Player_PositionChanged;
                player.EndReached += () => BeginInvokeSafe(() => { player.Pause(); UpdateTransport(); });
            }
        }

        private void InitializeTimelineAndTransport()
        {
            // Transport row under the preview
            btnPlay = new Button { Location = new Point(250, 240), Size = new Size(40, 27), Text = "\u25B6", TabStop = false };
            btnPlay.Click += (_, _) => TogglePlay();

            lblTime = new Label { Location = new Point(296, 245), AutoSize = true, Text = "00:00.000 / 00:00.000" };

            btnSetStart = new Button { Location = new Point(468, 240), Size = new Size(90, 27), Text = "Set start (I)", TabStop = false };
            btnSetStart.Click += (_, _) => SetStartAtPlayhead();

            btnSetEnd = new Button { Location = new Point(561, 240), Size = new Size(89, 27), Text = "Set end (O)", TabStop = false };
            btnSetEnd.Click += (_, _) => SetEndAtPlayhead();

            toolTip.SetToolTip(btnPlay, ShortcutHelp);
            toolTip.SetToolTip(btnSetStart, "Start the clip at the playhead (I)");
            toolTip.SetToolTip(btnSetEnd, "End the clip at the playhead (O)");

            timelineControl = new TimelineControl
            {
                Location = new Point(250, 272),
                Size = new Size(400, 72),
            };
            toolTip.SetToolTip(timelineControl, ShortcutHelp);
            timelineControl.TimeChanged += TimelineControl_TimeChanged;
            timelineControl.StartTimeChanged += TimelineControl_StartTimeChanged;
            timelineControl.EndTimeChanged += TimelineControl_EndTimeChanged;

            Controls.AddRange(new Control[] { btnPlay, lblTime, btnSetStart, btnSetEnd, timelineControl });
            UpdateTransport();
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            // Wire up text box events
            startFrom.TextChanged += StartFrom_TextChanged;
            endAt.TextChanged += EndAt_TextChanged;
            mute.CheckedChanged += (_, _) => { RestartPlaybackWithNewAudio(); UpdateAudioPanelEnabled(); UpdateEstimate(); };
            fileSize.ValueChanged += (_, _) => UpdateEstimate();
            fileSize.TextChanged += (_, _) => UpdateEstimate(); // while typing, before the box commits its value

            // Clicking into a value box selects it, so typing replaces the value instead of inserting into it.
            foreach (Control box in new Control[] { fileSize, startFrom, endAt })
                box.Enter += (_, _) => BeginInvoke(() => SelectAllText(box));
            startFrom.TextChanged += (_, _) => UpdateEstimate();
            endAt.TextChanged += (_, _) => UpdateEstimate();

            ApplyInitialWindowSize();

            if (ffmpegPath == null || ffprobePath == null)
            {
                button1.Enabled = false;
                fileInput.Enabled = false;
                MessageBox.Show(
                    "ffmpeg.exe / ffprobe.exe weren't found.\n\nPut them in the \"ffmpeg\" folder next to VideoEditor.exe:\n" +
                    Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
                    "ffmpeg missing", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // Test the GPU encoder in the background so the first Run doesn't wait on it.
            _ = DetectEncodersAsync();

            if (reopenState != null)
            {
                _ = RestoreReopenStateAsync(reopenState);
                return;
            }

            // "VideoEditor.exe video.mp4" (also what Windows' "Open with" does)
            string[] args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && File.Exists(args[1]))
                _ = LoadInputAsync(args[1]);
        }

        // ---------------------------------------------------------------- playback

        private bool HasMedia => player != null && mediaInfo != null;

        private void TogglePlay()
        {
            if (!HasMedia || encodeCts != null) return;
            if (player!.IsPlaying)
            {
                player.Pause();
            }
            else
            {
                player.SetAudio(PreviewAudioTracks(), mute.Checked);
                player.Play();
            }
            UpdateTransport();
        }

        /// <summary>Plays from the start handle and stops at the end handle.</summary>
        private void PlaySelection()
        {
            if (!HasMedia || encodeCts != null) return;
            player!.Pause();
            SeekTo(timelineControl.StartTime, keepPlaying: false, showFrame: false);
            player.SetAudio(PreviewAudioTracks(), mute.Checked);
            player.Play(stopAt: timelineControl.EndTime);
            UpdateTransport();
        }

        /// <summary>Moves the playhead. If playing, playback continues from the new spot.</summary>
        private void SeekTo(double t, bool keepPlaying = true, bool showFrame = true)
        {
            if (!HasMedia) return;
            t = Math.Clamp(t, 0, mediaInfo!.Duration);

            bool wasPlaying = player!.IsPlaying;
            player.Pause();

            timelineControl.CursorTime = t;
            timelineControl.Invalidate();

            if (wasPlaying && keepPlaying || !showFrame)
                player.SetPosition(t);
            else
                player.ShowFrameAt(t);

            if (wasPlaying && keepPlaying)
                player.Play();
            UpdateTransport(t);
        }

        private void StepFrames(int frames)
        {
            if (!HasMedia) return;
            player!.Pause();
            double fps = player.SourceFps;
            // Snap to the frame grid, then aim a hair early so float error can't skip a frame.
            double frameIndex = Math.Round(player.Position * fps) + frames;
            double t = Math.Max(0, frameIndex / fps);
            SeekTo(Math.Max(0, t - 0.0005), keepPlaying: false);
        }

        private void StepSeconds(double seconds)
        {
            if (!HasMedia) return;
            SeekTo(player!.Position + seconds);
        }

        private void SetStartAtPlayhead()
        {
            if (!HasMedia) return;
            double t = Math.Min(player!.Position, timelineControl.EndTime - 0.1);
            if (t < 0) return;
            timelineControl.StartTime = t;
            timelineControl.Invalidate();
            TimelineControl_StartTimeChanged(t);
        }

        private void SetEndAtPlayhead()
        {
            if (!HasMedia) return;
            double t = Math.Max(player!.Position, timelineControl.StartTime + 0.1);
            if (t > mediaInfo!.Duration) return;
            timelineControl.EndTime = t;
            timelineControl.Invalidate();
            TimelineControl_EndTimeChanged(t);
        }

        private void RestartPlaybackWithNewAudio()
        {
            if (!HasMedia || !player!.IsPlaying) return;
            player.Pause();
            player.SetAudio(PreviewAudioTracks(), mute.Checked);
            player.Play();
        }

        /// <summary>Called for every frame shown during playback (background thread): update the UI at most once per message loop turn.</summary>
        private void Player_PositionChanged(double t)
        {
            Interlocked.Exchange(ref pendingUiPosition, t);
            if (Interlocked.Exchange(ref uiUpdatePending, 1) == 1) return;
            BeginInvokeSafe(() =>
            {
                uiUpdatePending = 0;
                double pos = Interlocked.Exchange(ref pendingUiPosition, -1);
                if (pos < 0) return;
                timelineControl.CursorTime = pos;
                timelineControl.Invalidate();
                UpdateTransport(pos);
            });
        }

        private void UpdateTransport(double? position = null)
        {
            bool playing = player?.IsPlaying == true;
            btnPlay.Text = playing ? "\u275A\u275A" : "\u25B6";
            double pos = position ?? player?.Position ?? 0;
            double dur = mediaInfo?.Duration ?? 0;
            lblTime.Text = $"{TimeFormat.Format(pos)} / {TimeFormat.Format(dur)}";
        }

        private void picPreview_Click(object? sender, EventArgs e)
        {
            timelineControl.Focus();
            TogglePlay();
        }

        private void BeginInvokeSafe(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        // ---------------------------------------------------------------- keyboard

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Leave typing in text/number/combo boxes alone (an editable combo takes text like "1080p",
            // a dropdown uses the arrows); Escape hands the keyboard back to the timeline.
            if (ActiveControl is TextBoxBase or UpDownBase or ComboBox)
            {
                if (keyData == Keys.Escape)
                {
                    timelineControl.Focus();
                    return true;
                }
                return base.ProcessCmdKey(ref msg, keyData);
            }

            if (!HasMedia || encodeCts != null)
                return base.ProcessCmdKey(ref msg, keyData);

            switch (keyData)
            {
                case Keys.Space:
                case Keys.K:
                    TogglePlay(); return true;
                case Keys.P:
                    PlaySelection(); return true;
                case Keys.Left:
                    StepFrames(-1); return true;
                case Keys.Right:
                    StepFrames(1); return true;
                case Keys.Shift | Keys.Left:
                    StepSeconds(-1); return true;
                case Keys.Shift | Keys.Right:
                    StepSeconds(1); return true;
                case Keys.J:
                    StepSeconds(-5); return true;
                case Keys.L:
                    StepSeconds(5); return true;
                case Keys.Home:
                    SeekTo(timelineControl.StartTime); return true;
                case Keys.End:
                    SeekTo(timelineControl.EndTime); return true;
                case Keys.I:
                    SetStartAtPlayhead(); return true;
                case Keys.O:
                    SetEndAtPlayhead(); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---------------------------------------------------------------- timeline & trim fields

        private void TimelineControl_TimeChanged(double time)
        {
            if (!HasMedia) return;
            player!.Pause();
            player.ShowFrameAt(time);
            UpdateTransport(time);
        }

        private void TimelineControl_StartTimeChanged(double startTime)
        {
            isUpdatingFromTimeline = true;
            startFrom.Text = TimeFormat.Format(startTime);
            isUpdatingFromTimeline = false;
        }

        private void TimelineControl_EndTimeChanged(double endTime)
        {
            isUpdatingFromTimeline = true;
            endAt.Text = TimeFormat.Format(endTime);
            isUpdatingFromTimeline = false;
        }

        private void StartFrom_TextChanged(object? sender, EventArgs e)
        {
            if (isUpdatingFromTimeline || timelineControl.Duration <= 0) return;

            if (TimeFormat.TryParse(startFrom.Text, out double seconds) &&
                seconds >= 0 && seconds < timelineControl.EndTime)
            {
                timelineControl.StartTime = seconds;
                SeekTo(seconds, keepPlaying: false);
            }
        }

        private void EndAt_TextChanged(object? sender, EventArgs e)
        {
            if (isUpdatingFromTimeline || timelineControl.Duration <= 0) return;

            if (TimeFormat.TryParse(endAt.Text, out double seconds) &&
                seconds > timelineControl.StartTime && seconds <= timelineControl.Duration)
            {
                timelineControl.EndTime = seconds;
                SeekTo(seconds, keepPlaying: false);
            }
        }

        // ---------------------------------------------------------------- input / output

        private async void button1_Click(object sender, EventArgs e)
        {
            using OpenFileDialog dlg = new OpenFileDialog
            {
                Filter = "Video files|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.flv;*.ts;*.m4v|All files|*.*",
                InitialDirectory = Directory.Exists(appSettings.LastInputFolder) ? appSettings.LastInputFolder : "",
            };

            if (dlg.ShowDialog() != DialogResult.OK)
                return;

            await LoadInputAsync(dlg.FileName);
        }

        private async Task LoadInputAsync(string path)
        {
            if (ffprobePath == null || ffmpegPath == null || player == null) return;

            MediaInfo info;
            try
            {
                UseWaitCursor = true;
                info = await MediaProbe.ProbeAsync(ffprobePath, path);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Couldn't read this file:\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            finally
            {
                UseWaitCursor = false;
            }

            if (info.Video == null)
            {
                MessageBox.Show("This file has no video stream.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string dir = Path.GetDirectoryName(path)!;
            string name = Path.GetFileNameWithoutExtension(path);

            inputPathString = path;
            mediaInfo = info;
            filePath.Text = name;
            outputPathString = Path.Combine(dir, name + "_cut.mp4");
            outputPath.Text = name + "_cut.mp4";

            // Initialize timeline with video duration
            double duration = info.Duration;
            timelineControl.Duration = duration;
            timelineControl.StartTime = 0;
            timelineControl.EndTime = duration;
            timelineControl.CursorTime = 0;
            timelineControl.SetThumbnails(Array.Empty<Image?>());
            timelineControl.Invalidate();

            // Update text boxes
            isUpdatingFromTimeline = true;
            startFrom.Text = TimeFormat.Format(0);
            endAt.Text = TimeFormat.Format(duration);
            isUpdatingFromTimeline = false;

            log.Clear();
            var v = info.Video;
            AppendLog(string.Create(CultureInfo.InvariantCulture,
                $"{v.Width}x{v.Height} {v.Codec} @ {v.Fps:0.##} fps, {TimeFormat.Format(duration)}"));
            foreach (var a in info.Audio)
                AppendLog("Audio: " + a.DisplayName);
            AppendLog("");
            AppendLog(ShortcutHelp.Replace("\n", "\r\n"));
            UpdateEstimate();

            LoadAudioTracks(info);
            player.Open(path, info);
            player.ShowFrameAt(0);
            UpdateTransport(0);
            timelineControl.Focus();

            await LoadThumbnailsAsync(path, info);
        }

        private async Task LoadThumbnailsAsync(string path, MediaInfo info)
        {
            thumbnailCts?.Cancel();
            var cts = thumbnailCts = new CancellationTokenSource();

            var v = info.Video!;
            double aspect = v.Height > 0 ? (double)v.Width / v.Height : 16.0 / 9;
            int stripHeight = timelineControl.Height - 17;
            int count = Math.Max(1, (int)Math.Round(timelineControl.Width / (stripHeight * aspect)));
            thumbnailsWidth = timelineControl.Width;

            try
            {
                Image?[] thumbs = await ThumbnailGenerator.GenerateAsync(ffmpegPath!, path, info.Duration, count, stripHeight * 2, cts.Token);
                if (cts.IsCancellationRequested || path != inputPathString)
                {
                    foreach (var t in thumbs) t?.Dispose();
                    return;
                }
                timelineControl.SetThumbnails(thumbs);
            }
            catch (OperationCanceledException) { }
        }

        private void outputFile_Click(object sender, EventArgs e)
        {
            using SaveFileDialog dlg = new SaveFileDialog
            {
                Filter = "MP4 File|*.mp4",
                FileName = outputPathString != null ? Path.GetFileName(outputPathString) : "",
                InitialDirectory = outputPathString != null ? Path.GetDirectoryName(outputPathString) : "",
            };

            if (dlg.ShowDialog() == DialogResult.OK)
            {
                outputPath.Text = Path.GetFileName(dlg.FileName);
                outputPathString = dlg.FileName;
            }
        }

        // ---------------------------------------------------------------- encode

        private async void button1_Click_1(object sender, EventArgs e)
        {
            // While encoding, the Run button is a Cancel button.
            if (encodeCts != null)
            {
                encodeCts.Cancel();
                return;
            }

            if (ffmpegPath == null || mediaInfo == null || inputPathString == null || outputPathString == null)
            {
                MessageBox.Show("Select an input video first.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            EncodeSettings settings;
            try
            {
                settings = ReadSettings();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            RememberAudioMix();
            SaveAppSettings();

            if (!ConfirmOverwrite(outputPathString))
                return;

            await RunJobAsync(async (job, progress, ct) =>
            {
                EncodeResult result = await Task.Run(() => job.RunAsync(settings, mediaInfo, progress, ct));
                string targetNote = settings.TargetSizeMB > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" (target {settings.TargetSizeMB} MB)")
                    : "";
                if (!result.HitTarget)
                    BeginInvoke(() => MessageBox.Show(this, "The output is still over the target size. Try a smaller target, a lower resolution or a shorter clip.",
                        "Over target", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                return string.Create(CultureInfo.InvariantCulture,
                    $"{result.OutputBytes / FfmpegCommandBuilder.BytesPerMB:0.00} MB{targetNote}");
            });
        }

        private bool ConfirmOverwrite(string path) =>
            !File.Exists(path) ||
            MessageBox.Show($"{Path.GetFileName(path)} already exists. Overwrite it?", "Overwrite",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

        /// <summary>
        /// Shared encode flow: pauses playback, locks the UI, turns Run into Cancel, shows progress,
        /// and reports the result line the work returns (or the error).
        /// </summary>
        private async Task RunJobAsync(Func<EncodeJob, IProgress<double>, CancellationToken, Task<string>> work)
        {
            if (ffmpegPath == null || encodeCts != null) return;

            player?.Pause();
            UpdateTransport();
            var cts = encodeCts = new CancellationTokenSource();
            SetEncoding(true);
            SetLastOutput(null);
            log.Clear();
            DateTime jobStart = DateTime.Now;

            try
            {
                var progress = new Progress<double>(f => progressBar.Value = (int)Math.Round(Math.Clamp(f, 0, 1) * progressBar.Maximum));
                var job = new EncodeJob(ffmpegPath, line => BeginInvokeSafe(() => AppendLog(line)));
                var sw = Stopwatch.StartNew();

                string summary = await work(job, progress, cts.Token);

                progressBar.Value = progressBar.Maximum;
                AppendLog("");
                AppendLog(string.Create(CultureInfo.InvariantCulture, $"Done in {sw.Elapsed.TotalSeconds:0.0} s: {summary}"));
                // Only offer the file if this job wrote it (an edited command may write somewhere else).
                if (outputPathString != null && File.Exists(outputPathString) && File.GetLastWriteTime(outputPathString) >= jobStart.AddSeconds(-2))
                    SetLastOutput(outputPathString);
            }
            catch (OperationCanceledException)
            {
                AppendLog("");
                AppendLog("Cancelled.");
                if (outputPathString != null) TryDelete(outputPathString);
                progressBar.Value = 0;
            }
            catch (Exception ex)
            {
                AppendLog("");
                AppendLog(ex.Message);
                MessageBox.Show(ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                progressBar.Value = 0;
            }
            finally
            {
                cts.Dispose();
                encodeCts = null;
                SetEncoding(false);
            }
        }

        private EncodeSettings ReadSettings()
        {
            double start = 0;
            if (!string.IsNullOrWhiteSpace(startFrom.Text) && !TimeFormat.TryParse(startFrom.Text, out start))
                throw new FormatException("Invalid start time. Use mm:ss, hh:mm:ss or add .fff for milliseconds.");

            double? end = null;
            if (!string.IsNullOrWhiteSpace(endAt.Text))
            {
                if (!TimeFormat.TryParse(endAt.Text, out double endSec))
                    throw new FormatException("Invalid end time. Use mm:ss, hh:mm:ss or add .fff for milliseconds.");
                end = endSec;
            }

            var settings = new EncodeSettings
            {
                InputPath = inputPathString!,
                OutputPath = outputPathString!,
                Start = start,
                End = end,
                TargetSizeMB = ReadTargetSize(),
                MuteAudio = mute.Checked,
            };
            ApplyVideoSettings(settings);
            ApplyAudioSettings(settings);
            return settings;
        }

        private static void SelectAllText(Control box)
        {
            switch (box)
            {
                case TextBox tb: tb.SelectAll(); break;
                case NumericUpDown nud: nud.Select(0, nud.Text.Length); break;
            }
        }

        /// <summary>The size box's typed text (it only commits its Value on leaving the box), else its Value.</summary>
        private double ReadTargetSize()
        {
            if (decimal.TryParse(fileSize.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal typed))
                return (double)Math.Clamp(typed, fileSize.Minimum, fileSize.Maximum);
            return (double)fileSize.Value;
        }

        private void SetEncoding(bool encoding)
        {
            button1.Text = encoding ? "Cancel" : "Run";
            fileInput.Enabled = !encoding;
            outputFile.Enabled = !encoding;
            fileSize.Enabled = !encoding;
            startFrom.Enabled = !encoding;
            endAt.Enabled = !encoding;
            mute.Enabled = !encoding;
            timelineControl.Enabled = !encoding;
            btnPlay.Enabled = !encoding;
            btnSetStart.Enabled = !encoding;
            btnSetEnd.Enabled = !encoding;
            videoGroup.Enabled = !encoding;
            audioGroup.Enabled = !encoding;
            btnThemeSystem.Enabled = btnThemeLight.Enabled = btnThemeDark.Enabled = !encoding;
            if (encoding) progressBar.Value = 0;
            else if (themeReopenPending) BeginInvoke(ReopenForTheme); // Windows' theme changed mid-encode
        }

        private void AppendLog(string line) => log.AppendText(line + "\r\n");

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveAppSettings();
            encodeCts?.Cancel();
            thumbnailCts?.Cancel();
            player?.Pause();
            base.OnFormClosing(e);
        }

        // designer-wired empty handlers
        private void label1_Click(object sender, EventArgs e) { }
        private void label2_Click(object sender, EventArgs e) { }
        private void label3_Click(object sender, EventArgs e) { }
        private void label4_Click(object sender, EventArgs e) { }
        private void duration_ValueChanged(object sender, EventArgs e) { }
    }
}
