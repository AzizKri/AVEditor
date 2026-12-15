using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using VideoEditor.Encoding;

namespace VideoEditor
{
    /// <summary>Drag-and-drop input, the finished file's Copy / Open folder buttons, and settings kept between launches.</summary>
    public partial class MainForm
    {
        private Button btnCopyOutput = null!;
        private Button btnOpenFolder = null!;
        private string? lastOutputPath;

        private AppSettings appSettings = new();
        private string? savedEncoderId;
        private string? savedPreset;

        private void InitializeConvenience()
        {
            btnCopyOutput = new Button { Location = new Point(12, 312), Size = new Size(104, 29), Text = "Copy file", Enabled = false };
            btnOpenFolder = new Button { Location = new Point(122, 312), Size = new Size(105, 29), Text = "Open folder", Enabled = false };
            Controls.Add(btnCopyOutput);
            Controls.Add(btnOpenFolder);
            toolTip.SetToolTip(btnCopyOutput, "Copy the finished file to the clipboard");
            toolTip.SetToolTip(btnOpenFolder, "Show the finished file in Explorer");
            btnCopyOutput.Click += (_, _) => CopyOutputToClipboard();
            btnOpenFolder.Click += (_, _) => OpenOutputFolder();

            // Drop a video anywhere on the window. OLE looks up the parent chain for a drop target,
            // so registering the form covers its child controls too.
            AllowDrop = true;
            DragEnter += (_, e) => e.Effect = DroppedFile(e) != null && encodeCts == null ? DragDropEffects.Copy : DragDropEffects.None;
            DragDrop += async (_, e) =>
            {
                if (DroppedFile(e) is string path && encodeCts == null)
                {
                    Activate();
                    await LoadInputAsync(path);
                }
            };
        }

        private static string? DroppedFile(DragEventArgs e) =>
            e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files && File.Exists(files[0]) ? files[0] : null;

        // ---------------------------------------------------------------- finished file

        /// <summary>Called when a job finishes; enables the buttons if the output file is there.</summary>
        private void SetLastOutput(string? path)
        {
            lastOutputPath = path != null && File.Exists(path) ? path : null;
            btnCopyOutput.Enabled = btnOpenFolder.Enabled = lastOutputPath != null;
        }

        private void CopyOutputToClipboard()
        {
            if (lastOutputPath == null || !File.Exists(lastOutputPath))
            {
                SetLastOutput(null);
                return;
            }

            try
            {
                // A file drop list is what Explorer's Copy puts on the clipboard, Discord uploads it on paste.
                Clipboard.SetFileDropList(new StringCollection { lastOutputPath });
                AppendLog($"Copied {Path.GetFileName(lastOutputPath)} to the clipboard");
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                MessageBox.Show("Couldn't use the clipboard: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OpenOutputFolder()
        {
            if (lastOutputPath == null || !File.Exists(lastOutputPath))
            {
                SetLastOutput(null);
                return;
            }

            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add("/select," + lastOutputPath);
            Process.Start(psi)?.Dispose();
        }

        // ---------------------------------------------------------------- settings

        private void LoadAppSettings()
        {
            var s = appSettings = AppSettings.Load();

            if (s.TargetSizeMB >= 0)
                fileSize.Value = Math.Clamp((decimal)s.TargetSizeMB, fileSize.Minimum, fileSize.Maximum);

            cmbResolution.Text = string.IsNullOrWhiteSpace(s.Resolution) ? "Auto" : s.Resolution;
            cmbFps.Text = string.IsNullOrWhiteSpace(s.Fps) ? "Source" : s.Fps;
            txtExtraArgs.Text = s.ExtraArgs ?? "";

            cmbNormalize.SelectedIndex = s.Normalize switch
            {
                AudioNormalize.Loudness => 1,
                AudioNormalize.Dynamic => 2,
                _ => 0,
            };
            cmbChannels.SelectedIndex = s.AudioChannels == 1 ? 1 : 0;
            int br = Array.IndexOf(AudioBitrates, s.AudioBitrateKbps);
            cmbAudioBitrate.SelectedIndex = br >= 0 ? br : Array.IndexOf(AudioBitrates, 128);

            UpdateThemeButtons(s.Theme);
            shownDark = IsDark(s.Theme); // Program applied this theme before creating the window

            // Applied once encoder detection knows what this PC can use (see DetectEncodersAsync).
            savedEncoderId = s.EncoderId;
            savedPreset = s.Preset;

            // Put the window back where it was, if that spot is still on a screen.
            if (s.WindowX is int x && s.WindowY is int y)
            {
                var bounds = new Rectangle(x, y, Width, Height);
                if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(new Rectangle(x, y, Math.Min(Width, 200), 40))))
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = bounds.Location;
                }
            }
        }

        /// <summary>Selects the saved encoder and preset after detection, unless the user already picked one.</summary>
        private EncoderInfo? SavedEncoder(IReadOnlyList<EncoderInfo> usable) =>
            savedEncoderId == null ? null : usable.FirstOrDefault(e => e.Id == savedEncoderId);

        private void ApplySavedPreset()
        {
            if (savedPreset == null) return;
            var item = cmbPreset.Items.Cast<PresetItem>().FirstOrDefault(i => i.Value == savedPreset);
            if (item != null) cmbPreset.SelectedItem = item;
            savedPreset = null;
        }

        private void SaveAppSettings()
        {
            var s = appSettings;
            s.TargetSizeMB = ReadTargetSize();
            // Before detection finishes the combo only holds the CPU fallback; don't overwrite the saved choice with it.
            if (encodersDetected || encoderChosenByUser)
            {
                s.EncoderId = SelectedEncoder.Id;
                s.Preset = (cmbPreset.SelectedItem as PresetItem)?.Value;
            }
            s.Resolution = cmbResolution.Text.Trim();
            s.Fps = cmbFps.Text.Trim();
            s.ExtraArgs = txtExtraArgs.Text;
            s.Normalize = cmbNormalize.SelectedIndex switch
            {
                1 => AudioNormalize.Loudness,
                2 => AudioNormalize.Dynamic,
                _ => AudioNormalize.Off,
            };
            s.AudioChannels = cmbChannels.SelectedIndex == 1 ? 1 : 2;
            s.AudioBitrateKbps = AudioBitrates[Math.Max(0, cmbAudioBitrate.SelectedIndex)];
            if (inputPathString != null)
                s.LastInputFolder = Path.GetDirectoryName(inputPathString);
            // RestoreBounds is the normal-size window while maximized; Bounds otherwise.
            Rectangle normal = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (WindowState != FormWindowState.Minimized || normal.Width > 0)
            {
                s.WindowX = normal.X;
                s.WindowY = normal.Y;
                s.WindowWidth = normal.Width;
                s.WindowHeight = normal.Height;
            }
            s.WindowMaximized = WindowState == FormWindowState.Maximized;
            s.Save();
        }
    }
}
