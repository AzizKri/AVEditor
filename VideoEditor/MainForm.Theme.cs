using Microsoft.Win32;

namespace VideoEditor
{
    public enum AppTheme { System, Light, Dark }

    /// <summary>Theme buttons under the Audio panel: match Windows, light or dark. The choice is saved.</summary>
    public partial class MainForm
    {
        private Label lblTheme = null!;
        private CheckBox btnThemeSystem = null!;
        private CheckBox btnThemeLight = null!;
        private CheckBox btnThemeDark = null!;
        private bool updatingThemeButtons;
        private bool themeReopenPending;
        private readonly ReopenState? reopenState;

        /// <summary>What to bring back after the window reopens for a theme change.</summary>
        public sealed record ReopenState(string? InputPath, string? OutputPath, string Start, string End, bool Mute, double Position);

        /// <summary>Set when the window closed to reopen in a new theme; Program shows a new window with it.</summary>
        public ReopenState? ReopenRequest { get; private set; }

        /// <summary>Whether the theme is dark right now (for "match Windows": Windows' app colour setting).</summary>
        private static bool IsDark(AppTheme theme) => theme switch
        {
            AppTheme.Dark => true,
            AppTheme.Light => false,
            _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                     "AppsUseLightTheme", 1) is int light && light == 0,
        };

        private bool shownDark;

        /// <summary>Windows 11's icon font, or Windows 10's (same code points for these icons).</summary>
        private static readonly string IconFont = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons")
            ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

        private void InitializeThemeButtons()
        {
            lblTheme = new Label { Text = "Theme", AutoSize = true };
            btnThemeSystem = MakeThemeButton("\u25D0", "Match Windows (light or dark, as set in Windows' colour settings)", AppTheme.System);
            btnThemeSystem.Font = new Font("Segoe UI Symbol", 11F); // ◐ (circle, left half filled); the icon font's version has sun rays
            btnThemeLight = MakeThemeButton("\uE706", "Light", AppTheme.Light);  // sun
            btnThemeDark = MakeThemeButton("\uE708", "Dark", AppTheme.Dark);     // moon
            Controls.AddRange(new Control[] { lblTheme, btnThemeSystem, btnThemeLight, btnThemeDark });

            // "Match Windows" follows Windows when its light/dark setting changes while the app is open.
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            FormClosed += (_, _) => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }

        private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.General || appSettings.Theme != AppTheme.System) return;
            BeginInvokeSafe(() =>
            {
                if (IsDark(AppTheme.System) == shownDark) return;
                if (encodeCts != null) themeReopenPending = true; // don't interrupt an encode; reopen after it
                else ReopenForTheme();
            });
        }

        private CheckBox MakeThemeButton(string glyph, string tip, AppTheme theme)
        {
            var b = new CheckBox
            {
                Text = glyph, Appearance = Appearance.Button, Size = new Size(30, 26), TabStop = false,
                TextAlign = ContentAlignment.MiddleCenter, Font = new Font(IconFont, 10F),
            };
            toolTip.SetToolTip(b, tip);
            b.CheckedChanged += (_, _) =>
            {
                if (updatingThemeButtons) return;
                if (!b.Checked) { b.Checked = true; return; } // it's a choice of one: clicking the active one keeps it
                SetTheme(theme);
            };
            return b;
        }

        private void UpdateThemeButtons(AppTheme theme)
        {
            updatingThemeButtons = true;
            btnThemeSystem.Checked = theme == AppTheme.System;
            btnThemeLight.Checked = theme == AppTheme.Light;
            btnThemeDark.Checked = theme == AppTheme.Dark;
            updatingThemeButtons = false;
        }

        /// <summary>Applies a theme app-wide. Call before the first window is created, or at runtime from the buttons.</summary>
        public static void ApplyTheme(AppTheme theme) =>
            Application.SetColorMode(theme switch
            {
                AppTheme.Light => SystemColorMode.Classic,
                AppTheme.Dark => SystemColorMode.Dark,
                _ => SystemColorMode.System,
            });

        private void SetTheme(AppTheme theme)
        {
            UpdateThemeButtons(theme);
            appSettings.Theme = theme;
            SaveAppSettings();
            if (IsDark(theme) != shownDark)
                ReopenForTheme();
        }

        /// <summary>Closes the window so Program reopens it in the saved theme, with the same video and trim.</summary>
        private void ReopenForTheme()
        {
            themeReopenPending = false;
            if (encodeCts != null || IsDisposed) return;
            player?.Pause();
            RememberAudioMix();
            ReopenRequest = new ReopenState(inputPathString, outputPathString, startFrom.Text, endAt.Text, mute.Checked,
                player?.Position ?? 0);
            Close();
        }

        private async Task RestoreReopenStateAsync(ReopenState r)
        {
            if (r.InputPath == null || !File.Exists(r.InputPath)) return;
            await LoadInputAsync(r.InputPath);
            if (inputPathString != r.InputPath) return;

            startFrom.Text = r.Start;
            endAt.Text = r.End;
            mute.Checked = r.Mute;
            if (r.OutputPath != null)
            {
                outputPathString = r.OutputPath;
                outputPath.Text = Path.GetFileName(r.OutputPath);
            }
            SeekTo(r.Position, keepPlaying: false);
        }
    }
}
