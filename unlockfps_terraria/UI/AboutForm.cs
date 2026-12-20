using System.Reflection;

namespace unlockfps_terraria.UI;

public sealed class AboutForm : Form
{
    public AboutForm()
    {
        Text = "About Terraria FPS Unlocker";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(380, 200);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

        Controls.Add(new Label
        {
            Text = $"Terraria FPS Unlocker v{version}",
            Font = new Font("Segoe UI", 11F, FontStyle.Bold, GraphicsUnit.Point),
            Location = new Point(16, 16),
            AutoSize = true
        });

        Controls.Add(new Label
        {
            Text = "Non-destructive runtime FPS unlocker & 60 TPS interpolation launcher for Vanilla Terraria (Steam / GOG).\n\n" +
                   "Launcher architecture inspired by 34736384/genshin-fps-unlock.\n" +
                   "Interpolation & lighting cadence inspired by Yukurotei/TerrariaHighFPS.\n\n" +
                   "License: MIT",
            Location = new Point(16, 48),
            Size = new Size(348, 96)
        });

        var btnOk = new Button
        {
            Text = "OK",
            Location = new Point(286, 158),
            Size = new Size(78, 28),
            DialogResult = DialogResult.OK
        };
        AcceptButton = btnOk;
        Controls.Add(btnOk);
    }
}
