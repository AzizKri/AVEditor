using System.Text.Json;
using VideoEditor.Encoding;

namespace VideoEditor
{
    /// <summary>
    /// Choices that carry over between launches, stored as JSON in %APPDATA%\VideoEditor\settings.json.
    /// Per-clip choices (trim points, mute, copy video, track mix) are deliberately not here.
    /// </summary>
    public sealed class AppSettings
    {
        public double TargetSizeMB { get; set; }
        public string? EncoderId { get; set; }
        public string? Preset { get; set; }
        public string Resolution { get; set; } = "Auto";
        public string Fps { get; set; } = "Source";
        public string ExtraArgs { get; set; } = "";
        public AudioNormalize Normalize { get; set; } = AudioNormalize.Off;
        public int AudioChannels { get; set; } = 2;
        public int AudioBitrateKbps { get; set; } = 128;
        public AppTheme Theme { get; set; } = AppTheme.System;
        public string? LastInputFolder { get; set; }
        public int? WindowX { get; set; }
        public int? WindowY { get; set; }
        public int? WindowWidth { get; set; }
        public int? WindowHeight { get; set; }
        public bool WindowMaximized { get; set; }

        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VideoEditor", "settings.json");

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            return new();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Settings are a convenience; never fail over them.
            }
        }
    }
}
