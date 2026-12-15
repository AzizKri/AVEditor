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
        /// <summary>Video bitrate in kbps; null = quality mode (no size target) or stream copy.</summary>
        public double? VideoKbps { get; set; }
        /// <summary>CPU encoders with a size target encode in two passes.</summary>
        public bool TwoPass { get; set; }
        /// <summary>The encoder actually used (EncodeJob may switch to a CPU encoder mid-way).</summary>
        public required EncoderInfo Encoder { get; set; }

        public bool CopyVideo { get; init; }

        public int SourceWidth { get; init; }
        public int SourceHeight { get; init; }
        public double SourceFps { get; init; }
        public int OutWidth { get; init; }
        public int OutHeight { get; init; }
        public double OutFps { get; init; }
        /// <summary>Set when Auto picked the resolution, e.g. "Auto → 720p".</summary>
        public string? ResolutionNote { get; init; }

        public bool Scaled => OutWidth != SourceWidth || OutHeight != SourceHeight;
        public bool FpsChanged => Math.Abs(OutFps - SourceFps) > 0.01;

        /// <summary>Video bits per pixel per frame: the "is this enough bitrate" measure.</summary>
        public double? BitsPerPixel => VideoKbps is double k && OutWidth > 0 && OutHeight > 0 && OutFps > 0
            ? k * 1000 / (OutWidth * (double)OutHeight * OutFps)
            : null;

        public bool LowBitrate => BitsPerPixel is double bpp && bpp < Encoder.MinBitsPerPixel;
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

        private static readonly int[] AutoShortSides = { 2160, 1440, 1080, 900, 720, 540, 480, 360 };

        public static EncodePlan CreatePlan(EncodeSettings s, MediaInfo info)
        {
            var v = info.Video ?? throw new InvalidOperationException("The input has no video stream.");
            if (info.Duration <= 0)
                throw new InvalidOperationException("Could not read the video's duration.");

            double start = Math.Max(0, s.Start);
            if (start >= info.Duration)
                throw new InvalidOperationException("Start time is past the end of the video.");

            double end = s.End is double e && e > 0 ? Math.Min(e, info.Duration) : info.Duration;
            if (end <= start)
                throw new InvalidOperationException("End time must be after the start time.");

            double duration = end - start;
            bool hasAudio = !s.MuteAudio && IncludedTracks(s, info).Count > 0;
            EncoderInfo encoder = s.Encoder;

            long? targetBytes = s.TargetSizeMB > 0 ? (long)(s.TargetSizeMB * BytesPerMB) : null;
            double? videoKbps = null;
            if (targetBytes is long tb && !s.CopyVideo)
            {
                videoKbps = ComputeVideoKbps(tb, duration, hasAudio ? s.AudioBitrateKbps : 0, s.SizeSafetyMargin);
                if (videoKbps < MinVideoKbps)
                {
                    throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                        $"{s.TargetSizeMB} MB is too small for {duration:0.#} s of video " +
                        $"(only {Math.Max(0, videoKbps.Value):0} kbps left for video). Shorten the clip, lower the audio bitrate, or mute it."));
                }
            }

            // Frame rate: only ever lowered
            double srcFps = v.Fps > 0 ? v.Fps : 30;
            double outFps = srcFps;
            if (!s.CopyVideo && s.Fps is double f && f > 0 && f < srcFps - 0.01)
                outFps = f;

            // Resolution: by the short side, so "720p" also does the right thing for vertical video. Never upscaled.
            int srcShort = Math.Min(v.Width, v.Height);
            int shortSide = srcShort;
            string? note = null;
            if (!s.CopyVideo)
            {
                switch (s.Resolution.Mode)
                {
                    case ResolutionMode.Fixed when s.Resolution.ShortSide > 0:
                        shortSide = Math.Min(s.Resolution.ShortSide, srcShort);
                        break;

                    case ResolutionMode.Auto when videoKbps is double kbps:
                        var candidates = AutoShortSides.Where(c => c < srcShort).Prepend(srcShort).ToList();
                        shortSide = candidates[^1];
                        foreach (int c in candidates)
                        {
                            var (cw, ch) = ScaledSize(v.Width, v.Height, c);
                            if (kbps * 1000 / (cw * (double)ch * outFps) >= encoder.MinBitsPerPixel)
                            {
                                shortSide = c;
                                break;
                            }
                        }
                        note = shortSide >= srcShort ? "Auto → source size" : $"Auto → {shortSide}p";
                        break;
                }
            }

            var (outW, outH) = s.CopyVideo ? (v.Width, v.Height) : ScaledSize(v.Width, v.Height, shortSide);

            return new EncodePlan
            {
                Start = start,
                Duration = duration,
                HasAudio = hasAudio,
                TargetBytes = targetBytes,
                VideoKbps = videoKbps,
                TwoPass = videoKbps != null && encoder.TwoPassForSize,
                Encoder = encoder,
                CopyVideo = s.CopyVideo,
                SourceWidth = v.Width,
                SourceHeight = v.Height,
                SourceFps = srcFps,
                OutWidth = outW,
                OutHeight = outH,
                OutFps = outFps,
                ResolutionNote = note,
            };
        }

        /// <summary>Size with the short side scaled to <paramref name="shortSide"/>, both dimensions even (4:2:0 needs it).</summary>
        public static (int W, int H) ScaledSize(int srcW, int srcH, int shortSide)
        {
            double scale = Math.Min(1.0, shortSide / (double)Math.Min(srcW, srcH));
            static int Even(double x) => Math.Max(2, (int)Math.Round(x / 2) * 2);
            int w = Even(srcW * scale), h = Even(srcH * scale);
            // Rounding to even can round odd source dimensions *up*; never exceed the source.
            if (w > srcW) w -= 2;
            if (h > srcH) h -= 2;
            return (w, h);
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
                string? post = AudioPostFilter(s);
                if (tracks.Count == 1 && tracks[0].Volume == 1.0 && post == null)
                {
                    audioMap = $"0:a:{tracks[0].AudioIndex}";
                }
                else
                {
                    a.AddRange(new[] { "-filter_complex", BuildAudioFilter(tracks, post) });
                    audioMap = "[aout]";
                }
            }

            // --- Video
            a.AddRange(new[] { "-map", "0:v:0" });
            if (plan.CopyVideo)
            {
                a.AddRange(new[] { "-c:v", "copy" });
            }
            else
            {
                a.AddRange(VideoCodecArgs(plan.Encoder, s.Preset, plan.VideoKbps, pass, passLogPrefix ?? "ffmpeg2pass"));

                var filters = new List<string>();
                if (plan.FpsChanged)
                    filters.Add("fps=" + TimeFormat.Arg(plan.OutFps)); // first, so scaling only touches frames that are kept
                if (plan.Scaled)
                    filters.Add($"scale={plan.OutWidth}:{plan.OutHeight}:flags=lanczos");
                if (filters.Count > 0)
                    a.AddRange(new[] { "-vf", string.Join(",", filters) });

                // 8-bit 4:2:0 plays everywhere Discord embeds; 10-bit/HDR/4:4:4 sources otherwise won't.
                a.AddRange(new[] { "-pix_fmt", plan.Encoder.PixelFormat });
            }

            // --- Audio encode
            if (audioMap != null)
            {
                a.AddRange(new[] { "-map", audioMap }); // after the video map: video stays stream 0
                a.AddRange(new[] { "-c:a", "aac", "-b:a", $"{s.AudioBitrateKbps}k",
                                   "-ac", s.AudioChannels == 1 ? "1" : "2", "-ar", "48000" });
            }
            else
            {
                a.Add("-an");
            }

            // Drop subtitle and data streams (timecode, telemetry) — Discord ignores them and some break mp4 muxing.
            a.AddRange(new[] { "-sn", "-dn" });

            if (plan.CopyVideo)
                a.AddRange(new[] { "-avoid_negative_ts", "make_zero" }); // copied streams start at the keyframe before Start

            // User's extra options last, so they override ours.
            a.AddRange(SplitCommandLine(s.ExtraArgs));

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

        private static List<string> VideoCodecArgs(EncoderInfo e, string? preset, double? kbps, int pass, string passLog)
        {
            preset = !string.IsNullOrEmpty(preset) && e.Presets.Contains(preset) ? preset : e.DefaultPreset;
            var a = new List<string> { "-c:v", e.Id };

            // hvc1 tag: HEVC in mp4 is only recognised by browsers/Apple players with it.
            if (e.Codec == VideoCodec.Hevc)
                a.AddRange(new[] { "-tag:v", "hvc1" });

            switch (e.Family)
            {
                case EncoderFamily.X264:
                    a.AddRange(new[] { "-preset", preset, "-profile:v", "high" });
                    if (kbps is double xk)
                    {
                        a.AddRange(new[] { "-b:v", Kbps(xk) }); // two-pass ABR hits the average accurately on its own
                        if (pass is 1 or 2)
                            a.AddRange(new[] { "-pass", pass.ToString(CultureInfo.InvariantCulture), "-passlogfile", passLog });
                    }
                    else
                    {
                        a.AddRange(new[] { "-crf", "20" });
                    }
                    break;

                case EncoderFamily.X265:
                    a.AddRange(new[] { "-preset", preset });
                    string x265Params = "log-level=error";
                    if (kbps is double hk)
                    {
                        a.AddRange(new[] { "-b:v", Kbps(hk) });
                        if (pass is 1 or 2)
                            x265Params += $":pass={pass}:stats={passLog}.x265";
                    }
                    else
                    {
                        a.AddRange(new[] { "-crf", "24" });
                    }
                    a.AddRange(new[] { "-x265-params", x265Params });
                    break;

                case EncoderFamily.Nvenc:
                    a.AddRange(new[] { "-preset", preset, "-tune", "hq", "-spatial-aq", "1", "-rc-lookahead", "20" });
                    if (e.Codec == VideoCodec.H264)
                        a.AddRange(new[] { "-profile:v", "high" });
                    if (kbps is double nk)
                    {
                        // CBR: NVENC's VBR lands erratically (±20%), CBR within ~1% whenever the bitrate is
                        // reachable at all. When it isn't (very noisy footage at a low rate) it maxes out the
                        // quantizer and overshoots; EncodeJob then falls back to a CPU encoder.
                        a.AddRange(new[] { "-rc", "cbr", "-multipass", "fullres",
                                           "-b:v", Kbps(nk), "-maxrate", Kbps(nk), "-bufsize", Kbps(nk * 2) });
                    }
                    else
                    {
                        string cq = e.Codec switch { VideoCodec.H264 => "23", VideoCodec.Hevc => "26", _ => "30" };
                        a.AddRange(new[] { "-rc", "vbr", "-cq", cq, "-b:v", "0" });
                    }
                    break;

                case EncoderFamily.Amf:
                    a.AddRange(new[] { "-quality", preset });
                    if (e.Codec == VideoCodec.H264)
                        a.AddRange(new[] { "-profile:v", "high" });
                    if (kbps is double ak)
                    {
                        a.AddRange(new[] { "-rc", "cbr", "-filler_data", "0",
                                           "-b:v", Kbps(ak), "-maxrate", Kbps(ak), "-bufsize", Kbps(ak * 2) });
                    }
                    else
                    {
                        int qp = e.Codec == VideoCodec.H264 ? 22 : 24;
                        a.AddRange(new[] { "-rc", "cqp", "-qp_i", qp.ToString(CultureInfo.InvariantCulture),
                                           "-qp_p", (qp + 2).ToString(CultureInfo.InvariantCulture) });
                    }
                    break;

                case EncoderFamily.Qsv:
                    // Not testable without an Intel GPU; standard documented options only.
                    a.AddRange(new[] { "-preset", preset });
                    if (e.Codec == VideoCodec.H264)
                        a.AddRange(new[] { "-profile:v", "high" });
                    if (kbps is double qk)
                        a.AddRange(new[] { "-b:v", Kbps(qk), "-maxrate", Kbps(qk), "-bufsize", Kbps(qk * 2) });
                    else
                        a.AddRange(new[] { "-global_quality", "23" });
                    break;
            }

            return a;
        }

        /// <summary>
        /// Volume + mix graph for the given tracks, then <paramref name="postFilter"/> (e.g. normalization)
        /// on the mix; the output is labelled [aout]. Also used by the preview player.
        /// </summary>
        public static string BuildAudioFilter(List<AudioTrackSettings> tracks, string? postFilter = null)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < tracks.Count; i++)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"[0:a:{tracks[i].AudioIndex}]volume={tracks[i].Volume.ToString("0.###", CultureInfo.InvariantCulture)}[a{i}];");
            }

            string mixLabel = postFilter == null ? "[aout]" : "[mix]";
            if (tracks.Count == 1)
            {
                // Single track: its volume chain is the mix
                sb.Length--; // drop trailing ';'
                sb.Replace("[a0]", mixLabel);
            }
            else
            {
                for (int i = 0; i < tracks.Count; i++)
                    sb.Append($"[a{i}]");
                // normalize=0: the volumes set above are the volumes you get (normalize=1 silently divides by the input count).
                sb.Append(CultureInfo.InvariantCulture, $"amix=inputs={tracks.Count}:duration=longest:normalize=0{mixLabel}");
            }

            if (postFilter != null)
                sb.Append(";[mix]").Append(postFilter).Append("[aout]");
            return sb.ToString();
        }

        /// <summary>The loudnorm settings shared by the measuring pass and the encode.</summary>
        public static string LoudnormBase(EncodeSettings s) =>
            string.Create(CultureInfo.InvariantCulture, $"loudnorm=I={s.LoudnessTarget:0.#}:TP=-1.5:LRA=11");

        /// <summary>Filter applied to the finished mix, or null for none.</summary>
        public static string? AudioPostFilter(EncodeSettings s)
        {
            switch (s.Normalize)
            {
                case AudioNormalize.Loudness:
                    string ln = LoudnormBase(s);
                    if (s.Loudness is LoudnessMeasurement m)
                    {
                        // Second pass with the measured values: a single linear gain instead of riding the volume.
                        ln += $":measured_I={m.InputI}:measured_TP={m.InputTp}:measured_LRA={m.InputLra}" +
                              $":measured_thresh={m.InputThresh}:offset={m.TargetOffset}:linear=true";
                    }
                    // loudnorm resamples to 192 kHz internally; bring it back.
                    return ln + ",aresample=48000";

                case AudioNormalize.Dynamic:
                    return "dynaudnorm=f=150:g=15";

                default:
                    return null;
            }
        }

        /// <summary>Arguments for loudnorm's measuring pass over the clip's mix (audio only, no output file).</summary>
        public static List<string> BuildLoudnessMeasure(EncodeSettings s, MediaInfo info, EncodePlan plan)
        {
            var a = new List<string> { "-hide_banner", "-y", "-nostats", "-progress", "pipe:1" };
            if (plan.Start > 0)
                a.AddRange(new[] { "-ss", TimeFormat.Arg(plan.Start) });
            a.AddRange(new[] { "-i", s.InputPath, "-t", TimeFormat.Arg(plan.Duration), "-vn", "-sn", "-dn" });
            string measure = LoudnormBase(s) + ":print_format=json";
            a.AddRange(new[] { "-filter_complex", BuildAudioFilter(IncludedTracks(s, info), measure), "-map", "[aout]", "-f", "null", "-" });
            return a;
        }

        private static List<AudioTrackSettings> IncludedTracks(EncodeSettings s, MediaInfo info) =>
            s.AudioTracks.Where(t => t.Include && t.AudioIndex >= 0 && t.AudioIndex < info.Audio.Count).ToList();

        private static string Kbps(double kbps) => Math.Max(1, Math.Round(kbps)).ToString("0", CultureInfo.InvariantCulture) + "k";

        /// <summary>Renders an argument list as a copy-pasteable command line.</summary>
        public static string ToCommandLine(IEnumerable<string> args) =>
            string.Join(" ", args.Select(arg =>
                arg.Length == 0 || arg.Any(c => char.IsWhiteSpace(c) || c is '"' or ';' or '[' or '&' or '|' or '<' or '>')
                    ? "\"" + arg.Replace("\"", "\\\"") + "\""
                    : arg));

        /// <summary>
        /// Splits a command line into arguments: whitespace separates, double quotes group,
        /// and \" is a literal quote (the inverse of <see cref="ToCommandLine"/>).
        /// </summary>
        public static List<string> SplitCommandLine(string? text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            var current = new StringBuilder();
            bool inQuotes = false, hasToken = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    current.Append('"');
                    hasToken = true;
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = !inQuotes;
                    hasToken = true;
                }
                else if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (hasToken)
                    {
                        result.Add(current.ToString());
                        current.Clear();
                        hasToken = false;
                    }
                }
                else
                {
                    current.Append(c);
                    hasToken = true;
                }
            }
            if (hasToken)
                result.Add(current.ToString());
            return result;
        }
    }
}
