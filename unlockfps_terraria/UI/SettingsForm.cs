using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.UI;

public sealed class SettingsForm : Form
{
    private readonly ConfigService _configService;
    private readonly GameLocatorService _gameLocator;

    // General tab
    private readonly TextBox _txtGamePath;
    private readonly CheckBox _chkUpdates;
    private readonly ComboBox _channel;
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
    private readonly CheckBox _chkVSync;

    // Optimizations tab
    private readonly CheckBox _chkRtStagger;
    private readonly NumericUpDown _nudRtSlice;
    private readonly CheckBox _chkGpuLighting;
    private readonly CheckBox _chkWaterOpt;
    private readonly CheckBox _chkEntityOpt;
    private readonly CheckBox _chkParticleCache;
    private readonly CheckBox _chkTextCache;
    private readonly NumericUpDown _nudUiFps;
    private readonly CheckBox _chkEnableInterp;
    private readonly CheckBox _chkInterpEntities;
    private readonly CheckBox _chkInterpGore;
    private readonly CheckBox _chkForceFrameSkipOff;
    private readonly CheckBox _chkDxvk;
    private readonly CheckBox _chkEnableProfiler;
    private bool _loadingConfig;
#if EXPERIMENTAL
    private readonly CheckBox _chkTileScratch;
    private readonly CheckBox _chkNineSliceBatch;
#endif

    public SettingsForm(ConfigService configService, GameLocatorService gameLocator, Func<Form, Task> checkUpdates)
    {
        _configService = configService;
        _gameLocator = gameLocator;

        Text = "Settings — Terraria FPS Unlocker";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(496, 536);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        var tabs = new DarkTabControl
        {
            Location = new Point(12, 12),
            Size = new Size(472, 472)
        };

        // --- Tab 1: General ---
        var tabGeneral = new TabPage("General") { Padding = new Padding(10) };

        tabGeneral.Controls.Add(new Label { Text = "Terraria.exe Path:", Location = new Point(12, 14), AutoSize = true });
        _txtGamePath = new TextBox { Location = new Point(12, 34), Size = new Size(298, 23) };
        tabGeneral.Controls.Add(_txtGamePath);

        var btnBrowse = new Button { Text = "Browse...", Location = new Point(316, 33), Size = new Size(66, 25) };
        btnBrowse.Click += (_, _) => BrowseForGame();
        tabGeneral.Controls.Add(btnBrowse);

        var btnDetect = new Button { Text = "Detect", Location = new Point(386, 33), Size = new Size(62, 25) };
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
        _txtExtraArgs = new TextBox { Location = new Point(130, 191), Size = new Size(318, 23) };
        tabGeneral.Controls.Add(_txtExtraArgs);

        tabs.TabPages.Add(tabGeneral);

        // --- Tab 2: Display & Power ---
        var tabDisplay = new TabPage("Display & Power") { Padding = new Padding(10) };

        _chkPopupWindow = new CheckBox { Text = "Borderless Window on launch (recommended for instant Alt+Tab)", Location = new Point(12, 16), AutoSize = true };
        tabDisplay.Controls.Add(_chkPopupWindow);
        tabDisplay.Controls.Add(new Label
        {
            Text = "Avoids monitor black-screen flicker when Alt+Tabbing out of fullscreen.",
            Location = new Point(30, 38),
            Size = new Size(410, 20),
            ForeColor = SystemColors.GrayText
        });

        _chkCustomRes = new CheckBox { Text = "Use Custom Window Resolution:", Location = new Point(12, 68), AutoSize = true };
        _chkCustomRes.CheckedChanged += (_, _) => UpdateEnabledStates();
        tabDisplay.Controls.Add(_chkCustomRes);

        _nudResX = new NumericUpDown { Location = new Point(32, 96), Size = new Size(80, 23), Minimum = 800, Maximum = 7680 };
        var lblX = new Label { Text = "×", Location = new Point(118, 99), AutoSize = true };
        _nudResY = new NumericUpDown { Location = new Point(136, 96), Size = new Size(80, 23), Minimum = 600, Maximum = 4320 };
        tabDisplay.Controls.AddRange([_nudResX, lblX, _nudResY]);

        tabDisplay.Controls.Add(new Label { Text = "Monitor #:", Location = new Point(242, 99), AutoSize = true });
        _nudMonitor = new NumericUpDown { Location = new Point(310, 96), Size = new Size(56, 23), Minimum = 1, Maximum = Math.Max(1, Screen.AllScreens.Length) };
        tabDisplay.Controls.Add(_nudMonitor);

        _chkVSync = new CheckBox { Text = "Use VSync (match monitor refresh rate; restart Terraria)", Location = new Point(12, 136), AutoSize = true };
        tabDisplay.Controls.Add(_chkVSync);
        tabDisplay.Controls.Add(new Label
        {
            Text = "Turn off VSync and select Uncapped on the main window to run above your refresh rate.",
            Location = new Point(30, 158),
            Size = new Size(410, 34),
            ForeColor = SystemColors.GrayText
        });

        _chkPowerSave = new CheckBox { Text = "Power Save (drop FPS when Terraria window is unfocused)", Location = new Point(12, 204), AutoSize = true };
        _chkPowerSave.CheckedChanged += (_, _) => UpdateEnabledStates();
        tabDisplay.Controls.Add(_chkPowerSave);

        tabDisplay.Controls.Add(new Label { Text = "Background FPS Limit:", Location = new Point(32, 234), AutoSize = true });
        _nudPowerSaveFps = new NumericUpDown { Location = new Point(172, 231), Size = new Size(72, 23), Minimum = 10, Maximum = 120 };
        tabDisplay.Controls.Add(_nudPowerSaveFps);

        tabs.TabPages.Add(tabDisplay);

        // --- Tab 3: Optimizations ---
        var tabOpt = new TabPage("Optimizations");
        var optScroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(8, 8, 8, 12)
        };

        var headerFont = new Font(Font, FontStyle.Bold);
        int y = 10;

        // Presets bar
        optScroll.Controls.Add(new Label { Text = "Quick Presets:", Font = headerFont, Location = new Point(10, y + 4), AutoSize = true });
        var btnRecommended = new Button { Text = "Recommended", Location = new Point(110, y), Size = new Size(104, 26) };
        var btnMaxFps = new Button { Text = "Max FPS", Location = new Point(220, y), Size = new Size(84, 26) };
        var btnVanillaSafe = new Button { Text = "Vanilla Safe", Location = new Point(310, y), Size = new Size(96, 26) };
        btnRecommended.Click += (_, _) => ApplyPresetRecommended();
        btnMaxFps.Click += (_, _) => ApplyPresetMaxFps();
        btnVanillaSafe.Click += (_, _) => ApplyPresetVanillaSafe();
        optScroll.Controls.AddRange([btnRecommended, btnMaxFps, btnVanillaSafe]);
        y += 34;

        optScroll.Controls.Add(new Label
        {
            Text = "Plain-English speedups that never modify your Terraria game files. Most changes take effect after restarting Terraria.",
            Location = new Point(10, y),
            Size = new Size(418, 32),
            ForeColor = SystemColors.GrayText
        });
        y += 38;

        void AddSectionHeader(string title)
        {
            optScroll.Controls.Add(new Label
            {
                Text = title,
                Font = headerFont,
                Location = new Point(10, y),
                AutoSize = true
            });
            y += 22;
        }

        CheckBox AddOptToggle(string title, string description, int indent = 10)
        {
            var chk = new CheckBox
            {
                Text = title,
                Location = new Point(indent, y),
                AutoSize = true
            };
            optScroll.Controls.Add(chk);
            y += 21;
            if (!string.IsNullOrEmpty(description))
            {
                optScroll.Controls.Add(new Label
                {
                    Text = description,
                    Location = new Point(indent + 18, y),
                    Size = new Size(418 - indent, 30),
                    ForeColor = SystemColors.GrayText
                });
                y += 32;
            }
            return chk;
        }

        // Section 1: World & Lighting
        AddSectionHeader("World & Lighting");

        _chkRtStagger = AddOptToggle(
            "Smooth world movement (reduce stutters while flying or riding)",
            "Spreads heavy world redraws across frames so fast travel feels flat and smooth.");
        _chkRtStagger.CheckedChanged += (_, _) => UpdateEnabledStates();

        optScroll.Controls.Add(new Label { Text = "Smoothness spread (0 = instant, 4 = smoothest):", Location = new Point(28, y + 3), AutoSize = true });
        _nudRtSlice = new NumericUpDown { Location = new Point(330, y), Size = new Size(56, 23), Minimum = 0, Maximum = 16 };
        optScroll.Controls.Add(_nudRtSlice);
        y += 30;

        _chkGpuLighting = AddOptToggle(
            "Faster colored lighting (graphics card accelerated)",
            "Moves colored lighting for blocks, walls, and water off your CPU. Big boost around torches and weapons.");

        _chkWaterOpt = AddOptToggle(
            "Faster water & liquids",
            "Skips empty areas when drawing water and keeps scrolling smooth near oceans and caves.");

        // Section 2: Combat, Particles & Foliage
        AddSectionHeader("Combat, Particles & Foliage");

        _chkEntityOpt = AddOptToggle(
            "Faster fights with lots of enemies & projectiles",
            "Cuts frame drops during bosses, invasions, and pillars without changing hitboxes or gameplay.");

        _chkParticleCache = AddOptToggle(
            "Faster dust, grass & swaying foliage",
            "Reduces slowdown from heavy particle trails, sparks, trees, grass, and vines.");

        // Section 3: Interface & Text
        AddSectionHeader("Interface & Text");

        _chkTextCache = AddOptToggle(
            "Faster menus, inventory & text",
            "Keeps open inventories, buffs, tooltips, and chat from slowing down your FPS.");

        optScroll.Controls.Add(new Label { Text = "Limit HUD & menu animation speed (FPS):", Location = new Point(10, y + 3), AutoSize = true });
        _nudUiFps = new NumericUpDown { Location = new Point(268, y), Size = new Size(64, 23), Minimum = 0, Maximum = 1000 };
        optScroll.Controls.Add(_nudUiFps);
        y += 26;
        optScroll.Controls.Add(new Label
        {
            Text = "0 matches game FPS; 60 is recommended. Keeps your game world and cursor at full FPS.",
            Location = new Point(28, y),
            Size = new Size(400, 30),
            ForeColor = SystemColors.GrayText
        });
        y += 36;

        // Section 4: Motion Smoothing
        AddSectionHeader("Smooth Motion (Above 60 FPS)");

        _chkEnableInterp = AddOptToggle(
            "Smooth motion above 60 FPS",
            "Makes movement look silky smooth on 120–360 Hz monitors while keeping 60 Hz game physics.");
        _chkEnableInterp.CheckedChanged += (_, _) => UpdateEnabledStates();

        _chkInterpEntities = AddOptToggle("Smooth players, enemies, projectiles, items & particles", "", indent: 28);
        _chkInterpGore = AddOptToggle("Smooth gore and debris", "", indent: 28);
        y += 4;
        _chkForceFrameSkipOff = AddOptToggle(
            "Keep Terraria's Frame Skip turned off (recommended)",
            "Required for smooth high-FPS motion.");

        // Section 5: Advanced / Experimental
        AddSectionHeader("Advanced & Diagnostics");

        bool showDxvk = ProcessService.DxvkFeatureEnabled && (!GpuDetector.IsNvidiaGpu() || _configService.Config.EnableDxvk);
        _chkDxvk = new CheckBox
        {
            Text = "Use Vulkan renderer via DXVK (optional; use Borderless Window)",
            Location = new Point(10, y),
            AutoSize = true,
            Visible = showDxvk,
            Enabled = ProcessService.DxvkFeatureEnabled
        };
        _chkDxvk.CheckedChanged += OnDxvkCheckedChanged;
        optScroll.Controls.Add(_chkDxvk);
        if (showDxvk)
        {
            y += 21;
            optScroll.Controls.Add(new Label
            {
                Text = "Can improve FPS on AMD/Intel graphics cards. Offers a 1-click download from GitHub.",
                Location = new Point(28, y),
                Size = new Size(400, 30),
                ForeColor = SystemColors.GrayText
            });
            y += 32;
        }

#if EXPERIMENTAL
        _chkTileScratch = AddOptToggle(
            "Memory stutter reducer (experimental)",
            "Reuses scratch memory during colored-lighting world redraws.");
        _chkNineSliceBatch = AddOptToggle(
            "Faster framed block drawing (experimental)",
            "Batches sloped and framed terrain blocks in Color lighting.");
#endif

        _chkEnableProfiler = AddOptToggle(
            "Record performance stats (logs && CSV; enable before launch)",
            "Only turn this on when diagnosing stutters or benchmarking.");

        // Bottom padding spacer inside scrollable panel
        optScroll.Controls.Add(new Label { Location = new Point(10, y), Size = new Size(10, 12) });

        tabOpt.Controls.Add(optScroll);
        tabs.TabPages.Add(tabOpt);

        // --- Tab 4: Updates ---
        var btnSave = new Button { Text = "Save", Location = new Point(322, 496), Size = new Size(78, 28), DialogResult = DialogResult.OK };
        btnSave.Click += (_, _) => SaveAndClose();

        var updates = new TabPage("Updates");
        _chkUpdates = new CheckBox { Text = "Check for updates on startup", AutoSize = true, Location = new(14, 18) };
        var version = new Label { Text = $"Installed version: v{Utility.AppVersion.Display}", AutoSize = true, Location = new(14, 56) };
        var channelLabel = new Label { Text = "Release channel", Location = new(14, 90), AutoSize = true };
        _channel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new(14, 112), Width = 246 };
        _channel.Items.AddRange(["Stable (recommended)", "Experimental + stable"]);
        _channel.SelectedIndex = (int)_configService.Channel;
        var hint = new Label { Text = "Saving a channel change checks for releases. Installing a different build switches settings profiles.", Location = new(14, 150), Size = new(420, 48) };
        var check = new Button { Text = "Check for Updates", Location = new(14, 204), Size = new(204, 30) };
        _channel.SelectedIndexChanged += (_, _) => check.Text = _channel.SelectedIndex == (int)_configService.Channel
            ? "Check for Updates" : "Save and Check for Updates";
        check.Click += async (_, _) =>
        {
            if (_channel.SelectedIndex != (int)_configService.Channel)
            {
                btnSave.PerformClick();
                return;
            }
            check.Enabled = false;
            await checkUpdates(this);
            if (!IsDisposed) check.Enabled = true;
        };
        updates.Controls.AddRange([_chkUpdates, version, channelLabel, _channel, hint, check]);
        tabs.TabPages.Add(updates);
        Controls.Add(tabs);

        var btnCancel = new Button { Text = "Cancel", Location = new Point(406, 496), Size = new Size(78, 28), DialogResult = DialogResult.Cancel };

        AcceptButton = btnSave;
        CancelButton = btnCancel;
        Controls.AddRange([btnSave, btnCancel]);

        DarkTheme.Apply(this);
        LoadFromConfig();
    }

    private void ApplyPresetRecommended()
    {
        _chkRtStagger.Checked = true;
        _nudRtSlice.Value = 4;
        _chkGpuLighting.Checked = true;
        _chkWaterOpt.Checked = true;
        _chkEntityOpt.Checked = true;
        _chkParticleCache.Checked = true;
        _chkTextCache.Checked = true;
        _nudUiFps.Value = 60;
        _chkEnableInterp.Checked = true;
        _chkInterpEntities.Checked = true;
        _chkInterpGore.Checked = true;
        _chkForceFrameSkipOff.Checked = true;
#if EXPERIMENTAL
        _chkTileScratch.Checked = false;
        _chkNineSliceBatch.Checked = false;
#endif
        UpdateEnabledStates();
    }

    private void ApplyPresetMaxFps()
    {
        ApplyPresetRecommended();
#if EXPERIMENTAL
        _chkTileScratch.Checked = true;
        _chkNineSliceBatch.Checked = true;
#endif
        UpdateEnabledStates();
    }

    private void ApplyPresetVanillaSafe()
    {
        _chkRtStagger.Checked = false;
        _nudRtSlice.Value = 0;
        _chkGpuLighting.Checked = false;
        _chkWaterOpt.Checked = false;
        _chkEntityOpt.Checked = false;
        _chkParticleCache.Checked = false;
        _chkTextCache.Checked = false;
        _nudUiFps.Value = 0;
        _chkEnableInterp.Checked = true;
        _chkInterpEntities.Checked = true;
        _chkInterpGore.Checked = true;
        _chkForceFrameSkipOff.Checked = true;
#if EXPERIMENTAL
        _chkTileScratch.Checked = false;
        _chkNineSliceBatch.Checked = false;
#endif
        UpdateEnabledStates();
    }

    private void LoadFromConfig()
    {
        _loadingConfig = true;
        try
        {
            Config cfg = _configService.Config;
            _txtGamePath.Text = cfg.GamePath;
            _chkUpdates.Checked = cfg.CheckForUpdatesOnStartup;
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
            _chkVSync.Checked = !cfg.DisableVSync;

            _chkRtStagger.Checked = cfg.EnableRtStagger;
            _nudRtSlice.Value = Math.Clamp(cfg.RtSliceCount, (int)_nudRtSlice.Minimum, (int)_nudRtSlice.Maximum);
            _chkGpuLighting.Checked = cfg.EnableGpuLighting;
            _chkWaterOpt.Checked = cfg.EnableWaterOpt;
            _chkEntityOpt.Checked = cfg.EnableEntityOpt;
            _chkParticleCache.Checked = cfg.EnableParticleCache;
            _chkTextCache.Checked = cfg.EnableTextCache;
            _nudUiFps.Value = Math.Clamp(cfg.UiFps, 0, (int)_nudUiFps.Maximum);
            _chkEnableInterp.Checked = cfg.EnableInterpolation;
            _chkInterpEntities.Checked = cfg.InterpolateEntities;
            _chkInterpGore.Checked = cfg.InterpolateGore;
            _chkForceFrameSkipOff.Checked = cfg.ForceFrameSkipOff;
            _chkDxvk.Checked = cfg.EnableDxvk;
            _chkEnableProfiler.Checked = cfg.EnableProfiler;
#if EXPERIMENTAL
            _chkTileScratch.Checked = cfg.EnableTileScratch;
            _chkNineSliceBatch.Checked = cfg.EnableNineSliceBatch;
#endif

            UpdateEnabledStates();
        }
        finally
        {
            _loadingConfig = false;
        }
    }

    private async void OnDxvkCheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingConfig || !_chkDxvk.Checked) return;
        _chkDxvk.Enabled = false;
        try
        {
            bool ready = await DxvkInstallerService.EnsureInstalledInteractiveAsync(this, _configService);
            if (!IsDisposed && !ready)
            {
                _loadingConfig = true;
                _chkDxvk.Checked = false;
                _loadingConfig = false;
            }
        }
        finally
        {
            if (!IsDisposed) _chkDxvk.Enabled = true;
        }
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

        _nudRtSlice.Enabled = _chkRtStagger.Checked;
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

        var channel = (UpdateChannel)_channel.SelectedIndex;
        if (channel != _configService.Channel)
        {
            if (channel == UpdateChannel.Experimental && MessageBox.Show(this,
                "Experimental releases may crash, render incorrectly or reduce performance. Use this channel?",
                "Experimental updates", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                DialogResult = DialogResult.None;
                return;
            }
            try { _configService.SetChannel(channel); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, ex.Message, "Could not save the update channel");
                DialogResult = DialogResult.None;
                return;
            }
        }

        _configService.Update(cfg =>
        {
            cfg.GamePath = path;
            cfg.CheckForUpdatesOnStartup = _chkUpdates.Checked;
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
            cfg.DisableVSync = !_chkVSync.Checked;

            cfg.EnableRtStagger = _chkRtStagger.Checked;
            cfg.RtSliceCount = (int)_nudRtSlice.Value;
            cfg.EnableGpuLighting = _chkGpuLighting.Checked;
            cfg.EnableWaterOpt = _chkWaterOpt.Checked;
            cfg.EnableEntityOpt = _chkEntityOpt.Checked;
            cfg.EnableParticleCache = _chkParticleCache.Checked;
            cfg.EnableTextCache = _chkTextCache.Checked;
            cfg.UiFps = (int)_nudUiFps.Value;
            cfg.EnableInterpolation = _chkEnableInterp.Checked;
            cfg.InterpolateEntities = _chkInterpEntities.Checked;
            cfg.InterpolateGore = _chkInterpGore.Checked;
            cfg.ForceFrameSkipOff = _chkForceFrameSkipOff.Checked;
            cfg.EnableDxvk = ProcessService.DxvkFeatureEnabled && _chkDxvk.Checked;
            cfg.EnableProfiler = _chkEnableProfiler.Checked;
#if EXPERIMENTAL
            cfg.EnableTileScratch = _chkTileScratch.Checked;
            cfg.EnableNineSliceBatch = _chkNineSliceBatch.Checked;
#endif
        });
    }
}
