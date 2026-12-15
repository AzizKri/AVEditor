using System.Diagnostics;

namespace VideoEditor.Encoding
{
    /// <summary>
    /// Checks which encoders actually work on this machine. Being listed in "ffmpeg -encoders"
    /// only means the encoder was compiled in, not that there's a GPU that can run it, so each
    /// candidate encodes a fraction of a second of black frames.
    /// </summary>
    public static class EncoderProbe
    {
        public static async Task<bool> IsUsableAsync(string ffmpegPath, VideoEncoder encoder)
        {
            if (encoder == VideoEncoder.Libx264)
                return true; // software, always present in the builds we ship

            string name = encoder switch
            {
                VideoEncoder.H264Nvenc => "h264_nvenc",
                _ => throw new ArgumentOutOfRangeException(nameof(encoder)),
            };

            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            foreach (string a in new[] { "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=256x256:r=30:d=0.2",
                                         "-c:v", name, "-f", "null", "-" })
                psi.ArgumentList.Add(a);

            try
            {
                using var p = Process.Start(psi);
                if (p == null) return false;
                _ = p.StandardError.ReadToEndAsync();
                _ = p.StandardOutput.ReadToEndAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    await p.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch (InvalidOperationException) { }
                    return false;
                }
                return p.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        /// <summary>The best encoder that works here: NVENC if usable, otherwise libx264.</summary>
        public static async Task<VideoEncoder> PickDefaultAsync(string ffmpegPath) =>
            await IsUsableAsync(ffmpegPath, VideoEncoder.H264Nvenc) ? VideoEncoder.H264Nvenc : VideoEncoder.Libx264;
    }
}
