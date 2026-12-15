using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace VideoEditor.Encoding
{
    public sealed record VideoStreamInfo(int Index, string Codec, int Width, int Height, double Fps, string? PixelFormat, long? BitRate);

    /// <param name="Index">Absolute stream index in the file.</param>
    /// <param name="AudioIndex">Index among audio streams (the N in "0:a:N").</param>
    public sealed record AudioStreamInfo(int Index, int AudioIndex, string Codec, int Channels, string? Language, string? Title, long? BitRate)
    {
        public string DisplayName
        {
            get
            {
                var parts = new List<string> { $"Track {AudioIndex + 1}" };
                if (!string.IsNullOrEmpty(Title)) parts.Add(Title!);
                if (!string.IsNullOrEmpty(Language) && Language != "und") parts.Add(Language!);
                parts.Add($"{Codec}, {Channels}ch");
                return string.Join(" · ", parts);
            }
        }
    }

    public sealed record MediaInfo(double Duration, long? BitRate, VideoStreamInfo? Video, IReadOnlyList<AudioStreamInfo> Audio);

    /// <summary>Reads everything needed about an input file with a single ffprobe call.</summary>
    public static class MediaProbe
    {
        public static async Task<MediaInfo> ProbeAsync(string ffprobePath, string inputPath, CancellationToken ct = default)
        {
            var psi = new ProcessStartInfo(ffprobePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", inputPath })
                psi.ArgumentList.Add(a);

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffprobe.");
            Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            string json = await stdout;

            if (p.ExitCode != 0)
                throw new InvalidOperationException("ffprobe failed: " + (await stderr).Trim());

            return Parse(json);
        }

        public static MediaInfo Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            double duration = 0;
            long? formatBitrate = null;
            if (root.TryGetProperty("format", out var format))
            {
                duration = GetDouble(format, "duration") ?? 0;
                formatBitrate = GetLong(format, "bit_rate");
            }

            VideoStreamInfo? video = null;
            var audio = new List<AudioStreamInfo>();

            if (root.TryGetProperty("streams", out var streams))
            {
                foreach (var s in streams.EnumerateArray())
                {
                    string type = GetString(s, "codec_type") ?? "";
                    int index = s.TryGetProperty("index", out var idx) ? idx.GetInt32() : -1;
                    string codec = GetString(s, "codec_name") ?? "unknown";

                    if (type == "video" && video == null && !IsAttachedPicture(s))
                    {
                        double fps = ParseRate(GetString(s, "avg_frame_rate")) ?? ParseRate(GetString(s, "r_frame_rate")) ?? 0;
                        video = new VideoStreamInfo(
                            index, codec,
                            s.TryGetProperty("width", out var w) ? w.GetInt32() : 0,
                            s.TryGetProperty("height", out var h) ? h.GetInt32() : 0,
                            fps,
                            GetString(s, "pix_fmt"),
                            GetLong(s, "bit_rate"));

                        // Some containers only report duration on the stream
                        if (duration <= 0)
                            duration = GetDouble(s, "duration") ?? 0;
                    }
                    else if (type == "audio")
                    {
                        string? lang = null, title = null;
                        if (s.TryGetProperty("tags", out var tags))
                        {
                            lang = GetString(tags, "language");
                            title = GetString(tags, "title") ?? GetString(tags, "handler_name");
                            // mp4 default handler names are noise
                            if (title is "SoundHandler" or "Core Media Audio")
                                title = null;
                        }

                        audio.Add(new AudioStreamInfo(
                            index, audio.Count, codec,
                            s.TryGetProperty("channels", out var ch) ? ch.GetInt32() : 2,
                            lang, title, GetLong(s, "bit_rate")));
                    }
                }
            }

            return new MediaInfo(duration, formatBitrate, video, audio);
        }

        private static bool IsAttachedPicture(JsonElement s) =>
            s.TryGetProperty("disposition", out var d) &&
            d.TryGetProperty("attached_pic", out var ap) &&
            ap.ValueKind == JsonValueKind.Number && ap.GetInt32() == 1;

        private static string? GetString(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static double? GetDouble(JsonElement e, string name) =>
            double.TryParse(GetString(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

        private static long? GetLong(JsonElement e, string name) =>
            long.TryParse(GetString(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l) ? l : null;

        private static double? ParseRate(string? rate)
        {
            if (string.IsNullOrEmpty(rate)) return null;
            string[] p = rate.Split('/');
            if (p.Length == 2 &&
                double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                den > 0 && num > 0)
                return num / den;
            return null;
        }
    }
}
