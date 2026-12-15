using System.Globalization;
using VideoEditor.Encoding;

namespace VideoEditor
{
    /// <summary>The "Audio" panel: per-track include/volume/solo, normalization, channels and bitrate.</summary>
    public partial class MainForm
    {
        private GroupBox audioGroup = null!;
        private ComboBox cmbNormalize = null!;
        private ComboBox cmbChannels = null!;
        private ComboBox cmbAudioBitrate = null!;
        private Panel tracksPanel = null!;
        private Label lblNoAudio = null!;
        private readonly List<TrackRow> trackRows = new();
        private int? soloTrack;
        private readonly System.Windows.Forms.Timer audioPreviewDebounce = new() { Interval = 300 };

        private sealed class TrackRow
        {
            public required int AudioIndex { get; init; }
            public required CheckBox Include { get; init; }
            public required TrackBar Volume { get; init; }
            public required TextBox Percent { get; init; }
            /// <summary>The exact volume in percent. The slider snaps to 5% steps; the box can hold any whole number.</summary>
            public int VolumePercent { get; set; }
            public bool Syncing { get; set; }
            public required CheckBox Solo { get; init; }
        }

        private static readonly int[] AudioBitrates = { 64, 96, 128, 160, 192 };

        private void InitializeAudioPanel()
        {
            audioGroup = new GroupBox { Text = "Audio", Location = new Point(662, 348), Size = new Size(266, 226) };

            const int labelX = 10, fieldX = 82;
            int y = 24;

            audioGroup.Controls.Add(new Label { Text = "Normalize", Location = new Point(labelX, y + 3), AutoSize = true });
            cmbNormalize = new ComboBox { Location = new Point(fieldX, y), Width = 174, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbNormalize.Items.AddRange(new object[] { "Off", "Loudness", "Dynamic" });
            cmbNormalize.SelectedIndex = 0;
            y += 31;

            audioGroup.Controls.Add(new Label { Text = "Output", Location = new Point(labelX, y + 3), AutoSize = true });
            cmbChannels = new ComboBox { Location = new Point(fieldX, y), Width = 84, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbChannels.Items.AddRange(new object[] { "Stereo", "Mono" });
            cmbChannels.SelectedIndex = 0;
            cmbAudioBitrate = new ComboBox { Location = new Point(fieldX + 90, y), Width = 84, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbAudioBitrate.Items.AddRange(AudioBitrates.Select(b => (object)$"{b} kbps").ToArray());
            cmbAudioBitrate.SelectedIndex = Array.IndexOf(AudioBitrates, 128);
            y += 33;

            tracksPanel = new Panel { Location = new Point(6, y), Size = new Size(254, 226 - y - 6), AutoScroll = true };
            lblNoAudio = new Label { Text = "Load a video to see its audio tracks", Location = new Point(4, 6), AutoSize = true, ForeColor = SystemColors.GrayText };
            tracksPanel.Controls.Add(lblNoAudio);

            audioGroup.Controls.AddRange(new Control[] { cmbNormalize, cmbChannels, cmbAudioBitrate, tracksPanel });
            Controls.Add(audioGroup);

            toolTip.SetToolTip(cmbNormalize,
                "Loudness: measures the clip, then sets one gain so it plays at a consistent level.\n" +
                "Dynamic: evens out quiet and loud parts over time.\nApplies to the exported file (does not apply to preview though)");
            toolTip.SetToolTip(cmbChannels, "Mono plays the same audio on both sides");
            toolTip.SetToolTip(cmbAudioBitrate, "Audio bitrate");

            cmbNormalize.SelectedIndexChanged += (_, _) => UpdateEstimate();
            cmbChannels.SelectedIndexChanged += (_, _) => UpdateEstimate();
            cmbAudioBitrate.SelectedIndexChanged += (_, _) => UpdateEstimate();

            audioPreviewDebounce.Tick += (_, _) =>
            {
                audioPreviewDebounce.Stop();
                RestartPlaybackWithNewAudio();
            };
        }

        /// <summary>Builds one row per audio track, using the remembered mix for this track layout if there is one.</summary>
        private void LoadAudioTracks(MediaInfo info)
        {
            tracksPanel.SuspendLayout();
            foreach (var row in trackRows)
            {
                row.Include.Dispose();
                row.Volume.Dispose();
                row.Percent.Dispose();
                row.Solo.Dispose();
            }
            trackRows.Clear();
            soloTrack = null;

            lblNoAudio.Text = "This video has no audio.";
            lblNoAudio.Visible = info.Audio.Count == 0;

            var remembered = AudioLayoutMemory.Load(info);
            var defaults = EncodeSettings.DefaultAudioTracks(info);
            // Rows are built after the form was scaled for the screen's DPI, so scale them the same way, and
            // fit them to the panel's width (leaving room for a scrollbar when there are many tracks).
            float k = videoGroup.Width / 266f;
            int S(int v) => (int)Math.Round(v * k);
            int rowH = S(30), chkW = S(100), pctW = S(44), soloW = S(24);
            int width = tracksPanel.ClientSize.Width - S(4) - (info.Audio.Count * rowH > tracksPanel.ClientSize.Height ? SystemInformation.VerticalScrollBarWidth : 0);
            int barW = Math.Max(S(40), width - S(2) - chkW - pctW - S(2) - soloW);

            for (int i = 0; i < info.Audio.Count; i++)
            {
                var a = info.Audio[i];
                bool include = remembered?[i].Include ?? defaults[i].Include;
                double volume = remembered?[i].Volume ?? defaults[i].Volume;
                int y = S(2) + i * rowH;
                int barX = S(2) + chkW;

                string label = $"{i + 1} · {(string.IsNullOrEmpty(a.Title) ? $"{a.Codec} {a.Channels}ch" : a.Title)}";
                var chk = new CheckBox { Text = label, Checked = include, Location = new Point(S(2), y + S(2)), Size = new Size(chkW, S(22)), AutoEllipsis = true };
                int volumePercent = Math.Clamp((int)Math.Round(volume * 100), 0, MaxVolumePercent);
                // One slider step is 5%, so dragging snaps to 0, 5, ... 100 ... 200%.
                var bar = new TrackBar
                {
                    Minimum = 0, Maximum = MaxVolumePercent / VolumeStep, SmallChange = 1, LargeChange = 5, TickStyle = TickStyle.None,
                    AutoSize = false, Location = new Point(barX, y), Size = new Size(barW - S(4), S(26)),
                    Value = (int)Math.Round(volumePercent / (double)VolumeStep),
                };
                var pct = new TextBox
                {
                    Location = new Point(barX + barW, y + S(3)), Size = new Size(pctW, S(20)), TextAlign = HorizontalAlignment.Right,
                    MaxLength = 4,
                };
                var solo = new CheckBox
                {
                    Text = "S", Appearance = Appearance.Button, Location = new Point(barX + barW + pctW + S(2), y + S(1)), Size = new Size(soloW, soloW),
                    TextAlign = ContentAlignment.MiddleCenter, Font = new Font(Font.FontFamily, 8F, FontStyle.Bold),
                };

                var row = new TrackRow { AudioIndex = i, Include = chk, Volume = bar, Percent = pct, Solo = solo, VolumePercent = volumePercent };
                trackRows.Add(row);
                UpdatePercentLabel(row);

                toolTip.SetToolTip(chk, a.DisplayName + "\nUntick to leave this track out of the export");
                toolTip.SetToolTip(bar, "Track volume (0–200%)");
                toolTip.SetToolTip(pct, "Volume in percent (0–200). Double-click to reset to 100%");
                toolTip.SetToolTip(solo, "Solo: hear only this track in the preview (doesn't affect the export)");

                chk.CheckedChanged += (_, _) => { UpdateRowEnabled(row); OnAudioMixChanged(); };
                bar.ValueChanged += (_, _) =>
                {
                    if (row.Syncing) return;
                    row.VolumePercent = bar.Value * VolumeStep;
                    UpdatePercentLabel(row);
                    OnAudioMixChanged();
                };
                pct.KeyDown += (_, e) =>
                {
                    if (e.KeyCode == Keys.Enter) { CommitPercentBox(row); pct.SelectAll(); e.SuppressKeyPress = true; }
                    else if (e.KeyCode == Keys.Escape) { UpdatePercentLabel(row); pct.SelectAll(); e.SuppressKeyPress = true; }
                    else if (e.KeyCode is Keys.Up or Keys.Down)
                    {
                        CommitPercentBox(row);
                        SetVolumePercent(row, row.VolumePercent + (e.KeyCode == Keys.Up ? 1 : -1));
                        pct.SelectAll();
                        e.SuppressKeyPress = true;
                    }
                };
                pct.Leave += (_, _) => CommitPercentBox(row);
                pct.DoubleClick += (_, _) => SetVolumePercent(row, 100);
                solo.CheckedChanged += (_, _) => OnSoloChanged(row);

                UpdateRowEnabled(row);
                tracksPanel.Controls.AddRange(new Control[] { chk, bar, pct, solo });
            }

            tracksPanel.ResumeLayout();
            UpdateAudioPanelEnabled();
        }

        private const int MaxVolumePercent = 200, VolumeStep = 5;

        private static void UpdatePercentLabel(TrackRow row) => row.Percent.Text = $"{row.VolumePercent}%";

        /// <summary>Reads the typed volume ("73", "73%" or "73.4"); anything unreadable puts the old value back.</summary>
        private void CommitPercentBox(TrackRow row)
        {
            string text = row.Percent.Text.Trim().TrimEnd('%').Trim();
            if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out double v) ||
                double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v))
                SetVolumePercent(row, (int)Math.Round(v));
            else
                UpdatePercentLabel(row);
        }

        private void SetVolumePercent(TrackRow row, int percent)
        {
            percent = Math.Clamp(percent, 0, MaxVolumePercent);
            bool changed = percent != row.VolumePercent;
            row.VolumePercent = percent;
            row.Syncing = true;
            row.Volume.Value = (int)Math.Round(percent / (double)VolumeStep); // nearest 5% step
            row.Syncing = false;
            UpdatePercentLabel(row);
            if (changed) OnAudioMixChanged();
        }

        private static void UpdateRowEnabled(TrackRow row)
        {
            row.Volume.Enabled = row.Include.Checked;
            row.Percent.Enabled = row.Include.Checked;
        }

        private void UpdateAudioPanelEnabled()
        {
            bool on = !mute.Checked && trackRows.Count > 0;
            cmbNormalize.Enabled = cmbChannels.Enabled = cmbAudioBitrate.Enabled = on;
            tracksPanel.Enabled = !mute.Checked;
        }

        private void OnSoloChanged(TrackRow row)
        {
            if (row.Solo.Checked)
            {
                soloTrack = row.AudioIndex;
                foreach (var other in trackRows.Where(r => r != row))
                    other.Solo.Checked = false; // one solo at a time
            }
            else if (soloTrack == row.AudioIndex)
            {
                soloTrack = null;
            }
            audioPreviewDebounce.Stop();
            audioPreviewDebounce.Start();
        }

        private void OnAudioMixChanged()
        {
            UpdateEstimate();
            // Restart the preview's audio with the new mix once the slider settles.
            audioPreviewDebounce.Stop();
            audioPreviewDebounce.Start();
        }

        /// <summary>The mix as set in the panel (what gets exported).</summary>
        private List<AudioTrackSettings> CurrentAudioTracks() =>
            trackRows.Select(r => new AudioTrackSettings
            {
                AudioIndex = r.AudioIndex,
                Include = r.Include.Checked,
                Volume = r.VolumePercent / 100.0,
            }).ToList();

        /// <summary>What the preview plays: the mix, or just the solo'd track.</summary>
        private List<AudioTrackSettings> PreviewAudioTracks()
        {
            var tracks = CurrentAudioTracks();
            if (soloTrack is int solo)
            {
                foreach (var t in tracks)
                {
                    t.Include = t.AudioIndex == solo;
                    if (t.Include && t.Volume == 0) t.Volume = 1; // soloing a muted-down track should still be audible
                }
            }
            return tracks;
        }

        private void ApplyAudioSettings(EncodeSettings s)
        {
            s.AudioTracks = CurrentAudioTracks();
            s.Normalize = cmbNormalize.SelectedIndex switch
            {
                1 => AudioNormalize.Loudness,
                2 => AudioNormalize.Dynamic,
                _ => AudioNormalize.Off,
            };
            s.AudioChannels = cmbChannels.SelectedIndex == 1 ? 1 : 2;
            s.AudioBitrateKbps = AudioBitrates[Math.Max(0, cmbAudioBitrate.SelectedIndex)];
        }

        private void RememberAudioMix()
        {
            if (mediaInfo != null)
                AudioLayoutMemory.Save(mediaInfo, CurrentAudioTracks());
        }
    }
}
