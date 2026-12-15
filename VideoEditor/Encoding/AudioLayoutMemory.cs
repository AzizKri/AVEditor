using System.Text.Json;

namespace VideoEditor.Encoding
{
    /// <summary>
    /// Remembers the track mix (which tracks, at what volume) per track layout, so recordings from the
    /// same setup (e.g. game + mic + Discord from the same OBS profile) get the same mix automatically.
    /// A layout is identified by the number of tracks and each track's channel count and title.
    /// Stored as JSON in %APPDATA%\VideoEditor\audio-layouts.json.
    /// </summary>
    public static class AudioLayoutMemory
    {
        public sealed record TrackMix(bool Include, double Volume);

        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VideoEditor", "audio-layouts.json");

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static string Signature(MediaInfo info) =>
            info.Audio.Count + ":" + string.Join("|", info.Audio.Select(a => $"{a.Channels}ch {a.Title ?? ""}".Trim()));

        public static List<TrackMix>? Load(MediaInfo info)
        {
            var all = ReadAll();
            return all.TryGetValue(Signature(info), out var mix) && mix.Count == info.Audio.Count ? mix : null;
        }

        public static void Save(MediaInfo info, IEnumerable<AudioTrackSettings> tracks)
        {
            if (info.Audio.Count == 0) return;
            try
            {
                var all = ReadAll();
                all[Signature(info)] = tracks.OrderBy(t => t.AudioIndex).Select(t => new TrackMix(t.Include, t.Volume)).ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(all, JsonOptions));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Remembering the mix is a convenience; never fail an encode over it.
            }
        }

        private static Dictionary<string, List<TrackMix>> ReadAll()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<Dictionary<string, List<TrackMix>>>(File.ReadAllText(FilePath)) ?? new();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            return new();
        }
    }
}
