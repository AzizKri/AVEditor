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
            public required Label Percent { get; init; }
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
            cmbNormalize.Items.AddRange(new object[] { "Off", "Loudness (-16 LUFS)", "Dynamic" });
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
            lblNoAudio = new Label { Text = "Load a video to see its audio tracks.", Location = new Point(4, 6), AutoSize = true, ForeColor = SystemColors.GrayText };
            tracksPanel.Controls.Add(lblNoAudio);

            audioGroup.Controls.AddRange(new Control[] { cmbNormalize, cmbChannels, cmbAudioBitrate, tracksPanel });
            Controls.Add(audioGroup);

            toolTip.SetToolTip(cmbNormalize,
                "Loudness: measures the clip, then sets one gain so it plays at a consistent level (-16 LUFS).\n" +
                "Dynamic: evens out quiet and loud parts over time.\nApplies to the exported file; the preview plays without it.");
            toolTip.SetToolTip(cmbChannels, "Mono halves what the audio needs, leaving more of the size for video.");
            toolTip.SetToolTip(cmbAudioBitrate, "Audio bitrate. It comes out of the size budget, so lower leaves more for video.");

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
            bool scroll = info.Audio.Count > 4;
            int barW = scroll ? 72 : 89;

            for (int i = 0; i < info.Audio.Count; i++)
            {
                var a = info.Audio[i];
                bool include = remembered?[i].Include ?? defaults[i].Include;
                double volume = remembered?[i].Volume ?? defaults[i].Volume;
                int y = 2 + i * 30;

                string label = $"{i + 1} · {(string.IsNullOrEmpty(a.Title) ? $"{a.Codec} {a.Channels}ch" : a.Title)}";
                var chk = new CheckBox { Text = label, Checked = include, Location = new Point(2, y + 2), Size = new Size(100, 22), AutoEllipsis = true };
                var bar = new TrackBar
                {
                    Minimum = 0, Maximum = 200, SmallChange = 5, LargeChange = 25, TickStyle = TickStyle.None,
                    AutoSize = false, Location = new Point(102, y), Size = new Size(barW, 26),
                    Value = Math.Clamp((int)Math.Round(volume * 100), 0, 200),
                };
                var pct = new Label { Location = new Point(102 + barW, y + 5), Size = new Size(44, 18), TextAlign = ContentAlignment.MiddleRight };
                var solo = new CheckBox
                {
                    Text = "S", Appearance = Appearance.Button, Location = new Point(102 + barW + 46, y + 1), Size = new Size(24, 24),
                    TextAlign = ContentAlignment.MiddleCenter, Font = new Font(Font.FontFamily, 8F, FontStyle.Bold),
                };

                var row = new TrackRow { AudioIndex = i, Include = chk, Volume = bar, Percent = pct, Solo = solo };
                trackRows.Add(row);
                UpdatePercentLabel(row);

                toolTip.SetToolTip(chk, a.DisplayName + "\nUntick to leave this track out of the export.");
                toolTip.SetToolTip(bar, "Track volume (0–200%). Double-click the percentage to reset to 100%.");
                toolTip.SetToolTip(pct, "Double-click to reset to 100%.");
                toolTip.SetToolTip(solo, "Solo: hear only this track in the preview (doesn't affect the export).");

                chk.CheckedChanged += (_, _) => { UpdateRowEnabled(row); OnAudioMixChanged(); };
                bar.ValueChanged += (_, _) => { UpdatePercentLabel(row); OnAudioMixChanged(); };
                pct.DoubleClick += (_, _) => bar.Value = 100;
                solo.CheckedChanged += (_, _) => OnSoloChanged(row);

                UpdateRowEnabled(row);
                tracksPanel.Controls.AddRange(new Control[] { chk, bar, pct, solo });
            }

            tracksPanel.ResumeLayout();
            UpdateAudioPanelEnabled();
        }

        private static void UpdatePercentLabel(TrackRow row) => row.Percent.Text = $"{row.Volume.Value}%";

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
                Volume = r.Volume.Value / 100.0,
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
