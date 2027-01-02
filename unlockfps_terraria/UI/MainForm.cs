using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.UI;

internal sealed class MainForm : Form
{
    private readonly ConfigService _configService;
    private readonly GameLocatorService _gameLocator;
    private readonly IpcService _ipcService;
    private readonly ProcessService _processService;
    private readonly UpdateService _updates;
    private int _updateRequest;
    private UpdateInfo? _pending;
    private bool _updating;

    private readonly MenuStrip _menuStrip;
    private readonly NumericUpDown _nudFps;
    private readonly CheckBox _chkUncapped;
    private readonly CheckBox _chkVSync;
    private readonly CheckBox _chkPerfTweaks;
    private readonly CheckBox _chkDxvk;
    private readonly ToolTip _toolTip;
    private readonly TrackBar _tbFps;
    private readonly Button _btnStart;
    private readonly Panel _statusDot;
    private readonly Label _lblStatus;
    private readonly Label _lblGamePath;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _trayStartItem;
    private readonly ToolStripMenuItem _trayStopItem;
    private readonly ToolStripMenuItem _stopGameItem;

    private bool _suppressUiEvents;
    private bool _allowClose;
    private bool _trayHintShown;
    private bool _attachedViaIpc;
    private string? _lastShownSaveError;

    public MainForm(
        ConfigService configService,
        GameLocatorService gameLocator,
        IpcService ipcService,
        ProcessService processService, UpdateService updates)
    {
        _configService = configService;
        _gameLocator = gameLocator;
        _ipcService = ipcService;
        _processService = processService;
        _updates = updates;
        Activated += (_, _) => BeginInvokeSafe(OfferPendingUpdate);

        Icon appIcon = AppIconFactory.CreateAppIcon();
        Icon = appIcon;

        Text = $"Terraria FPS Unlocker v{AppVersion.Display}";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(368, 260);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        // MenuStrip (mirrors genshin-fps-unlock top menu)
        _menuStrip = new MenuStrip();
        var optionsMenu = new ToolStripMenuItem("&Options");
        optionsMenu.DropDownItems.Add("&Settings...", null, (_, _) => OpenSettings());
        optionsMenu.DropDownItems.Add("Open &Game Folder", null, (_, _) => OpenGameFolder());
        optionsMenu.DropDownItems.Add("Open Stub &Log", null, (_, _) => OpenStubLog());
        optionsMenu.DropDownItems.Add("Open &Profiler CSV", null, (_, _) => OpenProfilerCsv());
        optionsMenu.DropDownItems.Add("Copy &Diagnostics", null, (_, _) => CopyDiagnostics());
        optionsMenu.DropDownItems.Add(new ToolStripSeparator());
        _stopGameItem = new ToolStripMenuItem("S&top Terraria", null, (_, _) => _processService.StopGame()) { Enabled = false };
        optionsMenu.DropDownItems.Add(_stopGameItem);
        optionsMenu.DropDownItems.Add(new ToolStripSeparator());
        optionsMenu.DropDownItems.Add("E&xit", null, (_, _) => ExitApplication());

        var aboutMenu = new ToolStripMenuItem("&About");
        aboutMenu.Click += (_, _) => ShowAbout();

        _menuStrip.Items.Add(optionsMenu);
        _menuStrip.Items.Add(aboutMenu);
        MainMenuStrip = _menuStrip;
        Controls.Add(_menuStrip);

        int y = 38;

        // Row 1: Set FPS + NumericUpDown + Uncapped
        var lblFps = new Label
        {
            Text = "Target FPS:",
            Location = new Point(16, y + 3),
            AutoSize = true
        };
        Controls.Add(lblFps);

        _nudFps = new NumericUpDown
        {
            Location = new Point(92, y),
            Size = new Size(76, 23),
            Minimum = 30,
            Maximum = 1000,
            Value = 144
        };
        _nudFps.ValueChanged += OnNumericFpsChanged;
        Controls.Add(_nudFps);

        _chkUncapped = new CheckBox
        {
            Text = "Uncapped",
            Location = new Point(182, y + 2),
            AutoSize = true
        };
        _chkUncapped.CheckedChanged += OnUncappedChanged;
        Controls.Add(_chkUncapped);

        _toolTip = new ToolTip();
        FormClosed += (_, _) => _toolTip.Dispose();

        _chkVSync = new CheckBox
        {
            Text = "VSync",
            Location = new Point(272, y + 2),
            AutoSize = true
        };
        _chkVSync.CheckedChanged += OnVSyncChanged;
        Controls.Add(_chkVSync);

        _toolTip.SetToolTip(
            _chkVSync,
            "Sync frames to your monitor's refresh rate. Turn off to render above refresh rate (restart Terraria to apply).");

        y += 32;

        // Row 2: TrackBar slider (same 30-1000 range as the numeric box)
        _tbFps = new TrackBar
        {
            Location = new Point(12, y),
            AutoSize = false,
            Size = new Size(344, 40),
            Minimum = 30,
            Maximum = 1000,
            TickFrequency = 60,
            SmallChange = 1,
            LargeChange = 30,
            Value = 144
        };
        _tbFps.Scroll += OnTrackBarScrolled;
        Controls.Add(_tbFps);

        y += 44;

        // Quick preset buttons row (60 / 120 / 144 / 165 / 240)
        int[] quickPresets = [60, 120, 144, 165, 240];
        int btnW = 62;
        int gap = 8;
        int startX = 16;
        for (int i = 0; i < quickPresets.Length; i++)
        {
            int fpsVal = quickPresets[i];
            var btnPreset = new Button
            {
                Text = $"{fpsVal} FPS",
                Location = new Point(startX + i * (btnW + gap), y),
                Size = new Size(btnW, 24),
                FlatStyle = FlatStyle.System
            };
            btnPreset.Click += (_, _) => ApplyFpsPreset(fpsVal);
            Controls.Add(btnPreset);
        }

        y += 32;

        // Row 2.5: Performance tweaks & DXVK quick toggles
        _chkPerfTweaks = new CheckBox
        {
            Text = "Performance tweaks",
            Location = new Point(16, y),
            AutoSize = true
        };
        _chkPerfTweaks.CheckedChanged += OnPerfTweaksChanged;
        Controls.Add(_chkPerfTweaks);
        _toolTip.SetToolTip(
            _chkPerfTweaks,
            "Enables recommended performance tweaks (stutter reduction, world redraw spread = 4, and hardware-accelerated lighting). Excludes DXVK. Restart Terraria to apply.");

        _chkDxvk = new CheckBox
        {
            Text = "DXVK (Vulkan)",
            Location = new Point(182, y),
            AutoSize = true,
            Visible = ProcessService.DxvkFeatureEnabled && (!GpuDetector.IsNvidiaGpu() || _configService.Config.EnableDxvk),
            Enabled = ProcessService.DxvkFeatureEnabled
        };
        _chkDxvk.CheckedChanged += OnDxvkChanged;
        Controls.Add(_chkDxvk);
        _toolTip.SetToolTip(
            _chkDxvk,
            "Use Vulkan renderer via DXVK (suggested for non-NVIDIA GPUs; use Borderless Window). Downloads official DXVK automatically if needed; restart Terraria to apply.");

        y += 28;

        // Row 3: Telemetry & Status bar
        _statusDot = new Panel
        {
            Location = new Point(18, y + 4),
            Size = new Size(10, 10),
            BackColor = Color.Gray
        };
        Controls.Add(_statusDot);

        _lblStatus = new Label
        {
            Text = "Idle — Ready to launch Terraria",
            Location = new Point(34, y + 1),
            Size = new Size(318, 18),
            AutoEllipsis = true
        };
        Controls.Add(_lblStatus);

        y += 22;

        _lblGamePath = new Label
        {
            Text = string.Empty,
            Location = new Point(16, y),
            Size = new Size(336, 16),
            ForeColor = SystemColors.GrayText,
            Font = new Font("Segoe UI", 8F, FontStyle.Regular, GraphicsUnit.Point),
            AutoEllipsis = true
        };
        Controls.Add(_lblGamePath);

        y += 22;

        // Row 4: Start Game button
        _btnStart = new Button
        {
            Text = "Start Game",
            Location = new Point(16, y),
            Size = new Size(336, 30),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold, GraphicsUnit.Point)
        };
        _btnStart.Click += OnStartButtonClicked;
        Controls.Add(_btnStart);

        // System Tray NotifyIcon (mirrors genshin-fps-unlock)
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Show Window", null, (_, _) => RestoreFromTray());
        _trayStartItem = new ToolStripMenuItem("Start Game", null, (_, _) => OnStartButtonClicked(this, EventArgs.Empty));
        trayMenu.Items.Add(_trayStartItem);
        _trayStopItem = new ToolStripMenuItem("Stop Terraria", null, (_, _) => _processService.StopGame()) { Enabled = false };
        trayMenu.Items.Add(_trayStopItem);
        trayMenu.Items.Add("Settings...", null, (_, _) => OpenSettings());
        trayMenu.Items.Add("Open Stub Log", null, (_, _) => OpenStubLog());
        trayMenu.Items.Add("Open Profiler CSV", null, (_, _) => OpenProfilerCsv());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit", null, (_, _) => ExitApplication());
        DarkTheme.ApplyMenu(trayMenu);
        DarkTheme.Apply(this);

        _notifyIcon = new NotifyIcon
        {
            Icon = appIcon,
            Text = "Terraria FPS Unlocker",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => RestoreFromTray();

        // Subscriptions
        _processService.StateChanged += OnGameStateChanged;
        _processService.GameExited += OnGameExited;
        _processService.LaunchFailed += OnLaunchFailed;
        _ipcService.TelemetryUpdated += OnTelemetryUpdated;
        _configService.ConfigChanged += _ => BeginInvokeSafe(SyncUiFromConfig);
        _configService.SaveFailed += OnConfigSaveFailed;

        Load += OnMainFormLoad;
        Resize += OnMainFormResize;
        FormClosing += OnMainFormClosing;
    }

    internal void OnLauncherShown(bool restarted)
    {
        if (!restarted && UpdateInstaller.IsPublished && _configService.Config.CheckForUpdatesOnStartup)
            _ = CheckUpdatesAsync();
    }

    private async Task CheckUpdatesAsync(Form? manualOwner = null)
    {
        int request = ++_updateRequest;
        _pending = null;
        try
        {
            var update = await _updates.CheckAsync(_configService.Channel, manualOwner != null);
            if (request != _updateRequest || IsDisposed || manualOwner?.IsDisposed == true || _updating) return;
            if (manualOwner == null)
            {
                _pending = update;
                OfferPendingUpdate();
            }
            else if (update == null)
                MessageBox.Show(manualOwner, "You're running the latest version.", "Updates");
            else if (!CanInstall())
                MessageBox.Show(manualOwner, $"{update.Tag} is available. Close Terraria before updating.", "Updates");
            else
                OfferUpdate(update, manualOwner);
        }
        catch (Exception ex)
        {
            if (request == _updateRequest && manualOwner is { IsDisposed: false })
                MessageBox.Show(manualOwner, "Could not check GitHub for updates. Try again later.\n\n" + ex.Message, "Updates");
        }
    }

    private bool CanInstall() => _processService.State == GameRunState.Idle && !_attachedViaIpc && !ProcessService.IsVanillaTerrariaAlreadyRunning();

    private void OfferPendingUpdate()
    {
        if (_pending == null || _updating || !Visible || WindowState == FormWindowState.Minimized ||
            ActiveForm != this || !_configService.Config.CheckForUpdatesOnStartup || !CanInstall()) return;
        OfferUpdate(_pending, this);
    }

    private void OfferUpdate(UpdateInfo update, Form owner)
    {
        _pending = null;
        _updating = true;
        try
        {
            using var prompt = new UpdateForm(update, _updates, CanInstall);
            if (prompt.ShowDialog(owner) != DialogResult.OK) return;
            if (owner != this) owner.Close();
            _updating = false;
            ExitApplication();
        }
        finally { _updating = false; }
    }

    private void OnMainFormLoad(object? sender, EventArgs e)
    {
        _ipcService.Start();

        // First-run auto-detection (mirrors genshin-fps-unlock SetupForm flow)
        if (!GameLocatorService.IsValidGamePath(_configService.Config.GamePath))
        {
            string? detected = _gameLocator.FindTerrariaExecutable();
            if (!string.IsNullOrWhiteSpace(detected))
            {
                _configService.Update(c => c.GamePath = detected);
            }
            else
            {
                using var setup = new SetupForm(_configService, _gameLocator);
                setup.ShowDialog(this);
            }
        }

        SyncUiFromConfig();

        if (_configService.Config.StartMinimized)
        {
            WindowState = FormWindowState.Minimized;
            BeginInvoke(() => Hide());
        }

        if (_configService.Config.AutoStart && GameLocatorService.IsValidGamePath(_configService.Config.GamePath))
        {
            BeginInvoke(() => StartGameWithFeedback());
        }
    }

    private void SyncUiFromConfig()
    {
        _suppressUiEvents = true;
        try
        {
            Config cfg = _configService.Config;
            _nudFps.Value = Math.Clamp(cfg.FPSTarget, (int)_nudFps.Minimum, (int)_nudFps.Maximum);
            _tbFps.Value = Math.Clamp(cfg.FPSTarget, _tbFps.Minimum, _tbFps.Maximum);
            _chkUncapped.Checked = cfg.UncappedFps;
            _nudFps.Enabled = !cfg.UncappedFps;
            _tbFps.Enabled = !cfg.UncappedFps;
            _chkVSync.Checked = !cfg.DisableVSync;
            _chkPerfTweaks.Checked = cfg.EnableRtStagger && cfg.RtSliceCount > 0 && cfg.EnableGpuLighting;
            _chkDxvk.Checked = ProcessService.DxvkFeatureEnabled && cfg.EnableDxvk;
            _chkDxvk.Visible = ProcessService.DxvkFeatureEnabled && (!GpuDetector.IsNvidiaGpu() || cfg.EnableDxvk);
            _chkDxvk.Enabled = ProcessService.DxvkFeatureEnabled;

            _lblGamePath.Text = GameLocatorService.IsValidGamePath(cfg.GamePath)
                ? $"Game: {cfg.GamePath}"
                : "Game: Not configured (Options → Settings)";
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnNumericFpsChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        int fps = (int)_nudFps.Value;
        _suppressUiEvents = true;
        _tbFps.Value = Math.Clamp(fps, _tbFps.Minimum, _tbFps.Maximum);
        _suppressUiEvents = false;

        _configService.Update(c =>
        {
            c.FPSTarget = fps;
            c.UncappedFps = false;
        });
    }

    private void OnTrackBarScrolled(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        int fps = _tbFps.Value;
        _suppressUiEvents = true;
        _nudFps.Value = fps;
        _suppressUiEvents = false;

        _configService.Update(c =>
        {
            c.FPSTarget = fps;
            c.UncappedFps = false;
        });
    }

    private void OnUncappedChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        bool uncapped = _chkUncapped.Checked;
        _nudFps.Enabled = !uncapped;
        _tbFps.Enabled = !uncapped;
        _configService.Update(c => c.UncappedFps = uncapped);
    }

    private void OnVSyncChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        bool disableVSync = !_chkVSync.Checked;
        _configService.Update(c => c.DisableVSync = disableVSync);
    }

    private void OnPerfTweaksChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        bool enable = _chkPerfTweaks.Checked;
        _configService.Update(c =>
        {
            c.EnableRtStagger = enable;
            c.RtSliceCount = enable ? (c.RtSliceCount > 0 ? c.RtSliceCount : 4) : 0;
            c.EnableGpuLighting = enable;
        });
    }

    private async void OnDxvkChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        bool enable = _chkDxvk.Checked;
        if (enable)
        {
            _chkDxvk.Enabled = false;
            string prevStatus = _lblStatus.Text;
            try
            {
                var progress = new Progress<string>(msg =>
                {
                    if (!IsDisposed) _lblStatus.Text = msg;
                });
                bool ready = await DxvkInstallerService.EnsureInstalledInteractiveAsync(this, _configService, progress);
                if (IsDisposed) return;
                if (!ready)
                {
                    _suppressUiEvents = true;
                    _chkDxvk.Checked = false;
                    _suppressUiEvents = false;
                    _lblStatus.Text = prevStatus;
                    return;
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    _chkDxvk.Enabled = true;
                    if (_lblStatus.Text.StartsWith("Checking ", StringComparison.Ordinal) ||
                        _lblStatus.Text.StartsWith("Downloading ", StringComparison.Ordinal) ||
                        _lblStatus.Text.StartsWith("Extracting ", StringComparison.Ordinal))
                    {
                        _lblStatus.Text = prevStatus;
                    }
                }
            }
        }

        _configService.Update(c => c.EnableDxvk = enable);
    }

    private void ApplyFpsPreset(int fps)
    {
        _configService.Update(c =>
        {
            c.UncappedFps = false;
            c.FPSTarget = fps;
        });
        SyncUiFromConfig();
    }

    private void OnStartButtonClicked(object? sender, EventArgs e)
    {
        if (_processService.State == GameRunState.Running)
        {
            _processService.FocusGameWindow();
            return;
        }

        if (_processService.State == GameRunState.Launching || _attachedViaIpc)
        {
            return;
        }

        StartGameWithFeedback();
    }

    private void StartGameWithFeedback()
    {
        if (_updating) return;
        string gamePath = _configService.Config.GamePath;
        if (GameLocatorService.IsValidGamePath(gamePath) && !_processService.IsXnaFrameworkInstalled(gamePath))
        {
            string? xnaMsi = _processService.FindXnaInstaller(gamePath);
            if (!string.IsNullOrEmpty(xnaMsi))
            {
                var choice = MessageBox.Show(
                    this,
                    "Microsoft XNA Framework 4.0 Redistributable is not installed on this PC. Vanilla Terraria requires it to run.\n\n" +
                    $"Would you like to run the bundled installer now?\n{xnaMsi}",
                    "Missing XNA Framework 4.0",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (choice == DialogResult.Yes)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{xnaMsi}\"") { UseShellExecute = true });
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, $"Could not launch XNA installer: {ex.Message}", "Terraria FPS Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
            else
            {
                MessageBox.Show(
                    this,
                    "Microsoft XNA Framework 4.0 Redistributable is not installed on this PC.\n\n" +
                    "Please launch Terraria once through Steam (or install xnafx40_redist.msi from your Terraria folder) and try again.",
                    "Missing XNA Framework 4.0",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }

            _statusDot.BackColor = Color.Crimson;
            _lblStatus.Text = "Error — XNA Framework 4.0 not installed";
            return;
        }

        var (success, error) = _processService.StartGame();
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            MessageBox.Show(this, error, "Terraria FPS Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnLaunchFailed(string errorMessage)
    {
        BeginInvokeSafe(() =>
        {
            _statusDot.BackColor = Color.Crimson;
            _lblStatus.Text = "Launch failed — check error dialog / stub log";
            MessageBox.Show(this, errorMessage, "Terraria FPS Unlocker — Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        });
    }

    private void OnGameStateChanged(GameRunState state)
    {
        BeginInvokeSafe(() =>
        {
            _attachedViaIpc = false;
            switch (state)
            {
                case GameRunState.Idle:
                    ApplyIdleUi();
                    if (!_configService.Config.AutoClose) BeginInvokeSafe(OfferPendingUpdate);
                    break;

                case GameRunState.Launching:
                    _btnStart.Text = "Launching Terraria...";
                    _btnStart.Enabled = false;
                    _trayStartItem.Text = "Launching...";
                    _trayStartItem.Enabled = false;
                    _stopGameItem.Enabled = true;
                    _trayStopItem.Enabled = true;
                    _statusDot.BackColor = Color.DodgerBlue;
                    _lblStatus.Text = "Launching Terraria with runtime FPS hook...";
                    _notifyIcon.Text = "Terraria FPS Unlocker (Launching)";
                    break;

                case GameRunState.Running:
                    _btnStart.Text = "Terraria Running (Focus Window)";
                    _btnStart.Enabled = true;
                    _trayStartItem.Text = "Focus Terraria";
                    _trayStartItem.Enabled = true;
                    _stopGameItem.Enabled = true;
                    _trayStopItem.Enabled = true;
                    _statusDot.BackColor = Color.ForestGreen;
                    _lblStatus.Text = "Running — Waiting for telemetry...";
                    _notifyIcon.Text = "Terraria FPS Unlocker (Running)";
                    break;
            }
        });
    }

    private void ApplyIdleUi()
    {
        _btnStart.Text = "Start Game";
        _btnStart.Enabled = true;
        _trayStartItem.Text = "Start Game";
        _trayStartItem.Enabled = true;
        _stopGameItem.Enabled = false;
        _trayStopItem.Enabled = false;
        _statusDot.BackColor = Color.Gray;
        _lblStatus.Text = "Idle — Ready to launch Terraria";
        _notifyIcon.Text = "Terraria FPS Unlocker (Idle)";
    }

    private void OnTelemetryUpdated(TelemetrySnapshot telemetry)
    {
        BeginInvokeSafe(() =>
        {
            if (_processService.State == GameRunState.Idle)
            {
                if (!telemetry.IsConnected)
                {
                    if (_attachedViaIpc)
                    {
                        _attachedViaIpc = false;
                        ApplyIdleUi();
                        if (!_configService.Config.AutoClose) BeginInvokeSafe(OfferPendingUpdate);
                    }
                    return;
                }

                if (!_attachedViaIpc)
                {
                    _attachedViaIpc = true;
                    _btnStart.Text = "Terraria Running (Attached)";
                    _btnStart.Enabled = false;
                    _trayStartItem.Text = "Terraria Running (Attached)";
                    _trayStartItem.Enabled = false;
                }
            }
            else if (!telemetry.IsConnected)
            {
                _statusDot.BackColor = Color.DodgerBlue;
                _lblStatus.Text = "Running — Connecting IPC...";
                return;
            }

            bool isPowerSaving = _configService.Config.UsePowerSave && !telemetry.IsFocused;
            string modeTag = isPowerSaving ? "Power Save" : "Active";
            bool hookError = telemetry.HookStatus.StartsWith("Error", StringComparison.OrdinalIgnoreCase);
            bool hookDegraded = !hookError && telemetry.HookStatus.IndexOf("degraded", StringComparison.OrdinalIgnoreCase) >= 0;
            _statusDot.BackColor = hookError
                ? Color.Crimson
                : (hookDegraded ? Color.Goldenrod : (isPowerSaving ? Color.Goldenrod : Color.ForestGreen));

            string statusText = $"{modeTag} — {telemetry.RenderFps:F1} FPS | {telemetry.UpdateTps:F1} TPS";
            if (hookError || hookDegraded)
            {
                statusText += $" — {telemetry.HookStatus}";
            }
            _lblStatus.Text = statusText;

            string trayText = $"Terraria FPS: {telemetry.RenderFps:F0} FPS | {telemetry.UpdateTps:F0} TPS";
            _notifyIcon.Text = trayText.Length <= 63 ? trayText : trayText[..63];
        });
    }

    private void OnGameExited()
    {
        BeginInvokeSafe(() =>
        {
            if (_configService.Config.AutoClose)
            {
                ExitApplication();
            }
        });
    }

    private void OpenSettings()
    {
        if (_updating) return;
        var previous = _configService.Channel;
        using var settingsForm = new SettingsForm(_configService, _gameLocator, CheckUpdatesAsync);
        if (settingsForm.ShowDialog(this) == DialogResult.OK)
        {
            SyncUiFromConfig();
            if (previous != _configService.Channel) _ = CheckUpdatesAsync(this);
        }
    }

    private void OpenGameFolder()
    {
        string path = _configService.Config.GamePath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        else
        {
            MessageBox.Show(this, "Game folder not found. Configure Terraria.exe in Settings first.", "Terraria FPS Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void OpenStubLog()
    {
        string logPath = _processService.StubLogPath;
        if (File.Exists(logPath))
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{logPath}\"") { UseShellExecute = true });
        }
        else
        {
            MessageBox.Show(this, "No runtime stub log found yet. Launch Terraria at least once to generate a log.", "Terraria FPS Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void OpenProfilerCsv()
    {
        string csvPath = _processService.ProfilerCsvPath;
        if (!File.Exists(csvPath))
        {
            MessageBox.Show(
                this,
                "No profiler CSV found yet. Enable 'Record performance stats' in Settings → Terraria Engine before launching Terraria to generate profiler.csv.",
                "Terraria FPS Unlocker",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(csvPath) { UseShellExecute = true });
        }
        catch
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{csvPath}\"") { UseShellExecute = true });
        }
    }

    private void ShowAbout()
    {
        using var about = new AboutForm();
        about.ShowDialog(this);
    }

    private void OnConfigSaveFailed(string error)
    {
        if (string.Equals(_lastShownSaveError, error, StringComparison.Ordinal)) return;
        _lastShownSaveError = error;
        BeginInvokeSafe(() =>
        {
            MessageBox.Show(
                this,
                $"Could not save settings to:\n{_configService.ConfigPath}\n\n{error}",
                "Terraria FPS Unlocker — Settings Not Saved",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        });
    }

    private void CopyDiagnostics()
    {
        string report = BuildDiagnosticsReport();
        try
        {
            Clipboard.SetText(report);
            _lblStatus.Text = "Diagnostics copied to clipboard";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not copy diagnostics: {ex.Message}", "Terraria FPS Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string BuildDiagnosticsReport()
    {
        var sb = new StringBuilder();
        Config cfg = _configService.Config;
        TelemetrySnapshot telemetry = _ipcService.LatestTelemetry;

        sb.AppendLine("Terraria FPS Unlocker diagnostics");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Launcher version: {AppVersion.Display}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Config path: {_configService.ConfigPath}");
        sb.AppendLine($"Last save error: {_configService.LastSaveError ?? "none"}");
        sb.AppendLine($"Game path: {cfg.GamePath}");
        if (File.Exists(cfg.GamePath))
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(cfg.GamePath);
                sb.AppendLine($"Game version: {info.FileVersion ?? info.ProductVersion ?? "unknown"}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Game version: (unreadable: {ex.Message})");
            }
        }
        sb.AppendLine($"State: {_processService.State}");
        sb.AppendLine(
            $"Telemetry: connected={telemetry.IsConnected} fps={telemetry.RenderFps:F1} tps={telemetry.UpdateTps:F1} " +
            $"focused={telemetry.IsFocused} menu={telemetry.IsInGameMenu} status={telemetry.HookStatus}");
        sb.AppendLine(
            $"Config: targetFps={cfg.EffectiveConfiguredFps} uncapped={cfg.UncappedFps} " +
            $"powersave={cfg.UsePowerSave}({cfg.PowerSaveFps}) interp={cfg.EnableInterpolation} " +
            $"entities={cfg.InterpolateEntities} gore={cfg.InterpolateGore} frameskipOff={cfg.ForceFrameSkipOff} " +
            $"profiler={cfg.EnableProfiler} tileScratch={cfg.EnableTileScratch} nineSliceBatch={cfg.EnableNineSliceBatch} " +
            $"rtStagger={cfg.EnableRtStagger} rtSlice={cfg.RtSliceCount} gpuLight={cfg.EnableGpuLighting} priority={cfg.Priority}");
        sb.AppendLine($"Stub log: {_processService.StubLogPath}");
        sb.AppendLine($"Profiler CSV: {_processService.ProfilerCsvPath}");
        sb.AppendLine("--- stub log (last 80 lines) ---");
        try
        {
            if (File.Exists(_processService.StubLogPath))
            {
                string[] lines = File.ReadAllLines(_processService.StubLogPath);
                int start = Math.Max(0, lines.Length - 80);
                for (int i = start; i < lines.Length; i++)
                {
                    sb.AppendLine(lines[i]);
                }
            }
            else
            {
                sb.AppendLine("(no stub log yet)");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(could not read stub log: {ex.Message})");
        }

        return sb.ToString();
    }

    private void OnMainFormResize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _notifyIcon.ShowBalloonTip(
                    2000,
                    "Terraria FPS Unlocker",
                    "Minimized to system tray. Double-click the icon to restore.",
                    ToolTipIcon.Info);
            }
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void OnMainFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing && _processService.State != GameRunState.Idle)
        {
            var res = MessageBox.Show(
                this,
                "Terraria is still running. Closing the unlocker will keep Terraria open with its current FPS setting, or you can minimize to the system tray instead.\n\nClose the unlocker anyway?",
                "Terraria FPS Unlocker",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (res == DialogResult.No)
            {
                e.Cancel = true;
                WindowState = FormWindowState.Minimized;
                return;
            }
        }

        _notifyIcon.Visible = false;
    }

    private void ExitApplication()
    {
        if (_updating) return;
        _allowClose = true;
        _notifyIcon.Visible = false;
        Close();
    }

    private void BeginInvokeSafe(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(action);
        }
        catch
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
