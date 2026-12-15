using System.Globalization;
using System.Text.Json;

namespace VideoEditor.Encoding
{
    public sealed record EncodeResult(long OutputBytes, int Attempts, double? FinalVideoKbps, bool HitTarget);

    /// <summary>
    /// Runs a whole encode: one or two passes, then checks the output against the size target
    /// and re-encodes with a lower bitrate if it came out too big.
    /// </summary>
    public sealed class EncodeJob
    {
        private const int MaxAttempts = 3;

        private readonly string ffmpegPath;
        private readonly Action<string> log;

        public EncodeJob(string ffmpegPath, Action<string> log)
        {
            this.ffmpegPath = ffmpegPath;
            this.log = log;
        }

        public async Task<EncodeResult> RunAsync(EncodeSettings s, MediaInfo info, IProgress<double>? progress, CancellationToken ct)
        {
            if (string.Equals(Path.GetFullPath(s.InputPath), Path.GetFullPath(s.OutputPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The output file can't be the same as the input file.");

            EncodePlan plan = FfmpegCommandBuilder.CreatePlan(s, info);

            log(Describe(plan));
            if (plan.CopyVideo)
                log("Copying the video stream (no re-encode).");
            else if (plan.VideoKbps is double vk)
                log(string.Create(CultureInfo.InvariantCulture,
                    $"Target: {s.TargetSizeMB} MB → video {vk:0} kbps + audio {(plan.HasAudio ? s.AudioBitrateKbps : 0)} kbps{(plan.TwoPass ? ", two-pass" : "")}"));
            else
                log("No size target: encoding for quality.");

            string workDir = Path.GetTempPath();
            string passLog = "videoeditor2pass_" + Guid.NewGuid().ToString("N");

            try
            {
                // Loudness: measure the clip's mix once (audio only, fast), then every encode attempt
                // applies one linear gain to hit the target instead of riding the volume.
                int pre = 0;
                if (s.Normalize == AudioNormalize.Loudness && plan.HasAudio && s.Loudness == null)
                {
                    pre = 1;
                    int stepsGuess = 1 + (plan.TwoPass ? 2 : 1);
                    s.Loudness = await MeasureLoudnessAsync(s, info, plan, progress, stepsGuess, workDir, ct);
                    if (s.Loudness == null)
                        s.Normalize = AudioNormalize.Off;
                }

                int passes = plan.TwoPass ? 2 : 1;
                bool firstPassDone = false;
                double? firstKbps = plan.VideoKbps;
                long? previousSize = null;

                for (int attempt = 1; ; attempt++)
                {
                    // Pass 1 stats describe the source's complexity, not the bitrate, so retries reuse them.
                    if (plan.TwoPass && !firstPassDone)
                    {
                        await RunPassAsync(s, info, plan, 1, passLog, workDir, progress, pre, pre + passes, ct);
                        firstPassDone = true;
                    }

                    int pass = plan.TwoPass ? 2 : 0;
                    int progressOffset = plan.TwoPass ? 1 : 0;
                    await RunPassAsync(s, info, plan, pass, passLog, workDir, progress, pre + progressOffset, pre + passes, ct);

                    long size = new FileInfo(s.OutputPath).Length;
                    log(string.Create(CultureInfo.InvariantCulture, $"Output: {size / FfmpegCommandBuilder.BytesPerMB:0.00} MB ({size:N0} bytes)"));

                    if (plan.TargetBytes is not long target || size <= target)
                        return new EncodeResult(size, attempt, plan.VideoKbps, true);

                    if (plan.CopyVideo)
                    {
                        log("Over the target: a copied stream can't be made smaller. Turn off \"Copy video\" to re-encode.");
                        return new EncodeResult(size, attempt, null, false);
                    }

                    if (attempt >= MaxAttempts)
                    {
                        log("Still over the target after retries.");
                        return new EncodeResult(size, attempt, plan.VideoKbps, false);
                    }

                    double overshoot = (double)size / target;
                    double plannedKbps = plan.VideoKbps!.Value;

                    // Way over with a GPU encoder means it can't get that low at this resolution (it runs out of
                    // quantizer range on noisy/high-motion footage). So does a retry that barely shrank the file:
                    // the encoder is ignoring the lower bitrate. A CPU encoder in two passes reliably gets there.
                    bool stalled = previousSize is long prev && size > prev * 0.97;
                    previousSize = size;
                    if (plan.Encoder.IsHardware && (overshoot > 1.25 || stalled))
                    {
                        var fallback = EncoderCatalog.SoftwareFallback(plan.Encoder);
                        string why = stalled
                            ? $"{plan.Encoder.Id} can't go lower at this resolution"
                            : string.Create(CultureInfo.InvariantCulture, $"{plan.Encoder.Id} came out {overshoot:0.0}x the target");
                        log($"{why}; switching to {fallback.Id} two-pass (slower, but exact).");
                        plan.Encoder = fallback;
                        plan.VideoKbps = firstKbps; // the GPU retries' lower bitrates don't apply to a two-pass CPU encode
                        previousSize = null;
                        plan.TwoPass = true;
                        passes = 2;
                        firstPassDone = false;
                        continue;
                    }

                    // Scale the video share of the file down by the overshoot, plus a little extra.
                    double audioBytes = plan.HasAudio ? s.AudioBitrateKbps * 1000.0 / 8 * plan.Duration : 0;
                    double videoBytes = Math.Max(1, size - audioBytes);
                    double wantedVideoBytes = target * (1 - s.SizeSafetyMargin) - audioBytes;
                    double newKbps = plannedKbps * Math.Min(0.95, wantedVideoBytes / videoBytes);
                    if (newKbps < FfmpegCommandBuilder.MinVideoKbps)
                    {
                        log("Can't lower the bitrate any further.");
                        return new EncodeResult(size, attempt, plan.VideoKbps, false);
                    }

                    log(string.Create(CultureInfo.InvariantCulture,
                        $"Over the {s.TargetSizeMB} MB target by {(overshoot - 1) * 100:0.#}%, re-encoding at {newKbps:0} kbps (attempt {attempt + 1})..."));
                    plan.VideoKbps = newKbps;
                }
            }
            finally
            {
                foreach (string f in Directory.EnumerateFiles(workDir, passLog + "*"))
                {
                    try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        private async Task<LoudnessMeasurement?> MeasureLoudnessAsync(EncodeSettings s, MediaInfo info, EncodePlan plan,
            IProgress<double>? progress, int stepCount, string workDir, CancellationToken ct)
        {
            List<string> args = FfmpegCommandBuilder.BuildLoudnessMeasure(s, info, plan);
            log("");
            log("Measuring loudness: ffmpeg " + FfmpegCommandBuilder.ToCommandLine(args));

            var stderr = new List<string>();
            IProgress<double>? p = progress == null ? null : new SyncProgress(f => progress.Report(f / stepCount));
            FfmpegResult result = await FfmpegRunner.RunAsync(ffmpegPath, args, plan.Duration, p,
                line => { lock (stderr) stderr.Add(line); }, ct, workDir);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Loudness measurement failed (exit code {result.ExitCode}):\r\n" + string.Join("\r\n", result.LastErrorLines));

            string text;
            lock (stderr) text = string.Join("\n", stderr);
            int open = text.LastIndexOf('{'), close = text.LastIndexOf('}');
            if (open < 0 || close < open)
            {
                log("Couldn't read the loudness measurement; skipping normalization.");
                return null;
            }

            using var doc = JsonDocument.Parse(text[open..(close + 1)]);
            string Get(string name) => doc.RootElement.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
            var m = new LoudnessMeasurement(Get("input_i"), Get("input_tp"), Get("input_lra"), Get("input_thresh"), Get("target_offset"));

            if (!double.TryParse(m.InputI, NumberStyles.Float, CultureInfo.InvariantCulture, out double inputI) || double.IsInfinity(inputI))
            {
                log("The audio is silent; skipping normalization.");
                return null;
            }

            log(string.Create(CultureInfo.InvariantCulture, $"Loudness: {inputI:0.0} LUFS → {s.LoudnessTarget:0.#} LUFS"));
            return m;
        }

        public static string Describe(EncodePlan plan)
        {
            string video = plan.CopyVideo
                ? $"copy, {plan.OutWidth}x{plan.OutHeight}"
                : string.Create(CultureInfo.InvariantCulture,
                    $"{plan.Encoder.Id} → {plan.OutWidth}x{plan.OutHeight} @ {plan.OutFps:0.##} fps{(plan.ResolutionNote != null ? " (" + plan.ResolutionNote + ")" : "")}");
            return string.Create(CultureInfo.InvariantCulture, $"Video: {video}, clip: {plan.Duration:0.###} s");
        }

        /// <summary>
        /// Runs hand-edited ffmpeg command lines (one per line, "ffmpeg" prefix optional, lines starting with # skipped),
        /// in the temp folder so two-pass log files land there. No size check or retries.
        /// </summary>
        public async Task RunCommandLinesAsync(IEnumerable<string> lines, double durationSec, IProgress<double>? progress, CancellationToken ct)
        {
            var commands = lines
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(FfmpegCommandBuilder.SplitCommandLine)
                .Select(args => args.Count > 0 && Path.GetFileNameWithoutExtension(args[0]).Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) ? args.Skip(1).ToList() : args)
                .Where(args => args.Count > 0)
                .ToList();

            for (int i = 0; i < commands.Count; i++)
            {
                int index = i;
                log("");
                log($"Command {i + 1}/{commands.Count}: ffmpeg " + FfmpegCommandBuilder.ToCommandLine(commands[i]));
                IProgress<double>? p = progress == null ? null : new SyncProgress(f => progress.Report((index + f) / commands.Count));
                FfmpegResult result = await FfmpegRunner.RunAsync(ffmpegPath, commands[i], durationSec, p, null, ct, Path.GetTempPath());
                if (result.ExitCode != 0)
                    throw new InvalidOperationException($"ffmpeg failed (exit code {result.ExitCode}):\r\n" + string.Join("\r\n", result.LastErrorLines));
            }
        }

        private async Task RunPassAsync(EncodeSettings s, MediaInfo info, EncodePlan plan, int pass, string passLog, string workDir,
            IProgress<double>? progress, int passOffset, int passCount, CancellationToken ct)
        {
            List<string> args = FfmpegCommandBuilder.Build(s, info, plan, pass, passLog);
            log("");
            log((pass == 1 ? "Pass 1 (analysis):" : pass == 2 ? "Pass 2:" : "Encoding:") + " ffmpeg " + FfmpegCommandBuilder.ToCommandLine(args));

            // Forward synchronously; the caller's Progress<T> already marshals to the UI thread.
            IProgress<double>? p = progress == null ? null : new SyncProgress(f => progress.Report((passOffset + f) / passCount));

            FfmpegResult result = await FfmpegRunner.RunAsync(ffmpegPath, args, plan.Duration, p, null, ct, workDir);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"ffmpeg failed (exit code {result.ExitCode}):\r\n" + string.Join("\r\n", result.LastErrorLines));
            }
        }

        private sealed class SyncProgress : IProgress<double>
        {
            private readonly Action<double> report;
            public SyncProgress(Action<double> report) => this.report = report;
            public void Report(double value) => report(value);
        }
    }
}
