using System.Globalization;
using System.Text;

namespace VideoEditor.Encoding
{
    /// <summary>The resolved numbers for an encode, computed once from settings + media info.</summary>
    public sealed class EncodePlan
    {
        public double Start { get; init; }
        public double Duration { get; init; }
        public bool HasAudio { get; init; }
        /// <summary>Exact byte limit when a target size was set.</summary>
        public long? TargetBytes { get; init; }
        /// <summary>Video bitrate in kbps; null = quality mode (no size target).</summary>
        public double? VideoKbps { get; set; }
        /// <summary>libx264 with a size target encodes in two passes.</summary>
        public bool TwoPass { get; set; }
    }

    /// <summary>
    /// Turns settings into ffmpeg argument lists. Pure: no processes, no UI, no file access.
    /// Arguments are returned as a list (fed to ProcessStartInfo.ArgumentList) so paths never need quoting.
    /// </summary>
    public static class FfmpegCommandBuilder
    {
        public const double BytesPerMB = 1024 * 1024;
        /// <summary>Below this the picture is mush at any resolution; refuse rather than produce garbage.</summary>
        public const double MinVideoKbps = 50;

        public static EncodePlan CreatePlan(EncodeSettings s, MediaInfo info)
        {
            if (info.Video == null)
                throw new InvalidOperationException("The input has no video stream.");
            if (info.Duration <= 0)
                throw new InvalidOperationException("Could not read the video's duration.");

            double start = s.Start;
            if (start < 0) start = 0;
            if (start >= info.Duration)
                throw new InvalidOperationException("Start time is past the end of the video.");

            double end = s.End is double e && e > 0 ? Math.Min(e, info.Duration) : info.Duration;
            if (end <= start)
                throw new InvalidOperationException("End time must be after the start time.");

            double duration = end - start;
            bool hasAudio = !s.MuteAudio && IncludedTracks(s, info).Count > 0;

            long? targetBytes = null;
            double? videoKbps = null;
            if (s.TargetSizeMB > 0)
            {
                targetBytes = (long)(s.TargetSizeMB * BytesPerMB);
                videoKbps = ComputeVideoKbps(targetBytes.Value, duration, hasAudio ? s.AudioBitrateKbps : 0, s.SizeSafetyMargin);
                if (videoKbps < MinVideoKbps)
                {
                    throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                        $"{s.TargetSizeMB} MB is too small for {duration:0.#} s of video " +
                        $"(only {Math.Max(0, videoKbps.Value):0} kbps left for video). Shorten the clip, lower the audio bitrate, or mute it."));
                }
            }

            return new EncodePlan
            {
                Start = start,
                Duration = duration,
                HasAudio = hasAudio,
                TargetBytes = targetBytes,
                VideoKbps = videoKbps,
                TwoPass = videoKbps != null && s.Encoder == VideoEncoder.Libx264,
            };
        }

        /// <summary>
        /// Video bitrate that fits the target: the size budget minus the safety margin
        /// (container overhead, rate-control variance), minus what the audio will take.
        /// </summary>
        public static double ComputeVideoKbps(long targetBytes, double durationSec, int audioKbps, double safetyMargin)
        {
            double budgetBits = targetBytes * 8.0 * (1 - safetyMargin);
            double audioBits = audioKbps * 1000.0 * durationSec;
            return (budgetBits - audioBits) / durationSec / 1000.0;
        }

        /// <param name="pass">0 = single pass, 1 = first pass (analysis only), 2 = second pass.</param>
        /// <param name="passLogPrefix">Two-pass stats file prefix (relative to the working directory).</param>
        public static List<string> Build(EncodeSettings s, MediaInfo info, EncodePlan plan, int pass = 0, string? passLogPrefix = null)
        {
            var a = new List<string> { "-hide_banner", "-y", "-nostats", "-progress", "pipe:1" };

            if (plan.Start > 0)
                a.AddRange(new[] { "-ss", TimeFormat.Arg(plan.Start) });
            a.AddRange(new[] { "-i", s.InputPath });
            a.AddRange(new[] { "-t", TimeFormat.Arg(plan.Duration) });

            // --- Audio graph (built first: -filter_complex must come before the maps that use it)
            bool firstPass = pass == 1;
            List<AudioTrackSettings> tracks = IncludedTracks(s, info);
            string? audioMap = null;
            if (plan.HasAudio && !firstPass)
            {
                if (tracks.Count == 1 && tracks[0].Volume == 1.0)
                {
                    audioMap = $"0:a:{tracks[0].AudioIndex}";
                }
                else
                {
                    a.AddRange(new[] { "-filter_complex", BuildAudioFilter(tracks) });
                    audioMap = "[aout]";
                }
            }

            // --- Video
            a.AddRange(new[] { "-map", "0:v:0" });
            a.AddRange(VideoCodecArgs(s.Encoder, plan.VideoKbps));

            // yuv420p needs even dimensions; only touch the size when the source is odd.
            var v = info.Video!;
            if (v.Width % 2 != 0 || v.Height % 2 != 0)
                a.AddRange(new[] { "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2" });

            // 8-bit 4:2:0 plays everywhere Discord embeds; 10-bit/HDR/4:4:4 sources otherwise won't.
            a.AddRange(new[] { "-pix_fmt", "yuv420p" });

            if (pass is 1 or 2)
                a.AddRange(new[] { "-pass", pass.ToString(CultureInfo.InvariantCulture), "-passlogfile", passLogPrefix ?? "ffmpeg2pass" });

            // --- Audio encode
            if (audioMap != null)
            {
                a.AddRange(new[] { "-map", audioMap });
                a.AddRange(new[] { "-c:a", "aac", "-b:a", $"{s.AudioBitrateKbps}k", "-ac", "2" });
            }
            else
            {
                a.Add("-an");
            }

            // Drop subtitle and data streams (timecode, telemetry) — Discord ignores them and some break mp4 muxing.
            a.AddRange(new[] { "-sn", "-dn" });

            if (firstPass)
            {
                a.AddRange(new[] { "-f", "null", "-" });
            }
            else
            {
                // Moov atom at the front: Discord can start playing before the whole file downloads.
                a.AddRange(new[] { "-movflags", "+faststart" });
                a.Add(s.OutputPath);
            }

            return a;
        }

        private static IEnumerable<string> VideoCodecArgs(VideoEncoder encoder, double? videoKbps)
        {
            switch (encoder)
            {
                case VideoEncoder.H264Nvenc:
                    var n = new List<string> { "-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq", "-profile:v", "high",
                                               "-spatial-aq", "1", "-rc-lookahead", "20" };
                    if (videoKbps is double nk)
                    {
                        // CBR: NVENC's VBR lands erratically (±20%), CBR within ~1% whenever the bitrate is
                        // reachable at all. When it isn't (very noisy footage at a low rate) it maxes out the
                        // quantizer and overshoots; EncodeJob then falls back to libx264 two-pass.
                        n.AddRange(new[] { "-rc", "cbr", "-multipass", "fullres",
                                           "-b:v", Kbps(nk), "-maxrate", Kbps(nk), "-bufsize", Kbps(nk * 2) });
                    }
                    else
                    {
                        n.AddRange(new[] { "-rc", "vbr", "-cq", "23", "-b:v", "0" });
                    }
                    return n;

                case VideoEncoder.Libx264:
                default:
                    var x = new List<string> { "-c:v", "libx264", "-preset", "medium", "-profile:v", "high" };
                    if (videoKbps is double xk)
                        x.AddRange(new[] { "-b:v", Kbps(xk) }); // two-pass ABR hits the average accurately on its own
                    else
                        x.AddRange(new[] { "-crf", "20" });
                    return x;
            }
        }

        /// <summary>Volume + mix graph for the given tracks; its output is labelled [aout]. Also used by the preview player.</summary>
        public static string BuildAudioFilter(List<AudioTrackSettings> tracks)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < tracks.Count; i++)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"[0:a:{tracks[i].AudioIndex}]volume={tracks[i].Volume.ToString("0.###", CultureInfo.InvariantCulture)}[a{i}];");
            }

            if (tracks.Count == 1)
            {
                // Single track with a volume change: rename the chain output
                sb.Length--; // drop trailing ';'
                sb.Replace("[a0]", "[aout]");
                return sb.ToString();
            }

            for (int i = 0; i < tracks.Count; i++)
                sb.Append($"[a{i}]");
            // normalize=0: the volumes set above are the volumes you get (normalize=1 silently divides by the input count).
            sb.Append(CultureInfo.InvariantCulture, $"amix=inputs={tracks.Count}:duration=longest:normalize=0[aout]");
            return sb.ToString();
        }

        private static List<AudioTrackSettings> IncludedTracks(EncodeSettings s, MediaInfo info) =>
            s.AudioTracks.Where(t => t.Include && t.AudioIndex >= 0 && t.AudioIndex < info.Audio.Count).ToList();

        private static string Kbps(double kbps) => Math.Max(1, Math.Round(kbps)).ToString("0", CultureInfo.InvariantCulture) + "k";

        /// <summary>Renders an argument list as a copy-pasteable command line, for the log.</summary>
        public static string ToCommandLine(IEnumerable<string> args) =>
            string.Join(" ", args.Select(arg =>
                arg.Length == 0 || arg.Any(c => char.IsWhiteSpace(c) || c is '"' or ';' or '[' or '&')
                    ? "\"" + arg.Replace("\"", "\\\"") + "\""
                    : arg));
    }
}
