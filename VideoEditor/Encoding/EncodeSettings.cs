namespace VideoEditor.Encoding
{
    public enum VideoEncoder
    {
        Libx264,
        H264Nvenc,
    }

    public sealed class AudioTrackSettings
    {
        /// <summary>Index among audio streams (the N in "0:a:N").</summary>
        public int AudioIndex { get; set; }
        public bool Include { get; set; } = true;
        /// <summary>Linear gain, 1.0 = unchanged.</summary>
        public double Volume { get; set; } = 1.0;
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

        public VideoEncoder Encoder { get; set; } = VideoEncoder.Libx264;

        public bool MuteAudio { get; set; }
        public int AudioBitrateKbps { get; set; } = 128;
        public List<AudioTrackSettings> AudioTracks { get; set; } = new();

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
