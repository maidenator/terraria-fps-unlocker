using System.Diagnostics;
using unlockfps_terraria.Services;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.UI;

internal sealed class UpdateForm : Form
{
    private readonly CancellationTokenSource _cancel = new();
    private bool _downloading;
    private bool _installing;

    public UpdateForm(UpdateInfo update, UpdateService service, Func<bool> canInstall)
    {
        Text = "Terraria FPS Unlocker — Update Available";
        Icon = AppIconFactory.CreateAppIcon();
        Font = new Font("Segoe UI", 9F);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(456, 330);
        var versions = new Label { Text = $"Installed: v{AppVersion.Display}     Available: {update.Tag}", AutoSize = true, Location = new(16, 16) };
        var notes = new TextBox { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
            Text = update.Notes.ReplaceLineEndings(), Location = new(16, 44), Size = new(424, 154), TabStop = false };
        var status = new Label { Text = "The launcher will restart. Your saved settings will be kept.", Location = new(16, 212), Size = new(424, 36) };
        var bar = new ProgressBar { Location = new(16, 249), Size = new(424, 16), Visible = false };
        var release = new Button { Text = "View Release", Location = new(16, 285), Size = new(108, 30) };
        var cancel = new Button { Text = "Not Now", Location = new(220, 285), Size = new(100, 30) };
        var install = new Button { Text = "Update Now", Location = new(330, 285), Size = new(110, 30) };
        if (update.ReturnToStable)
        {
            Text = "Return to Stable";
            status.Text = "Replace the experimental build with this stable version, even if older? Your stable settings will be restored.";
            install.Text = "Return to Stable";
        }
        Controls.AddRange([versions, notes, status, bar, release, cancel, install]);
        DarkTheme.Apply(this);
        CancelButton = cancel;
        ActiveControl = cancel;
        cancel.Click += (_, _) => Close();
        release.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(update.ReleaseUrl) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show(this, update.ReleaseUrl); }
        };
        FormClosing += (_, e) =>
        {
            if (!_downloading) return;
            e.Cancel = true;
            if (!_installing) _cancel.Cancel();
        };
        FormClosed += (_, _) => _cancel.Dispose();
        if (!UpdateInstaller.IsPublished)
        {
            install.Enabled = false;
            status.Text = "Development builds cannot self-update. Use View Release to download manually.";
        }
        install.Click += async (_, _) =>
        {
            _downloading = true;
            install.Enabled = false;
            cancel.Text = "Cancel";
            bar.Visible = true;
            status.Text = $"Downloading {update.Tag}…";
            var progress = new Progress<long>(bytes =>
            {
                if (!_downloading || _installing) return;
                bar.Value = (int)(100 * bytes / update.Size);
                status.Text = bytes == update.Size ? "Verifying SHA-256…" :
                    $"Downloading {update.Tag}…  {bar.Value}%  ({bytes / 1048576d:F1} / {update.Size / 1048576d:F1} MB)";
            });
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                await UpdateInstaller.PrepareAsync(service, update, progress, timeout.Token, () =>
                {
                    if (!canInstall()) throw new IOException("Close Terraria before updating.");
                    _installing = true;
                    cancel.Enabled = false;
                    status.Text = "Installing update and restarting…";
                });
                _downloading = false;
                DialogResult = DialogResult.OK;
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
            {
                _downloading = false;
                Close();
            }
            catch (Exception ex)
            {
                _downloading = _installing = false;
                bar.Visible = false;
                status.Text = "Update failed. You can retry or download manually via View Release.";
                cancel.Text = "Not Now";
                cancel.Enabled = install.Enabled = true;
                MessageBox.Show(this, ex.Message, "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
    }
}
