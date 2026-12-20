using unlockfps_terraria.Models;
using unlockfps_terraria.Services;

namespace unlockfps_terraria.UI;

public sealed class SettingsForm : Form
{
    private readonly ConfigService _configService;
    private readonly GameLocatorService _gameLocator;

    // General tab
    private readonly TextBox _txtGamePath;
    private readonly CheckBox _chkAutoStart;
    private readonly CheckBox _chkAutoClose;
    private readonly CheckBox _chkStartMinimized;
    private readonly ComboBox _cmbPriority;
    private readonly TextBox _txtExtraArgs;

    // Display & Power tab
    private readonly CheckBox _chkPopupWindow;
    private readonly CheckBox _chkCustomRes;
    private readonly NumericUpDown _nudResX;
    private readonly NumericUpDown _nudResY;
    private readonly NumericUpDown _nudMonitor;
    private readonly CheckBox _chkPowerSave;
    private readonly NumericUpDown _nudPowerSaveFps;

    // Terraria Engine tab
    private readonly CheckBox _chkEnableInterp;
    private readonly CheckBox _chkInterpEntities;
    private readonly CheckBox _chkInterpGore;
    private readonly CheckBox _chkForceFrameSkipOff;
    private readonly CheckBox _chkEnableProfiler;

    public SettingsForm(ConfigService configService, GameLocatorService gameLocator)
    {
        _configService = configService;
        _gameLocator = gameLocator;

        Text = "Settings — Terraria FPS Unlocker";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 370);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        var tabs = new TabControl
        {
            Location = new Point(12, 12),
            Size = new Size(436, 306)
        };

        // --- Tab 1: General ---
        var tabGeneral = new TabPage("General") { Padding = new Padding(10) };

        tabGeneral.Controls.Add(new Label { Text = "Terraria.exe Path:", Location = new Point(12, 14), AutoSize = true });
        _txtGamePath = new TextBox { Location = new Point(12, 34), Size = new Size(264, 23) };
        tabGeneral.Controls.Add(_txtGamePath);

        var btnBrowse = new Button { Text = "Browse...", Location = new Point(282, 33), Size = new Size(66, 25) };
        btnBrowse.Click += (_, _) => BrowseForGame();
        tabGeneral.Controls.Add(btnBrowse);

        var btnDetect = new Button { Text = "Detect", Location = new Point(352, 33), Size = new Size(62, 25) };
        btnDetect.Click += (_, _) => AutoDetectGame();
        tabGeneral.Controls.Add(btnDetect);

        _chkAutoStart = new CheckBox { Text = "Auto start Terraria when unlocker launches", Location = new Point(12, 70), AutoSize = true };
        _chkAutoClose = new CheckBox { Text = "Auto close unlocker when Terraria exits", Location = new Point(12, 96), AutoSize = true };
        _chkStartMinimized = new CheckBox { Text = "Start minimized to system tray", Location = new Point(12, 122), AutoSize = true };
        tabGeneral.Controls.AddRange([_chkAutoStart, _chkAutoClose, _chkStartMinimized]);

        tabGeneral.Controls.Add(new Label { Text = "Process Priority:", Location = new Point(12, 158), AutoSize = true });
        _cmbPriority = new ComboBox
        {
            Location = new Point(130, 155),
            Size = new Size(160, 23),
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cmbPriority.Items.AddRange(["Realtime", "High", "Above Normal", "Normal", "Below Normal", "Idle"]);
        tabGeneral.Controls.Add(_cmbPriority);

        tabGeneral.Controls.Add(new Label { Text = "Extra Launch Args:", Location = new Point(12, 194), AutoSize = true });
        _txtExtraArgs = new TextBox { Location = new Point(130, 191), Size = new Size(284, 23) };
        tabGeneral.Controls.Add(_txtExtraArgs);

        tabs.TabPages.Add(tabGeneral);

        // --- Tab 2: Display & Power ---
        var tabDisplay = new TabPage("Display & Power") { Padding = new Padding(10) };

        _chkPopupWindow = new CheckBox { Text = "Force Popup (Borderless) Window on launch", Location = new Point(12, 16), AutoSize = true };
        _chkCustomRes = new CheckBox { Text = "Use Custom Window Resolution:", Location = new Point(12, 46), AutoSize = true };
        _chkCustomRes.CheckedChanged += (_, _) => UpdateEnabledStates();
        tabDisplay.Controls.AddRange([_chkPopupWindow, _chkCustomRes]);

        _nudResX = new NumericUpDown { Location = new Point(32, 74), Size = new Size(80, 23), Minimum = 800, Maximum = 7680 };
        var lblX = new Label { Text = "×", Location = new Point(118, 77), AutoSize = true };
        _nudResY = new NumericUpDown { Location = new Point(136, 74), Size = new Size(80, 23), Minimum = 600, Maximum = 4320 };
        tabDisplay.Controls.AddRange([_nudResX, lblX, _nudResY]);

        tabDisplay.Controls.Add(new Label { Text = "Monitor #:", Location = new Point(242, 77), AutoSize = true });
        _nudMonitor = new NumericUpDown { Location = new Point(310, 74), Size = new Size(56, 23), Minimum = 1, Maximum = Math.Max(1, Screen.AllScreens.Length) };
        tabDisplay.Controls.Add(_nudMonitor);

        _chkPowerSave = new CheckBox { Text = "Power Save (drop FPS when Terraria window is unfocused)", Location = new Point(12, 114), AutoSize = true };
        _chkPowerSave.CheckedChanged += (_, _) => UpdateEnabledStates();
        tabDisplay.Controls.Add(_chkPowerSave);

        tabDisplay.Controls.Add(new Label { Text = "Background FPS Limit:", Location = new Point(32, 146), AutoSize = true });
        _nudPowerSaveFps = new NumericUpDown { Location = new Point(172, 143), Size = new Size(72, 23), Minimum = 10, Maximum = 120 };
        tabDisplay.Controls.Add(_nudPowerSaveFps);

        var lblDisplayNote = new Label
        {
            Text = "Note: Terraria's native VSync is left untouched so it matches your monitor refresh rate cleanly without resetting graphics targets.",
            Location = new Point(12, 186),
            Size = new Size(404, 42),
            ForeColor = SystemColors.GrayText
        };
        tabDisplay.Controls.Add(lblDisplayNote);

        tabs.TabPages.Add(tabDisplay);

        // --- Tab 3: Terraria Engine ---
        var tabEngine = new TabPage("Terraria Engine") { Padding = new Padding(10) };

        _chkEnableInterp = new CheckBox { Text = "Enable Sub-Frame Interpolation (smooth >60 FPS at 60 TPS logic)", Location = new Point(12, 16), AutoSize = true };
        _chkEnableInterp.CheckedChanged += (_, _) => UpdateEnabledStates();

        _chkInterpEntities = new CheckBox { Text = "Interpolate Entities (Players, Swing, NPCs, Projectiles, Items, Dust)", Location = new Point(32, 48), AutoSize = true };
        _chkInterpGore = new CheckBox { Text = "Interpolate Gore effects", Location = new Point(32, 76), AutoSize = true };
        _chkForceFrameSkipOff = new CheckBox { Text = "Force Frame Skip OFF (required for >60 FPS rendering)", Location = new Point(12, 112), AutoSize = true };
        _chkEnableProfiler = new CheckBox { Text = "Enable Frame Profiler (logs per-pass timings to stub.log && CSV)", Location = new Point(12, 140), AutoSize = true };

        var lblNote = new Label
        {
            Text = "How it works: Terraria's native 60 Hz accumulator and VSync run untouched while Main.DoDraw interpolates entity positions, rotations, gfxOffY, weapon swings, and the camera pan (scope zoom) between ticks (guarded against mid-draw teleports). In Color lighting mode, lighting stages run at a 15 Hz vanilla cadence to cut CPU overhead. Terraria.exe is never modified on disk.",
            Location = new Point(12, 174),
            Size = new Size(404, 92),
            ForeColor = SystemColors.GrayText
        };

        tabEngine.Controls.AddRange([_chkEnableInterp, _chkInterpEntities, _chkInterpGore, _chkForceFrameSkipOff, _chkEnableProfiler, lblNote]);
        tabs.TabPages.Add(tabEngine);

        Controls.Add(tabs);

        var btnSave = new Button { Text = "Save", Location = new Point(286, 330), Size = new Size(78, 28), DialogResult = DialogResult.OK };
        btnSave.Click += (_, _) => SaveAndClose();

        var btnCancel = new Button { Text = "Cancel", Location = new Point(370, 330), Size = new Size(78, 28), DialogResult = DialogResult.Cancel };

        AcceptButton = btnSave;
        CancelButton = btnCancel;
        Controls.AddRange([btnSave, btnCancel]);

        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        Config cfg = _configService.Config;
        _txtGamePath.Text = cfg.GamePath;
        _chkAutoStart.Checked = cfg.AutoStart;
        _chkAutoClose.Checked = cfg.AutoClose;
        _chkStartMinimized.Checked = cfg.StartMinimized;
        _cmbPriority.SelectedIndex = Math.Clamp(cfg.Priority, 0, _cmbPriority.Items.Count - 1);
        _txtExtraArgs.Text = cfg.AdditionalCommandLine;

        _chkPopupWindow.Checked = cfg.PopupWindow;
        _chkCustomRes.Checked = cfg.UseCustomRes;
        _nudResX.Value = Math.Clamp(cfg.CustomResX, (int)_nudResX.Minimum, (int)_nudResX.Maximum);
        _nudResY.Value = Math.Clamp(cfg.CustomResY, (int)_nudResY.Minimum, (int)_nudResY.Maximum);
        _nudMonitor.Value = Math.Clamp(cfg.MonitorNum, (int)_nudMonitor.Minimum, (int)_nudMonitor.Maximum);
        _chkPowerSave.Checked = cfg.UsePowerSave;
        _nudPowerSaveFps.Value = Math.Clamp(cfg.PowerSaveFps, (int)_nudPowerSaveFps.Minimum, (int)_nudPowerSaveFps.Maximum);

        _chkEnableInterp.Checked = cfg.EnableInterpolation;
        _chkInterpEntities.Checked = cfg.InterpolateEntities;
        _chkInterpGore.Checked = cfg.InterpolateGore;
        _chkForceFrameSkipOff.Checked = cfg.ForceFrameSkipOff;
        _chkEnableProfiler.Checked = cfg.EnableProfiler;

        UpdateEnabledStates();
    }

    private void UpdateEnabledStates()
    {
        bool customRes = _chkCustomRes.Checked;
        _nudResX.Enabled = customRes;
        _nudResY.Enabled = customRes;

        _nudPowerSaveFps.Enabled = _chkPowerSave.Checked;

        bool interp = _chkEnableInterp.Checked;
        _chkInterpEntities.Enabled = interp;
        _chkInterpGore.Enabled = interp;
    }

    private void BrowseForGame()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Select Terraria.exe",
            Filter = "Terraria Executable (Terraria.exe)|Terraria.exe|Executable Files (*.exe)|*.exe",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _txtGamePath.Text = dialog.FileName;
        }
    }

    private void AutoDetectGame()
    {
        string? detected = _gameLocator.FindTerrariaExecutable();
        if (!string.IsNullOrWhiteSpace(detected))
        {
            _txtGamePath.Text = detected;
            MessageBox.Show(this, $"Detected Terraria at:\n{detected}", "Auto-Detect", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            MessageBox.Show(this, "Could not auto-detect Terraria.exe from Steam or GOG. Please browse manually.", "Auto-Detect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SaveAndClose()
    {
        string path = _txtGamePath.Text.Trim();
        if (!string.IsNullOrEmpty(path) && !File.Exists(path))
        {
            MessageBox.Show(this, "The specified Terraria.exe path does not exist.", "Invalid Path", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        _configService.Update(cfg =>
        {
            cfg.GamePath = path;
            cfg.AutoStart = _chkAutoStart.Checked;
            cfg.AutoClose = _chkAutoClose.Checked;
            cfg.StartMinimized = _chkStartMinimized.Checked;
            cfg.Priority = _cmbPriority.SelectedIndex;
            cfg.AdditionalCommandLine = _txtExtraArgs.Text.Trim();

            cfg.PopupWindow = _chkPopupWindow.Checked;
            cfg.UseCustomRes = _chkCustomRes.Checked;
            cfg.CustomResX = (int)_nudResX.Value;
            cfg.CustomResY = (int)_nudResY.Value;
            cfg.MonitorNum = (int)_nudMonitor.Value;
            cfg.UsePowerSave = _chkPowerSave.Checked;
            cfg.PowerSaveFps = (int)_nudPowerSaveFps.Value;

            cfg.EnableInterpolation = _chkEnableInterp.Checked;
            cfg.InterpolateEntities = _chkInterpEntities.Checked;
            cfg.InterpolateGore = _chkInterpGore.Checked;
            cfg.ForceFrameSkipOff = _chkForceFrameSkipOff.Checked;
            cfg.EnableProfiler = _chkEnableProfiler.Checked;
        });
    }
}
