namespace VideoEditor
{
    /// <summary>Shows ffmpeg command lines; OK means "run the (possibly edited) text".</summary>
    public sealed class CommandDialog : Form
    {
        private readonly TextBox text;

        public string CommandText => text.Text;

        public CommandDialog(string commands)
        {
            Text = "ffmpeg command";
            Font = new Font("Segoe UI", 9.75F);
            ClientSize = new Size(820, 300);
            MinimumSize = new Size(500, 220);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;

            var hint = new Label
            {
                Text = "This is exactly what Run executes. Edit and run it for one-off tweaks: the size check and retries are skipped.",
                Dock = DockStyle.Top,
                Height = 28,
                Padding = new Padding(8, 8, 8, 0),
            };

            text = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9.5F),
                Dock = DockStyle.Fill,
                Text = commands,
                AcceptsReturn = true,
            };

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                FlowDirection = FlowDirection.RightToLeft,
                Height = 44,
                Padding = new Padding(6),
            };
            var btnClose = new Button { Text = "Close", DialogResult = DialogResult.Cancel, Width = 90, Height = 28 };
            var btnRun = new Button { Text = "Run this", DialogResult = DialogResult.OK, Width = 90, Height = 28 };
            var btnCopy = new Button { Text = "Copy", Width = 90, Height = 28 };
            btnCopy.Click += (_, _) => Clipboard.SetText(text.Text);
            buttons.Controls.AddRange(new Control[] { btnClose, btnRun, btnCopy });

            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 0) };
            body.Controls.Add(text);

            Controls.Add(body);
            Controls.Add(buttons);
            Controls.Add(hint);

            CancelButton = btnClose;
            text.Select(0, 0);
        }
    }
}
