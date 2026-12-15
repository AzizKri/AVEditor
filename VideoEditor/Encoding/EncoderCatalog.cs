using System.Diagnostics;

namespace VideoEditor.Encoding
{
    public enum VideoCodec { H264, Hevc, Av1 }

    /// <summary>Encoders that share option names and rate-control behaviour.</summary>
    public enum EncoderFamily { X264, X265, Nvenc, Amf, Qsv }

    public sealed class EncoderInfo
    {
        public required string Id { get; init; }           // ffmpeg encoder name
        public required VideoCodec Codec { get; init; }
        public required EncoderFamily Family { get; init; }
        public required string Name { get; init; }
        public required IReadOnlyList<string> Presets { get; init; }
        public required string DefaultPreset { get; init; }

        public bool IsHardware => Family is EncoderFamily.Nvenc or EncoderFamily.Amf or EncoderFamily.Qsv;

        /// <summary>CPU encoders hit a size target precisely with two passes.</summary>
        public bool TwoPassForSize => Family is EncoderFamily.X264 or EncoderFamily.X265;

        /// <summary>Plays in Discord's embed on every client (desktop, browser, phones).</summary>
        public bool EmbedsEverywhere => Codec == VideoCodec.H264;

        /// <summary>QSV only takes NV12; everything else gets plain 8-bit 4:2:0.</summary>
        public string PixelFormat => Family == EncoderFamily.Qsv ? "nv12" : "yuv420p";

        /// <summary>
        /// Rough bits-per-pixel below which this codec visibly falls apart on game/screen footage.
        /// Used by Auto resolution and the low-bitrate warning.
        /// </summary>
        public double MinBitsPerPixel => Codec switch
        {
            VideoCodec.H264 => 0.04,
            VideoCodec.Hevc => 0.028,
            _ => 0.022,
        };

        public override string ToString() => Name;
    }

    /// <summary>All encoders the app knows how to drive, and which of them work on this PC.</summary>
    public static class EncoderCatalog
    {
        private static readonly string[] X26xPresets = { "ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow" };
        private static readonly string[] NvencPresets = { "p1", "p2", "p3", "p4", "p5", "p6", "p7" };
        private static readonly string[] AmfPresets = { "speed", "balanced", "quality" };
        private static readonly string[] QsvPresets = { "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow" };

        private const string MayNotEmbed = " (may not embed everywhere)";

        public static readonly IReadOnlyList<EncoderInfo> All = new List<EncoderInfo>
        {
            new() { Id = "libx264",    Codec = VideoCodec.H264, Family = EncoderFamily.X264,  Name = "H.264 · CPU (x264)",  Presets = X26xPresets,  DefaultPreset = "medium" },
            new() { Id = "h264_nvenc", Codec = VideoCodec.H264, Family = EncoderFamily.Nvenc, Name = "H.264 · NVIDIA",      Presets = NvencPresets, DefaultPreset = "p5" },
            new() { Id = "h264_amf",   Codec = VideoCodec.H264, Family = EncoderFamily.Amf,   Name = "H.264 · AMD",         Presets = AmfPresets,   DefaultPreset = "quality" },
            new() { Id = "h264_qsv",   Codec = VideoCodec.H264, Family = EncoderFamily.Qsv,   Name = "H.264 · Intel",       Presets = QsvPresets,   DefaultPreset = "medium" },
            new() { Id = "libx265",    Codec = VideoCodec.Hevc, Family = EncoderFamily.X265,  Name = "HEVC · CPU (x265)" + MayNotEmbed, Presets = X26xPresets,  DefaultPreset = "medium" },
            new() { Id = "hevc_nvenc", Codec = VideoCodec.Hevc, Family = EncoderFamily.Nvenc, Name = "HEVC · NVIDIA" + MayNotEmbed,     Presets = NvencPresets, DefaultPreset = "p5" },
            new() { Id = "hevc_amf",   Codec = VideoCodec.Hevc, Family = EncoderFamily.Amf,   Name = "HEVC · AMD" + MayNotEmbed,        Presets = AmfPresets,   DefaultPreset = "quality" },
            new() { Id = "hevc_qsv",   Codec = VideoCodec.Hevc, Family = EncoderFamily.Qsv,   Name = "HEVC · Intel" + MayNotEmbed,      Presets = QsvPresets,   DefaultPreset = "medium" },
            new() { Id = "av1_nvenc",  Codec = VideoCodec.Av1,  Family = EncoderFamily.Nvenc, Name = "AV1 · NVIDIA" + MayNotEmbed,      Presets = NvencPresets, DefaultPreset = "p5" },
        };

        public static EncoderInfo Get(string id) =>
            All.FirstOrDefault(e => e.Id == id) ?? throw new ArgumentException($"Unknown encoder '{id}'.", nameof(id));

        public static EncoderInfo Default => Get("libx264");

        /// <summary>Preferred default among the usable ones: a GPU H.264 encoder if there is one (fast), else x264.</summary>
        public static EncoderInfo PickDefault(IReadOnlyList<EncoderInfo> usable) =>
            new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" }
                .Select(id => usable.FirstOrDefault(e => e.Id == id))
                .FirstOrDefault(e => e != null) ?? Default;

        /// <summary>
        /// When a GPU encoder can't get down to the bitrate (it runs out of quantizer range on noisy
        /// footage), the CPU encoder of the same codec can; AV1 has no practical CPU encoder here, so H.264.
        /// </summary>
        public static EncoderInfo SoftwareFallback(EncoderInfo e, IReadOnlyList<EncoderInfo>? usable = null)
        {
            if (e.Codec == VideoCodec.Hevc && (usable == null || usable.Any(u => u.Id == "libx265")))
                return Get("libx265");
            return Get("libx264");
        }

        /// <summary>
        /// Encoders that work here. Being listed in "ffmpeg -encoders" only means it was compiled in,
        /// so each GPU encoder also encodes a fraction of a second of black frames.
        /// </summary>
        public static async Task<IReadOnlyList<EncoderInfo>> DetectUsableAsync(string ffmpegPath)
        {
            string compiledIn = await RunAsync(ffmpegPath, new[] { "-hide_banner", "-encoders" }, TimeSpan.FromSeconds(10)) ?? "";
            bool IsCompiled(string id) => compiledIn.Contains(" " + id + " ", StringComparison.Ordinal);

            var tests = All.Select(async e =>
            {
                if (!IsCompiled(e.Id)) return null;
                if (!e.IsHardware) return e;

                string[] args =
                {
                    "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=256x256:r=30:d=0.2",
                    "-pix_fmt", e.PixelFormat, "-c:v", e.Id, "-f", "null", "-",
                };
                return await RunAsync(ffmpegPath, args, TimeSpan.FromSeconds(15)) != null ? e : null;
            });

            EncoderInfo?[] results = await Task.WhenAll(tests);
            var usable = results.Where(e => e != null).Select(e => e!).ToList();
            if (!usable.Any(e => e.Id == "libx264"))
                usable.Insert(0, Default); // always offer it; every build we ship has it
            return usable;
        }

        /// <summary>Runs ffmpeg; returns stdout on exit code 0, null on failure or timeout.</summary>
        private static async Task<string?> RunAsync(string ffmpegPath, IEnumerable<string> args, TimeSpan timeout)
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);

            try
            {
                using var p = Process.Start(psi);
                if (p == null) return null;
                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                using var cts = new CancellationTokenSource(timeout);
                try
                {
                    await p.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch (InvalidOperationException) { }
                    return null;
                }
                return p.ExitCode == 0 ? await stdout : null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }
}
