using System.Globalization;

namespace VideoEditor.Encoding
{
    /// <summary>
    /// Parses and formats timestamps. Accepts "ss", "mm:ss", "hh:mm:ss", each with optional
    /// fractional seconds ("1:02.5", "00:01:02.500"). A comma is accepted as decimal separator.
    /// </summary>
    public static class TimeFormat
    {
        public static bool TryParse(string? text, out double seconds)
        {
            seconds = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string[] parts = text.Trim().Replace(',', '.').Split(':');
            if (parts.Length > 3)
                return false;

            double total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                bool isLast = i == parts.Length - 1;
                string part = parts[i].Trim();
                if (part.Length == 0)
                    return false;

                if (isLast)
                {
                    if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double s))
                        return false;
                    total = total * 60 + s;
                }
                else
                {
                    if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int v))
                        return false;
                    total = total * 60 + v;
                }
            }

            seconds = total;
            return true;
        }

        /// <summary>Formats as mm:ss.fff, or h:mm:ss.fff for an hour or longer.</summary>
        public static string Format(double seconds)
        {
            if (seconds < 0) seconds = 0;
            var ts = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
            return ts.TotalHours >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}")
                : string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}");
        }

        /// <summary>Formats a number of seconds for an ffmpeg argument (invariant culture).</summary>
        public static string Arg(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
