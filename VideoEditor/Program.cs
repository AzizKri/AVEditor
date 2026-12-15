namespace VideoEditor
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            // Controls take their light/dark look when they're created, so a theme change reopens the window
            // (with the same video and trim) instead of trying to restyle it in place.
            MainForm.ReopenState? reopen = null;
            do
            {
                // Light, dark, or follow Windows' app colour setting: the saved choice from the theme buttons.
                MainForm.ApplyTheme(AppSettings.Load().Theme);
                var form = new MainForm(reopen);
                Application.Run(form);
                reopen = form.ReopenRequest;
            } while (reopen != null);
        }
    }
}