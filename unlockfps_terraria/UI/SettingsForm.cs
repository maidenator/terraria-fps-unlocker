using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.UI;

public sealed class SettingsForm : Form
{
    private const int PageLeft = 24;
    private const int PageTop = 96;
    private const int PageWidth = 596;
    private static readonly Color SidebarColor = Color.FromArgb(247, 248, 250);

    private readonly ConfigService _configService;
    private readonly GameLocatorService _gameLocator;
    private readonly Font _brandFont;
    private readonly Font _navTitleFont;
    private readonly Font _navSubFont;
    private readonly Font _pageTitleFont;

    // Navigation
    private readonly ListBox _navList = new();
    private readonly Panel _contentHost = new();

    // Footer
    private readonly Button _btnSave = new();
    private readonly Button _btnCancel = new();
    private readonly Button _btnReset = new();

    // Game & Startup page
    private readonly TextBox _txtGamePath = new();
    private readonly CheckBox _chkAutoStart = new();
    private readonly CheckBox _chkAutoClose = new();
    private readonly CheckBox _chkStartMinimized = new();
    private readonly ComboBox _cmbPriority = new();
    private readonly TextBox _txtExtraArgs = new();

    // Display & Power page
    private readonly CheckBox _chkPopupWindow = new();
    private readonly CheckBox _chkCustomRes = new();
    private readonly NumericUpDown _nudResX = new();
    private readonly NumericUpDown _nudResY = new();
    private readonly NumericUpDown _nudMonitor = new();
    private readonly CheckBox _chkPowerSave = new();
    private readonly NumericUpDown _nudPowerSaveFps = new();

    // Performance page
    private readonly CheckBox _chkEnableInterp = new();
    private readonly CheckBox _chkInterpEntities = new();
    private readonly CheckBox _chkInterpGore = new();
    private readonly CheckBox _chkForceFrameSkipOff = new();
    private readonly CheckBox _chkEnableProfiler = new();
    private readonly CheckBox _chkRtStagger = new();
    private readonly NumericUpDown _nudRtSlice = new();
    private readonly CheckBox _chkGpuLighting = new();
    private readonly CheckBox _chkDxvk = new();

    // Updates page
    private readonly CheckBox _chkUpdates = new();
    private readonly ComboBox _channel = new();
    private readonly Button _btnCheckUpdates = new();

#if EXPERIMENTAL
    // Experimental page
    private readonly CheckBox _chkVSync = new();
    private readonly CheckBox _chkTileScratch = new();
    private readonly CheckBox _chkNineSliceBatch = new();
#endif

    public SettingsForm(ConfigService configService, GameLocatorService gameLocator, Func<Form, Task> checkUpdates)
    {
        _configService = configService;
        _gameLocator = gameLocator;

        Text = "Settings — Terraria FPS Unlocker";
        Icon = AppIconFactory.CreateAppIcon();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(860, 650);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = SystemColors.Window;

        _brandFont = new Font(Font.FontFamily, 10.5F, FontStyle.Bold, GraphicsUnit.Point);
        _navTitleFont = new Font(Font.FontFamily, 9.2F, FontStyle.Regular, GraphicsUnit.Point);
        _navSubFont = new Font(Font.FontFamily, 8F, FontStyle.Regular, GraphicsUnit.Point);
        _pageTitleFont = new Font(Font.FontFamily, 15F, FontStyle.Bold, GraphicsUnit.Point);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 216F));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58F));

        Panel sidebar = BuildSidebar();
        _contentHost.Dock = DockStyle.Fill;
        _contentHost.Margin = new Padding(0);
        _contentHost.BackColor = SystemColors.Window;

        Panel footer = BuildFooter();
        root.Controls.Add(sidebar, 0, 0);
        root.Controls.Add(_contentHost, 1, 0);
        root.Controls.Add(footer, 0, 1);
        root.SetColumnSpan(footer, 2);
        Controls.Add(root);

        BuildPages(checkUpdates);
        _navList.SelectedIndex = 0;
        LoadFromConfig();
    }

    private Panel BuildSidebar()
    {
        var sidebar = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            BackColor = SidebarColor
        };
        sidebar.Paint += (_, e) =>
            e.Graphics.DrawLine(SystemPens.ControlLight, sidebar.Width - 1, 0, sidebar.Width - 1, sidebar.Height);

        var brand = new Label
        {
            Text = "Terraria FPS Unlocker",
            Font = _brandFont,
            AutoSize = true,
            Location = new Point(20, 20),
            UseMnemonic = false
        };
        var version = new Label
        {
            Text = $"v{AppVersion.Display}",
            Font = _navSubFont,
            ForeColor = SystemColors.GrayText,
            AutoSize = true,
            Location = new Point(21, 46),
            UseMnemonic = false
        };

        _navList.DrawMode = DrawMode.OwnerDrawFixed;
        _navList.ItemHeight = 50;
        _navList.BorderStyle = BorderStyle.None;
        _navList.BackColor = SidebarColor;
        _navList.IntegralHeight = false;
        _navList.Location = new Point(8, 82);
        _navList.Size = new Size(200, 500);
        _navList.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _navList.DrawItem += DrawNavItem;
        _navList.SelectedIndexChanged += OnNavSelectionChanged;

        sidebar.Controls.AddRange([brand, version, _navList]);
        return sidebar;
    }

    private Panel BuildFooter()
    {
        var footer = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            BackColor = SystemColors.Control
        };
        footer.Paint += (_, e) =>
            e.Graphics.DrawLine(SystemPens.ControlDark, 0, 0, footer.Width, 0);

        _btnReset.Text = "Reset to Defaults";
        _btnReset.Location = new Point(16, 14);
        _btnReset.Size = new Size(144, 30);
        _btnReset.Click += (_, _) => ResetToDefaults();

        var hint = new Label
        {
            Text = "Reset keeps your game path and update channel.",
            AutoSize = true,
            Location = new Point(172, 22),
            ForeColor = SystemColors.GrayText,
            UseMnemonic = false
        };

        _btnCancel.Text = "Cancel";
        _btnCancel.Location = new Point(656, 14);
        _btnCancel.Size = new Size(90, 30);
        _btnCancel.DialogResult = DialogResult.Cancel;

        _btnSave.Text = "Save";
        _btnSave.Location = new Point(754, 14);
        _btnSave.Size = new Size(90, 30);
        _btnSave.DialogResult = DialogResult.OK;
        _btnSave.Click += (_, _) => SaveAndClose();

        footer.Controls.AddRange([_btnReset, hint, _btnCancel, _btnSave]);
        AcceptButton = _btnSave;
        CancelButton = _btnCancel;
        return footer;
    }

    private void BuildPages(Func<Form, Task> checkUpdates)
    {
        AddNav("Game & Startup", "Terraria path and launch behavior", BuildGamePage());
        AddNav("Display & Power", "Window size and background FPS", BuildDisplayPage());
        AddNav("Performance", "Interpolation and rendering", BuildPerformancePage());
        AddNav("Updates", "Version and release channel", BuildUpdatesPage(checkUpdates));
#if EXPERIMENTAL
        AddNav("Experimental", "Opt-in renderer features", BuildExperimentalPage());
#endif
    }

    private void AddNav(string title, string subtitle, Control page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _navList.Items.Add(new NavItem(title, subtitle, page));
    }

    private void OnNavSelectionChanged(object? sender, EventArgs e)
    {
        if (_navList.SelectedItem is not NavItem item) return;
        _contentHost.SuspendLayout();
        _contentHost.Controls.Clear();
        item.Page.Visible = true;
        _contentHost.Controls.Add(item.Page);
        _contentHost.ResumeLayout();
    }

    private void DrawNavItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _navList.Items.Count) return;
        var item = (NavItem)_navList.Items[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0;

        using (var background = new SolidBrush(selected ? Color.FromArgb(226, 239, 253) : SidebarColor))
            e.Graphics.FillRectangle(background, e.Bounds);

        if (selected)
        {
            using var accent = new SolidBrush(Color.FromArgb(0, 95, 184));
            e.Graphics.FillRectangle(accent, e.Bounds.X, e.Bounds.Y + 7, 3, e.Bounds.Height - 14);
        }

        var titleRect = new Rectangle(e.Bounds.X + 15, e.Bounds.Y + 6, e.Bounds.Width - 21, 18);
        var subtitleRect = new Rectangle(e.Bounds.X + 15, e.Bounds.Y + 25, e.Bounds.Width - 21, 16);
        Color titleColor = selected ? Color.FromArgb(0, 64, 128) : Color.FromArgb(30, 30, 30);
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                                      TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

        TextRenderer.DrawText(e.Graphics, item.Title, _navTitleFont, titleRect, titleColor, flags);
        TextRenderer.DrawText(e.Graphics, item.Subtitle, _navSubFont, subtitleRect, Color.FromArgb(100, 100, 100), flags);
    }

    private Panel CreatePage(string title, string subtitle)
    {
        var page = new Panel
        {
            AutoScroll = true,
            BackColor = SystemColors.Window
        };
        var titleLabel = new Label
        {
            Text = title,
            Font = _pageTitleFont,
            Location = new Point(PageLeft, 16),
            AutoSize = true,
            UseMnemonic = false
        };
        var subtitleLabel = new Label
        {
            Text = subtitle,
            Location = new Point(PageLeft, 48),
            Size = new Size(PageWidth, 38),
            ForeColor = SystemColors.GrayText,
            UseMnemonic = false
        };
        page.Controls.AddRange([titleLabel, subtitleLabel]);
        return page;
    }

    private static GroupBox CreateGroup(string title, int y, int height)
    {
        return new GroupBox
        {
            Text = title,
            Location = new Point(PageLeft, y),
            Size = new Size(PageWidth, height)
        };
    }

    private static void AddHelp(Control parent, string text, int x, int y, int width, int height = 20)
    {
        parent.Controls.Add(new Label
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, height),
            ForeColor = SystemColors.GrayText,
            UseMnemonic = false
        });
    }

    private Panel BuildGamePage()
    {
        Panel page = CreatePage(
            "Game & Startup",
            "Choose your Terraria installation and how the launcher behaves when it starts and when the game exits.");

        GroupBox install = CreateGroup("Terraria installation", PageTop, 88);
        _txtGamePath.Location = new Point(14, 24);
        _txtGamePath.Size = new Size(396, 23);
        _txtGamePath.AccessibleName = "Terraria.exe path";
        var btnBrowse = new Button { Text = "Browse...", Location = new Point(416, 23), Size = new Size(72, 25) };
        btnBrowse.Click += (_, _) => BrowseForGame();
        var btnDetect = new Button { Text = "Auto-Detect", Location = new Point(496, 23), Size = new Size(88, 25) };
        btnDetect.Click += (_, _) => AutoDetectGame();
        install.Controls.AddRange([_txtGamePath, btnBrowse, btnDetect]);
        AddHelp(install, "Terraria.exe from Steam or GOG. Game files are never modified.", 14, 54, 568);
        page.Controls.Add(install);

        GroupBox startup = CreateGroup("Startup and process behavior", 196, 178);
        _chkAutoStart.Text = "Start Terraria automatically when this launcher opens";
        _chkAutoStart.Location = new Point(14, 24);
        _chkAutoStart.AutoSize = true;
        _chkStartMinimized.Text = "Start the launcher minimized to the system tray";
        _chkStartMinimized.Location = new Point(14, 50);
        _chkStartMinimized.AutoSize = true;
        _chkAutoClose.Text = "Close the launcher when Terraria exits";
        _chkAutoClose.Location = new Point(14, 76);
        _chkAutoClose.AutoSize = true;
        startup.Controls.AddRange([_chkAutoStart, _chkStartMinimized, _chkAutoClose]);
        AddHelp(startup, "Startup options are read the next time the launcher opens.", 34, 102, 548);

        var lblPriority = new Label { Text = "Process priority:", Location = new Point(14, 136), AutoSize = true };
        _cmbPriority.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbPriority.Location = new Point(120, 133);
        _cmbPriority.Size = new Size(180, 23);
        _cmbPriority.Items.AddRange(["Realtime", "High", "Above Normal", "Normal", "Below Normal", "Idle"]);
        startup.Controls.AddRange([lblPriority, _cmbPriority]);
        AddHelp(startup, "Applies immediately while Terraria is running.", 310, 136, 270);
        page.Controls.Add(startup);

        GroupBox advanced = CreateGroup("Advanced launch options", 386, 100);
        var lblArgs = new Label { Text = "Extra launch arguments:", Location = new Point(14, 26), AutoSize = true };
        _txtExtraArgs.Location = new Point(160, 23);
        _txtExtraArgs.Size = new Size(422, 23);
        _txtExtraArgs.PlaceholderText = "e.g. -skipintro";
        _txtExtraArgs.AccessibleName = "Extra launch arguments";
        advanced.Controls.AddRange([lblArgs, _txtExtraArgs]);
        AddHelp(advanced, "Optional arguments passed directly to Terraria. Changes apply the next time the game starts.", 14, 54, 568, 34);
        page.Controls.Add(advanced);

        return page;
    }

    private Panel BuildDisplayPage()
    {
        Panel page = CreatePage(
            "Display & Power",
            "Control Terraria's window when it opens and lower the frame rate while the game is in the background.");

        GroupBox window = CreateGroup("Window on launch", PageTop, 166);
        _chkPopupWindow.Text = "Use a borderless popup window";
        _chkPopupWindow.Location = new Point(14, 24);
        _chkPopupWindow.AutoSize = true;
        _chkPopupWindow.CheckedChanged += (_, _) => UpdateEnabledStates();
        _chkCustomRes.Text = "Use a custom window size";
        _chkCustomRes.Location = new Point(14, 52);
        _chkCustomRes.AutoSize = true;
        _chkCustomRes.CheckedChanged += (_, _) => UpdateEnabledStates();
        window.Controls.AddRange([_chkPopupWindow, _chkCustomRes]);

        _nudResX.Minimum = 800;
        _nudResX.Maximum = 7680;
        _nudResX.Location = new Point(34, 80);
        _nudResX.Size = new Size(80, 23);
        _nudResX.AccessibleName = "Custom width";
        var lblTimes = new Label { Text = "×", Location = new Point(120, 83), AutoSize = true, UseMnemonic = false };
        _nudResY.Minimum = 600;
        _nudResY.Maximum = 4320;
        _nudResY.Location = new Point(140, 80);
        _nudResY.Size = new Size(80, 23);
        _nudResY.AccessibleName = "Custom height";
        var lblMonitor = new Label { Text = "Monitor:", Location = new Point(250, 83), AutoSize = true };
        _nudMonitor.Minimum = 1;
        _nudMonitor.Maximum = Math.Max(1, Screen.AllScreens.Length);
        _nudMonitor.Location = new Point(306, 80);
        _nudMonitor.Size = new Size(60, 23);
        _nudMonitor.AccessibleName = "Target monitor number";
        window.Controls.AddRange([_nudResX, lblTimes, _nudResY, lblMonitor, _nudMonitor]);
        AddHelp(window, "Applied when Terraria opens; restart the game to apply changes. Monitor chooses which display to use.", 14, 118, 568, 34);
        page.Controls.Add(window);

        GroupBox power = CreateGroup("Background power saving", 274, 124);
        _chkPowerSave.Text = "Lower FPS when Terraria is in the background";
        _chkPowerSave.Location = new Point(14, 24);
        _chkPowerSave.AutoSize = true;
        _chkPowerSave.CheckedChanged += (_, _) => UpdateEnabledStates();
        var lblPowerFps = new Label { Text = "Background FPS limit:", Location = new Point(34, 58), AutoSize = true };
        _nudPowerSaveFps.Minimum = 10;
        _nudPowerSaveFps.Maximum = 120;
        _nudPowerSaveFps.Location = new Point(166, 55);
        _nudPowerSaveFps.Size = new Size(72, 23);
        _nudPowerSaveFps.AccessibleName = "Background FPS limit";
        power.Controls.AddRange([_chkPowerSave, lblPowerFps, _nudPowerSaveFps]);
        AddHelp(power, "Used only when Terraria is not the active window. Applies immediately while playing.", 34, 86, 548);
        page.Controls.Add(power);

        string note = AppVersion.Experimental
            ? "Terraria's built-in VSync can still cap the frame rate at your monitor's refresh rate. You can turn it off on the Experimental page (restart required)."
            : "Terraria's built-in VSync can still cap the frame rate at your monitor's refresh rate.";
        AddHelp(page, note, PageLeft, 414, PageWidth, 40);

        return page;
    }

    private Panel BuildPerformancePage()
    {
        Panel page = CreatePage(
            "Performance",
            "Smooth motion above 60 FPS and reduce rendering hitches. Options that need launch-time setup or a restart say so below.");

        GroupBox smooth = CreateGroup("Smooth motion (above 60 FPS)", PageTop, 152);
        _chkEnableInterp.Text = "Smooth motion above 60 FPS (interpolation)";
        _chkEnableInterp.Location = new Point(14, 24);
        _chkEnableInterp.AutoSize = true;
        _chkEnableInterp.CheckedChanged += (_, _) => UpdateEnabledStates();
        _chkInterpEntities.Text = "Smooth players, enemies, projectiles, items, and particles";
        _chkInterpEntities.Location = new Point(34, 84);
        _chkInterpEntities.AutoSize = true;
        _chkInterpGore.Text = "Smooth gore and debris";
        _chkInterpGore.Location = new Point(34, 110);
        _chkInterpGore.AutoSize = true;
        smooth.Controls.AddRange([_chkEnableInterp, _chkInterpEntities, _chkInterpGore]);
        AddHelp(smooth, "Game physics still run at 60 updates/sec; this smooths movement between frames so high refresh rates feel fluid. Applies immediately.", 34, 46, 548, 32);
        page.Controls.Add(smooth);

        GroupBox pacing = CreateGroup("Performance & stutter reduction", 260, 364);
        _chkForceFrameSkipOff.Text = "Keep Terraria's Frame Skip turned off (recommended)";
        _chkForceFrameSkipOff.Location = new Point(14, 24);
        _chkForceFrameSkipOff.AutoSize = true;
        pacing.Controls.Add(_chkForceFrameSkipOff);
        AddHelp(pacing, "Prevents Terraria's built-in 60 FPS frame skipper from fighting the unlocker. Applies immediately.", 34, 46, 548);

        _chkRtStagger.Text = "Reduce stutter while moving (spread world redraws)";
        _chkRtStagger.Location = new Point(14, 76);
        _chkRtStagger.AutoSize = true;
        _chkRtStagger.CheckedChanged += (_, _) => UpdateEnabledStates();
        pacing.Controls.Add(_chkRtStagger);
        AddHelp(pacing, "Spreads heavy block and wall redraws across multiple frames instead of stalling one frame. Turn on before launching Terraria.", 34, 98, 548, 34);

        var lblSlice = new Label { Text = "World redraw spread:", Location = new Point(34, 137), AutoSize = true };
        _nudRtSlice.Minimum = 0;
        _nudRtSlice.Maximum = 16;
        _nudRtSlice.Location = new Point(176, 134);
        _nudRtSlice.Size = new Size(56, 23);
        _nudRtSlice.AccessibleName = "World redraw spread frames";
        var lblSliceHint = new Label
        {
            Text = "0 = instant, 4 = smoothest (recommended)",
            Location = new Point(240, 137),
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            UseMnemonic = false
        };
        pacing.Controls.AddRange([lblSlice, _nudRtSlice, lblSliceHint]);

        _chkGpuLighting.Text = "Hardware-accelerated lighting (Color lighting mode)";
        _chkGpuLighting.Location = new Point(14, 170);
        _chkGpuLighting.AutoSize = true;
        pacing.Controls.Add(_chkGpuLighting);
        AddHelp(pacing, "Moves dynamic lighting (torches, weapons, projectiles) from CPU to GPU for big FPS gains. Restart Terraria to apply.", 34, 192, 548, 32);

        _chkDxvk.Text = "Use Vulkan renderer via DXVK (optional; restart Terraria)";
        _chkDxvk.Location = new Point(14, 234);
        _chkDxvk.AutoSize = true;
        pacing.Controls.Add(_chkDxvk);
        AddHelp(pacing, @"Can boost FPS on some AMD/Intel GPUs (requires Vulkan). Copy official DXVK x32/d3d9.dll to %LocalAppData%\TerrariaFpsUnlocker\dxvk\d3d9.dll", 34, 256, 548, 34);

        _chkEnableProfiler.Text = "Record performance stats (for troubleshooting)";
        _chkEnableProfiler.Location = new Point(14, 298);
        _chkEnableProfiler.AutoSize = true;
        pacing.Controls.Add(_chkEnableProfiler);
        AddHelp(pacing, "Saves frame timing details to profiler.csv and stub.log. Turn on before launching Terraria.", 34, 320, 548, 34);
        page.Controls.Add(pacing);

        return page;
    }

    private Panel BuildUpdatesPage(Func<Form, Task> checkUpdates)
    {
        Panel page = CreatePage(
            "Updates",
            "Choose when the launcher checks for new versions and which release channel to follow.");

        GroupBox automatic = CreateGroup("Automatic checks", PageTop, 92);
        _chkUpdates.Text = "Check for updates when the launcher starts";
        _chkUpdates.Location = new Point(14, 24);
        _chkUpdates.AutoSize = true;
        automatic.Controls.Add(_chkUpdates);
        AddHelp(automatic, "Published builds only. Nothing installs without your confirmation.", 34, 48, 548, 30);
        page.Controls.Add(automatic);

        GroupBox channelGroup = CreateGroup("Release channel", 200, 222);
        var lblVersion = new Label
        {
            Text = $"Installed version: v{AppVersion.Display}",
            Location = new Point(14, 24),
            AutoSize = true,
            UseMnemonic = false
        };
        var lblChannel = new Label { Text = "Release channel:", Location = new Point(14, 58), AutoSize = true };
        _channel.DropDownStyle = ComboBoxStyle.DropDownList;
        _channel.Location = new Point(14, 80);
        _channel.Size = new Size(280, 23);
        _channel.AccessibleName = "Release channel";
        _channel.Items.AddRange(["Stable (recommended)", "Experimental + stable"]);
        _channel.SelectedIndex = (int)_configService.Channel;
        var lblHint = new Label
        {
            Text = "Switching channels checks for a matching release; nothing installs until you confirm. Stable and Experimental keep separate settings profiles.",
            Location = new Point(14, 116),
            Size = new Size(568, 48),
            ForeColor = SystemColors.GrayText,
            UseMnemonic = false
        };
        _btnCheckUpdates.Text = "Check for Updates";
        _btnCheckUpdates.Location = new Point(14, 176);
        _btnCheckUpdates.Size = new Size(210, 30);

        _channel.SelectedIndexChanged += (_, _) =>
            _btnCheckUpdates.Text = _channel.SelectedIndex == (int)_configService.Channel
                ? "Check for Updates"
                : "Save and Check for Updates";
        _btnCheckUpdates.Click += async (_, _) =>
        {
            if (_channel.SelectedIndex != (int)_configService.Channel)
            {
                _btnSave.PerformClick();
                return;
            }

            _btnCheckUpdates.Enabled = false;
            try
            {
                await checkUpdates(this);
            }
            finally
            {
                if (!IsDisposed) _btnCheckUpdates.Enabled = true;
            }
        };

        channelGroup.Controls.AddRange([lblVersion, lblChannel, _channel, lblHint, _btnCheckUpdates]);
        page.Controls.Add(channelGroup);

        return page;
    }

#if EXPERIMENTAL
    private Panel BuildExperimentalPage()
    {
        Panel page = CreatePage(
            "Experimental",
            "Opt-in rendering features under active testing. They may cause visual glitches or lower performance.");

        GroupBox experiments = CreateGroup("Experimental options", PageTop, 226);
        _chkVSync.Text = "Use VSync (match monitor refresh rate)";
        _chkVSync.Location = new Point(14, 24);
        _chkVSync.AutoSize = true;
        experiments.Controls.Add(_chkVSync);
        AddHelp(experiments, "On by default to prevent screen tearing. Turn off and restart Terraria to unlock FPS above your monitor's refresh rate.", 34, 46, 548, 32);

        _chkTileScratch.Text = "Reduce memory stutter during world redraws (Color lighting)";
        _chkTileScratch.Location = new Point(14, 90);
        _chkTileScratch.AutoSize = true;
        experiments.Controls.Add(_chkTileScratch);
        AddHelp(experiments, "Reuses temporary memory when drawing tiles to cut micro-stutters. Applies immediately while Color lighting is active.", 34, 112, 548, 30);

        _chkNineSliceBatch.Text = "Faster framed block drawing (Color lighting)";
        _chkNineSliceBatch.Location = new Point(14, 154);
        _chkNineSliceBatch.AutoSize = true;
        experiments.Controls.Add(_chkNineSliceBatch);
        AddHelp(experiments, "Groups similar framed tiles together when drawing. Applies immediately while Color lighting is active.", 34, 176, 548, 30);
        page.Controls.Add(experiments);

        var resetExperimental = new Button
        {
            Text = "Reset Experimental Options",
            Location = new Point(PageLeft, 338),
            Size = new Size(184, 30)
        };
        resetExperimental.Click += (_, _) =>
        {
            _chkTileScratch.Checked = _chkNineSliceBatch.Checked = false;
            _chkVSync.Checked = true;
        };
        page.Controls.Add(resetExperimental);
        AddHelp(page, "Turns VSync back on and disables both rendering experiments.", PageLeft + 200, 345, 396);
        AddHelp(page, "Experimental settings use a separate profile from Stable settings. Click Save to keep changes.", PageLeft, 382, PageWidth);

        return page;
    }
#endif

    private void LoadFromConfig()
    {
        ApplyConfigToControls(_configService.Config);
    }

    private void ApplyConfigToControls(Config cfg)
    {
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

        _chkEnableInterp.Checked = cfg.EnableInterpolation;
        _chkInterpEntities.Checked = cfg.InterpolateEntities;
        _chkInterpGore.Checked = cfg.InterpolateGore;
        _chkForceFrameSkipOff.Checked = cfg.ForceFrameSkipOff;
        _chkEnableProfiler.Checked = cfg.EnableProfiler;
        _chkRtStagger.Checked = cfg.EnableRtStagger;
        _nudRtSlice.Value = Math.Clamp(cfg.RtSliceCount, (int)_nudRtSlice.Minimum, (int)_nudRtSlice.Maximum);
        _chkGpuLighting.Checked = cfg.EnableGpuLighting;
        _chkDxvk.Checked = cfg.EnableDxvk;
#if EXPERIMENTAL
        _chkVSync.Checked = !cfg.DisableVSync;
        _chkTileScratch.Checked = cfg.EnableTileScratch;
        _chkNineSliceBatch.Checked = cfg.EnableNineSliceBatch;
#endif

        UpdateEnabledStates();
    }

    private void ResetToDefaults()
    {
        // Keep the current game path and the update channel; reset every option shown in this dialog.
        var defaults = new Config { GamePath = _txtGamePath.Text };
        ApplyConfigToControls(defaults);
    }

    private void UpdateEnabledStates()
    {
        bool customRes = _chkCustomRes.Checked;
        _nudResX.Enabled = customRes;
        _nudResY.Enabled = customRes;
        _nudMonitor.Enabled = customRes || _chkPopupWindow.Checked;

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

            cfg.EnableInterpolation = _chkEnableInterp.Checked;
            cfg.InterpolateEntities = _chkInterpEntities.Checked;
            cfg.InterpolateGore = _chkInterpGore.Checked;
            cfg.ForceFrameSkipOff = _chkForceFrameSkipOff.Checked;
            cfg.EnableProfiler = _chkEnableProfiler.Checked;
            cfg.EnableRtStagger = _chkRtStagger.Checked;
            cfg.RtSliceCount = (int)_nudRtSlice.Value;
            cfg.EnableGpuLighting = _chkGpuLighting.Checked;
            cfg.EnableDxvk = _chkDxvk.Checked;
#if EXPERIMENTAL
            cfg.DisableVSync = !_chkVSync.Checked;
            cfg.EnableTileScratch = _chkTileScratch.Checked;
            cfg.EnableNineSliceBatch = _chkNineSliceBatch.Checked;
#endif
        });
    }

    private sealed class NavItem(string title, string subtitle, Control page)
    {
        public string Title { get; } = title;
        public string Subtitle { get; } = subtitle;
        public Control Page { get; } = page;
    }
}
