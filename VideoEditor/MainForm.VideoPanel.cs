using System.Globalization;
using VideoEditor.Encoding;

namespace VideoEditor
{
    /// <summary>The "Video" settings panel: encoder, preset, resolution, frame rate, copy mode, extra args.</summary>
    public partial class MainForm
    {
        private GroupBox videoGroup = null!;
        private ComboBox cmbEncoder = null!;
        private ComboBox cmbPreset = null!;
        private ComboBox cmbResolution = null!;
        private ComboBox cmbFps = null!;
        private CheckBox chkCopyVideo = null!;
        private Label lblEstimate = null!;
        private TextBox txtExtraArgs = null!;
        private Button btnCommand = null!;

        private IReadOnlyList<EncoderInfo> usableEncoders = new[] { EncoderCatalog.Default };
        private bool encoderChosenByUser;
        private bool encodersDetected;

        private sealed record PresetItem(string Value, string Label)
        {
            public override string ToString() => Label;
        }

        private void InitializeVideoPanel()
        {
            videoGroup = new GroupBox { Text = "Video", Location = new Point(662, 4), Size = new Size(266, 340) };

            const int labelX = 10, fieldX = 82, fieldW = 174;
            int y = 24;

            Label MakeLabel(string text) => new Label { Text = text, Location = new Point(labelX, y + 3), AutoSize = true };

            videoGroup.Controls.Add(MakeLabel("Encoder"));
            cmbEncoder = new ComboBox { Location = new Point(fieldX, y), Width = fieldW, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbEncoder.DropDownWidth = 280;
            y += 31;

            videoGroup.Controls.Add(MakeLabel("Preset"));
            cmbPreset = new ComboBox { Location = new Point(fieldX, y), Width = fieldW, DropDownStyle = ComboBoxStyle.DropDownList };
            y += 31;

            videoGroup.Controls.Add(MakeLabel("Resolution"));
            cmbResolution = new ComboBox { Location = new Point(fieldX, y), Width = fieldW, DropDownStyle = ComboBoxStyle.DropDown };
            cmbResolution.Items.AddRange(new object[] { "Auto", "Source", "1440p", "1080p", "900p", "720p", "540p", "480p", "360p" });
            cmbResolution.Text = "Auto";
            y += 31;

            videoGroup.Controls.Add(MakeLabel("Frame rate"));
            cmbFps = new ComboBox { Location = new Point(fieldX, y), Width = fieldW, DropDownStyle = ComboBoxStyle.DropDown };
            cmbFps.Items.AddRange(new object[] { "Source", "60", "30", "24" });
            cmbFps.Text = "Source";
            y += 31;

            chkCopyVideo = new CheckBox { Text = "Copy video (no re-encode)", Location = new Point(labelX, y), AutoSize = true };
            y += 26;

            lblEstimate = new Label { Location = new Point(labelX, y), Size = new Size(246, 92), Text = "" };
            y += 96;

            videoGroup.Controls.Add(new Label { Text = "Extra args", Location = new Point(labelX, y + 3), AutoSize = true });
            txtExtraArgs = new TextBox { Location = new Point(fieldX, y), Width = fieldW, Font = new Font("Consolas", 9F) };
            y += 31;

            btnCommand = new Button { Text = "Command…", Location = new Point(fieldX, y), Size = new Size(fieldW, 27) };

            videoGroup.Controls.AddRange(new Control[] { cmbEncoder, cmbPreset, cmbResolution, cmbFps, chkCopyVideo, lblEstimate, txtExtraArgs, btnCommand });
            Controls.Add(videoGroup);

            toolTip.SetToolTip(cmbEncoder, "GPU encoders are much faster; the CPU (x264) encoder gives the best quality per MB.\nOnly encoders that work on this PC are listed.");
            toolTip.SetToolTip(cmbPreset, "Speed vs. quality. Slower presets look better at the same file size.");
            toolTip.SetToolTip(cmbResolution, "Auto picks the largest size the bitrate can carry cleanly (when a size is set).\nType a number for a custom size, e.g. 800 or 800p (short side, never upscaled).");
            toolTip.SetToolTip(cmbFps, "Lower frame rate = more bits per frame. Never raised above the source. Type a number for a custom rate.");
            toolTip.SetToolTip(chkCopyVideo, "Cut without re-encoding: instant and lossless, but cuts snap to keyframes\nand the size target can't be enforced. Audio is still processed.");
            toolTip.SetToolTip(txtExtraArgs, "Extra ffmpeg output options, added last so they override the app's, e.g. -tune film");
            toolTip.SetToolTip(btnCommand, "Show the exact ffmpeg command(s), copy them, or edit and run them.");

            FillEncoders(usableEncoders, EncoderCatalog.Default);

            cmbEncoder.SelectedIndexChanged += (_, _) => { FillPresets(); UpdateEstimate(); };
            cmbEncoder.SelectionChangeCommitted += (_, _) => encoderChosenByUser = true;
            cmbPreset.SelectedIndexChanged += (_, _) => UpdateEstimate();
            cmbResolution.TextChanged += (_, _) => UpdateEstimate();
            cmbFps.TextChanged += (_, _) => UpdateEstimate();
            chkCopyVideo.CheckedChanged += (_, _) => { UpdateCopyModeEnabled(); UpdateEstimate(); };
            btnCommand.Click += async (_, _) => await ShowCommandDialogAsync();
        }

        private async Task DetectEncodersAsync()
        {
            if (ffmpegPath == null) return;
            lblEstimate.Text = "Detecting GPU encoders…";
            var usable = await EncoderCatalog.DetectUsableAsync(ffmpegPath);
            usableEncoders = usable;

            var keep = encoderChosenByUser ? SelectedEncoder : SavedEncoder(usable) ?? EncoderCatalog.PickDefault(usable);
            FillEncoders(usable, keep);
            if (!encoderChosenByUser)
                ApplySavedPreset();
            encodersDetected = true;
            UpdateEstimate();
        }

        private EncoderInfo SelectedEncoder => cmbEncoder.SelectedItem as EncoderInfo ?? EncoderCatalog.Default;

        private void FillEncoders(IReadOnlyList<EncoderInfo> encoders, EncoderInfo select)
        {
            cmbEncoder.BeginUpdate();
            cmbEncoder.Items.Clear();
            foreach (var e in encoders)
                cmbEncoder.Items.Add(e);
            cmbEncoder.EndUpdate();
            cmbEncoder.SelectedItem = encoders.FirstOrDefault(e => e.Id == select.Id) ?? encoders[0];
        }

        private void FillPresets()
        {
            var e = SelectedEncoder;
            string? previous = (cmbPreset.SelectedItem as PresetItem)?.Value;

            cmbPreset.BeginUpdate();
            cmbPreset.Items.Clear();
            for (int i = 0; i < e.Presets.Count; i++)
            {
                string p = e.Presets[i];
                string label = p;
                if (p == e.DefaultPreset) label += " (default)";
                else if (i == 0) label += " (fastest)";
                else if (i == e.Presets.Count - 1) label += " (best)";
                cmbPreset.Items.Add(new PresetItem(p, label));
            }
            cmbPreset.EndUpdate();

            // Keep the preset name when switching between encoders that share it (x264 ↔ x265), else the default.
            var items = cmbPreset.Items.Cast<PresetItem>().ToList();
            cmbPreset.SelectedItem = items.FirstOrDefault(i => i.Value == previous) ?? items.First(i => i.Value == e.DefaultPreset);
        }

        private void UpdateCopyModeEnabled()
        {
            bool reencode = !chkCopyVideo.Checked;
            cmbEncoder.Enabled = cmbPreset.Enabled = cmbResolution.Enabled = cmbFps.Enabled = reencode;
        }

        /// <summary>Copies the panel's choices into <paramref name="s"/>. Throws FormatException for unreadable custom values.</summary>
        private void ApplyVideoSettings(EncodeSettings s)
        {
            s.EncoderId = SelectedEncoder.Id;
            s.Preset = (cmbPreset.SelectedItem as PresetItem)?.Value;
            s.CopyVideo = chkCopyVideo.Checked;
            s.ExtraArgs = txtExtraArgs.Text;
            s.Resolution = ParseResolution(cmbResolution.Text);
            s.Fps = ParseFps(cmbFps.Text);
        }

        private static ResolutionSetting ParseResolution(string text)
        {
            string t = text.Trim().ToLowerInvariant();
            if (t is "" or "source") return ResolutionSetting.Source;
            if (t == "auto") return ResolutionSetting.Auto;
            if (t.EndsWith('p')) t = t[..^1];
            if (int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out int shortSide) && shortSide >= 64 && shortSide <= 4320)
                return ResolutionSetting.P(shortSide);
            throw new FormatException($"Resolution \"{text}\" isn't recognised. Use Auto, Source, or a size like 720p.");
        }

        private static double? ParseFps(string text)
        {
            string t = text.Trim().ToLowerInvariant();
            if (t is "" or "source") return null;
            if (t.EndsWith("fps")) t = t[..^3].Trim();
            if (double.TryParse(t.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double fps) && fps >= 1 && fps <= 240)
                return fps;
            throw new FormatException($"Frame rate \"{text}\" isn't recognised. Use Source or a number like 30.");
        }

        /// <summary>Live summary of what Run will produce: bitrate, output size, and a warning when the bitrate is too thin.</summary>
        private void UpdateEstimate()
        {
            if (lblEstimate == null) return;
            if (mediaInfo == null || inputPathString == null || outputPathString == null)
            {
                lblEstimate.ForeColor = SystemColors.GrayText;
                lblEstimate.Text = "Load a video to see what the settings will produce.";
                return;
            }

            EncodePlan plan;
            EncodeSettings settings;
            try
            {
                settings = ReadSettings();
                plan = FfmpegCommandBuilder.CreatePlan(settings, mediaInfo);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                lblEstimate.ForeColor = Color.Firebrick;
                lblEstimate.Text = ex.Message;
                return;
            }

            var lines = new List<string>();
            var color = SystemColors.ControlText;
            string size = $"{plan.OutWidth}×{plan.OutHeight}";
            string fps = plan.OutFps.ToString("0.##", CultureInfo.InvariantCulture);

            if (plan.CopyVideo)
            {
                lines.Add($"Copy: {size} @ {fps} fps, {mediaInfo.Video!.Codec}, untouched.");
                if (mediaInfo.BitRate is long br && br > 0)
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"≈ {br * plan.Duration / 8 / FfmpegCommandBuilder.BytesPerMB:0.#} MB (from the source bitrate)."));
                lines.Add("Cuts snap to the nearest keyframe; the size target isn't enforced.");
                if (plan.TargetBytes is long tb && mediaInfo.BitRate is long br2 && br2 * plan.Duration / 8 > tb)
                    color = Color.DarkOrange;
            }
            else
            {
                string note = plan.ResolutionNote != null ? $" ({plan.ResolutionNote})" : "";
                lines.Add($"Output: {size} @ {fps} fps{note}");

                if (plan.VideoKbps is double kbps)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture,
                        $"Video {kbps:0} kbps + audio {(plan.HasAudio ? settings.AudioBitrateKbps : 0)} kbps{(plan.TwoPass ? ", two-pass" : "")}"));
                    if (plan.LowBitrate)
                    {
                        color = Color.DarkOrange;
                        lines.Add(plan.FpsChanged || plan.OutFps <= 30
                            ? "Low bitrate for this size: expect blockiness. Try a lower resolution or a shorter clip."
                            : "Low bitrate for this size: expect blockiness. Try Auto, a lower resolution, or 30 fps.");
                    }
                }
                else
                {
                    lines.Add("No size target: encoding for quality.");
                }

                if (!plan.Encoder.EmbedsEverywhere)
                {
                    color = color == SystemColors.ControlText ? Color.DarkOrange : color;
                    lines.Add($"{plan.Encoder.Codec} may not play in Discord on every device; H.264 always does.");
                }
            }

            lblEstimate.ForeColor = color;
            lblEstimate.Text = string.Join("\n", lines);
        }

        /// <summary>Shows the exact command(s) Run would execute; the user can copy them, or edit and run them.</summary>
        private async Task ShowCommandDialogAsync()
        {
            if (mediaInfo == null || inputPathString == null || outputPathString == null)
            {
                MessageBox.Show("Select an input video first.", "Command", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            EncodeSettings settings;
            EncodePlan plan;
            try
            {
                settings = ReadSettings();
                plan = FfmpegCommandBuilder.CreatePlan(settings, mediaInfo);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                MessageBox.Show(ex.Message, "Command", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            const string passLog = "videoeditor2pass";
            var lines = new List<string>();
            if (plan.TwoPass)
            {
                lines.Add("# Pass 1 analyses the video, pass 2 encodes it. Both run in the temp folder.");
                lines.Add("ffmpeg " + FfmpegCommandBuilder.ToCommandLine(FfmpegCommandBuilder.Build(settings, mediaInfo, plan, 1, passLog)));
                lines.Add("ffmpeg " + FfmpegCommandBuilder.ToCommandLine(FfmpegCommandBuilder.Build(settings, mediaInfo, plan, 2, passLog)));
            }
            else
            {
                lines.Add("ffmpeg " + FfmpegCommandBuilder.ToCommandLine(FfmpegCommandBuilder.Build(settings, mediaInfo, plan)));
            }

            using var dlg = new CommandDialog(string.Join(Environment.NewLine, lines));
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            string[] edited = dlg.CommandText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            if (!ConfirmOverwrite(outputPathString))
                return;

            string output = outputPathString;
            await RunJobAsync(async (job, progress, ct) =>
            {
                await Task.Run(() => job.RunCommandLinesAsync(edited, plan.Duration, progress, ct));
                return File.Exists(output)
                    ? string.Create(CultureInfo.InvariantCulture, $"{new FileInfo(output).Length / FfmpegCommandBuilder.BytesPerMB:0.00} MB (custom command, size not checked)")
                    : "custom command finished";
            });
        }
    }
}
