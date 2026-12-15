using System.Diagnostics;
using VideoEditor.Encoding;

namespace VideoEditor.Playback
{
    /// <summary>Grabs evenly spaced thumbnails for the timeline strip.</summary>
    public static class ThumbnailGenerator
    {
        /// <summary>
        /// Returns <paramref name="count"/> images (null where a grab failed). Uses keyframes only
        /// (fast, no exact seeking needed for a filmstrip) and a few ffmpeg processes in parallel.
        /// </summary>
        public static async Task<Image?[]> GenerateAsync(string ffmpegPath, string input, double duration, int count, int height, CancellationToken ct)
        {
            var result = new Image?[count];
            using var limiter = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

            var tasks = Enumerable.Range(0, count).Select(async i =>
            {
                await limiter.WaitAsync(ct);
                try
                {
                    double t = (i + 0.5) * duration / count;
                    result[i] = await GrabAsync(ffmpegPath, input, t, height, ct);
                }
                finally
                {
                    limiter.Release();
                }
            });

            await Task.WhenAll(tasks);
            return result;
        }

        private static async Task<Image?> GrabAsync(string ffmpegPath, string input, double t, int height, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string a in new[] { "-hide_banner", "-v", "error", "-nostdin",
                                         "-skip_frame", "nokey", "-noaccurate_seek", "-ss", TimeFormat.Arg(t), "-i", input,
                                         "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn",
                                         "-vf", $"scale=-2:{height}", "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "5", "-" })
                psi.ArgumentList.Add(a);

            Process? p = null;
            try
            {
                p = Process.Start(psi);
                if (p == null) return null;
                _ = p.StandardError.ReadToEndAsync(ct);
                using var ms = new MemoryStream();
                await p.StandardOutput.BaseStream.CopyToAsync(ms, ct);
                await p.WaitForExitAsync(ct);
                if (ms.Length == 0) return null;
                ms.Position = 0;
                using var img = Image.FromStream(ms);
                return new Bitmap(img);
            }
            catch (OperationCanceledException)
            {
                try { if (p != null && !p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
                throw;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException or IOException)
            {
                return null;
            }
            finally
            {
                p?.Dispose();
            }
        }
    }
}
