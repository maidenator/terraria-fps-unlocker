using unlockfps_terraria.Services;

namespace unlockfps_terraria.UI;

public sealed class SetupForm : Form
{
    private readonly ConfigService _configService;
    private readonly GameLocatorService _gameLocator;
    private readonly TextBox _txtPath;

    public SetupForm(ConfigService configService, GameLocatorService gameLocator)
    {
        _configService = configService;
        _gameLocator = gameLocator;

        Text = "Initial Setup — Terraria FPS Unlocker";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(440, 156);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Controls.Add(new Label
        {
            Text = "Terraria.exe was not found automatically. Please locate your Vanilla Terraria executable (Steam or GOG):",
            Location = new Point(14, 14),
            Size = new Size(412, 34)
        });

        _txtPath = new TextBox
        {
            Location = new Point(14, 56),
            Size = new Size(328, 23),
            Text = _configService.Config.GamePath
        };
        Controls.Add(_txtPath);

        var btnBrowse = new Button
        {
            Text = "Browse...",
            Location = new Point(348, 55),
            Size = new Size(78, 25)
        };
        btnBrowse.Click += (_, _) =>
        {
            using var ofd = new OpenFileDialog
            {
                Title = "Select Terraria.exe",
                Filter = "Terraria Executable (Terraria.exe)|Terraria.exe|Executable Files (*.exe)|*.exe",
                CheckFileExists = true
            };
            if (ofd.ShowDialog(this) == DialogResult.OK)
            {
                _txtPath.Text = ofd.FileName;
            }
        };
        Controls.Add(btnBrowse);

        var btnDetect = new Button
        {
            Text = "Auto-Detect",
            Location = new Point(14, 110),
            Size = new Size(96, 28)
        };
        btnDetect.Click += (_, _) =>
        {
            string? found = _gameLocator.FindTerrariaExecutable();
            if (!string.IsNullOrWhiteSpace(found))
            {
                _txtPath.Text = found;
            }
            else
            {
                MessageBox.Show(this, "Terraria.exe could not be detected automatically.", "Auto-Detect", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        Controls.Add(btnDetect);

        var btnConfirm = new Button
        {
            Text = "Confirm",
            Location = new Point(260, 110),
            Size = new Size(80, 28),
            DialogResult = DialogResult.OK
        };
        btnConfirm.Click += (_, _) =>
        {
            string path = _txtPath.Text.Trim();
            if (!GameLocatorService.IsValidGamePath(path))
            {
                MessageBox.Show(this, "Please select a valid Terraria.exe file.", "Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }
            _configService.Update(c => c.GamePath = path);
        };

        var btnSkip = new Button
        {
            Text = "Later",
            Location = new Point(346, 110),
            Size = new Size(80, 28),
            DialogResult = DialogResult.Cancel
        };

        AcceptButton = btnConfirm;
        CancelButton = btnSkip;
        Controls.AddRange([btnConfirm, btnSkip]);
        DarkTheme.Apply(this);
    }
}
