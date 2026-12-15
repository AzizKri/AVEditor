using System.Diagnostics;
using System.Globalization;

namespace VideoEditor.Encoding
{
    public sealed record FfmpegResult(int ExitCode, IReadOnlyList<string> LastErrorLines);

    /// <summary>Runs ffmpeg without blocking the UI, reports progress, and can be cancelled.</summary>
    public static class FfmpegRunner
    {
        /// <param name="durationSec">Length of the output, used to turn out_time into a 0..1 fraction.</param>
        /// <param name="progress">Receives 0..1 as encoding advances.</param>
        /// <param name="log">Receives ffmpeg's stderr lines (called from a background thread).</param>
        public static async Task<FfmpegResult> RunAsync(
            string ffmpegPath,
            IReadOnlyList<string> args,
            double durationSec,
            IProgress<double>? progress,
            Action<string>? log,
            CancellationToken ct,
            string? workingDirectory = null)
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true, // so ffmpeg never waits on a console prompt
                CreateNoWindow = true,
            };
            if (workingDirectory != null)
                psi.WorkingDirectory = workingDirectory;
            foreach (string a in args)
                psi.ArgumentList.Add(a);

            using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var lastErrors = new Queue<string>();

            p.OutputDataReceived += (_, e) =>
            {
                // -progress pipe:1 writes key=value lines; out_time_us is microseconds (out_time_ms is too, historically)
                if (e.Data == null || progress == null || durationSec <= 0) return;
                if (e.Data.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(e.Data.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) &&
                    us >= 0)
                {
                    progress.Report(Math.Clamp(us / 1_000_000.0 / durationSec, 0, 1));
                }
                else if (e.Data == "progress=end")
                {
                    progress.Report(1);
                }
            };
            p.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (lastErrors)
                {
                    lastErrors.Enqueue(e.Data);
                    if (lastErrors.Count > 15) lastErrors.Dequeue();
                }
                log?.Invoke(e.Data);
            };

            p.Start();
            p.StandardInput.Close();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await p.WaitForExitAsync(CancellationToken.None);
                throw;
            }

            // WaitForExitAsync returns once the process exits; make sure the async readers drained.
            p.WaitForExit();

            lock (lastErrors)
                return new FfmpegResult(p.ExitCode, lastErrors.ToList());
        }
    }
}
