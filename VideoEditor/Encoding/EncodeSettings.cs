namespace VideoEditor.Encoding
{
    public sealed class AudioTrackSettings
    {
        /// <summary>Index among audio streams (the N in "0:a:N").</summary>
        public int AudioIndex { get; set; }
        public bool Include { get; set; } = true;
        /// <summary>Linear gain, 1.0 = unchanged.</summary>
        public double Volume { get; set; } = 1.0;
    }

    public enum AudioNormalize
    {
        Off,
        /// <summary>EBU R128 loudness to <see cref="EncodeSettings.LoudnessTarget"/> LUFS (measured first, then applied linearly).</summary>
        Loudness,
        /// <summary>dynaudnorm: evens out quiet and loud parts over time.</summary>
        Dynamic,
    }

    /// <summary>loudnorm's first-pass measurements, fed back into the second pass for a linear (transparent) gain.</summary>
    public sealed record LoudnessMeasurement(string InputI, string InputTp, string InputLra, string InputThresh, string TargetOffset);

    public enum ResolutionMode
    {
        /// <summary>Keep the source size.</summary>
        Source,
        /// <summary>Largest size the bitrate can carry cleanly (only differs from Source with a size target).</summary>
        Auto,
        /// <summary>Scale so the short side is <see cref="ResolutionSetting.ShortSide"/> (720 = 720p, also for vertical video).</summary>
        Fixed,
    }

    public readonly record struct ResolutionSetting(ResolutionMode Mode, int ShortSide = 0)
    {
        public static ResolutionSetting Source => new(ResolutionMode.Source);
        public static ResolutionSetting Auto => new(ResolutionMode.Auto);
        public static ResolutionSetting P(int shortSide) => new(ResolutionMode.Fixed, shortSide);
    }

    /// <summary>Everything the user chose for one encode. Plain data, no UI.</summary>
    public sealed class EncodeSettings
    {
        public required string InputPath { get; init; }
        public required string OutputPath { get; init; }

        /// <summary>Trim start in seconds.</summary>
        public double Start { get; set; }
        /// <summary>Trim end in seconds; null = end of video.</summary>
        public double? End { get; set; }

        /// <summary>Target file size in MB (1 MB = 1024×1024 bytes, as Explorer shows it). 0 = no target, encode for quality.</summary>
        public double TargetSizeMB { get; set; }

        /// <summary>Fraction of the target kept free for container overhead and encoder variance.</summary>
        public double SizeSafetyMargin { get; set; } = 0.03;

        /// <summary>ffmpeg encoder name, see <see cref="EncoderCatalog"/>.</summary>
        public string EncoderId { get; set; } = "libx264";
        /// <summary>Encoder speed/quality preset; null = the encoder's default.</summary>
        public string? Preset { get; set; }

        public ResolutionSetting Resolution { get; set; } = ResolutionSetting.Source;
        /// <summary>Output frame rate; null = source. Never raised above the source.</summary>
        public double? Fps { get; set; }

        /// <summary>Copy the video stream as-is (no re-encode). Fast, lossless, but cuts land on keyframes and the size target can't be enforced.</summary>
        public bool CopyVideo { get; set; }

        /// <summary>Extra ffmpeg output options, appended after everything the app sets (so they can override it).</summary>
        public string ExtraArgs { get; set; } = "";

        public bool MuteAudio { get; set; }
        public int AudioBitrateKbps { get; set; } = 128;
        /// <summary>1 = mono, 2 = stereo.</summary>
        public int AudioChannels { get; set; } = 2;
        public AudioNormalize Normalize { get; set; } = AudioNormalize.Off;
        /// <summary>Integrated loudness target for <see cref="AudioNormalize.Loudness"/>; -16 LUFS is a common "online clip" level.</summary>
        public double LoudnessTarget { get; set; } = -16;
        /// <summary>Filled in by EncodeJob's measuring pass; without it loudnorm runs single-pass (dynamic).</summary>
        public LoudnessMeasurement? Loudness { get; set; }
        public List<AudioTrackSettings> AudioTracks { get; set; } = new();

        public EncoderInfo Encoder => EncoderCatalog.Get(EncoderId);

        /// <summary>
        /// Default track setup for a file. Matches the old hardcoded behaviour: one track as-is;
        /// with two or more, mix the first two at 0.15 and 0.5 (what "volume=0.3 / volume=1"
        /// followed by amix's old normalize=1 halving actually produced).
        /// </summary>
        public static List<AudioTrackSettings> DefaultAudioTracks(MediaInfo info)
        {
            var list = new List<AudioTrackSettings>();
            for (int i = 0; i < info.Audio.Count; i++)
            {
                var t = new AudioTrackSettings { AudioIndex = i };
                if (info.Audio.Count >= 2)
                {
                    t.Include = i < 2;
                    t.Volume = i == 0 ? 0.15 : 0.5;
                }
                list.Add(t);
            }
            return list;
        }
    }
}
