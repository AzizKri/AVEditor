namespace VideoEditor.Encoding
{
    /// <summary>
    /// Finds ffmpeg.exe and ffprobe.exe. They ship as plain files next to the app (in an
    /// "ffmpeg" subfolder) instead of being embedded resources, so they aren't loaded into
    /// memory and copied to %TEMP% on every launch, and can be swapped for a newer build.
    /// </summary>
    public static class FfmpegLocator
    {
        public static string? FindFfmpeg() => Find("ffmpeg.exe");
        public static string? FindFfprobe() => Find("ffprobe.exe");

        private static string? Find(string exe)
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "ffmpeg", exe),
                Path.Combine(baseDir, exe),
            };

            foreach (string c in candidates)
                if (File.Exists(c))
                    return c;

            // Fall back to PATH
            string? pathVar = Environment.GetEnvironmentVariable("PATH");
            if (pathVar != null)
            {
                foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string c = Path.Combine(dir.Trim(), exe);
                        if (File.Exists(c))
                            return c;
                    }
                    catch (ArgumentException) { }
                }
            }

            return null;
        }
    }
}
