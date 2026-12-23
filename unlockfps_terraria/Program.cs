using Microsoft.Extensions.DependencyInjection;
using unlockfps_terraria.Services;
using unlockfps_terraria.UI;

namespace unlockfps_terraria;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\TerrariaFpsUnlocker_SingleInstance";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.FirstOrDefault() == "--apply-update")
        {
            UpdateInstaller.Apply(args);
            return;
        }

        using var mutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "Another instance of Terraria FPS Unlocker is already running (check your system tray).",
                "Terraria FPS Unlocker",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        DarkTheme.EnableProcessDarkMode();
        ApplicationConfiguration.Initialize();

        var services = new ServiceCollection();
        services.AddSingleton<ConfigService>();
        services.AddSingleton<GameLocatorService>();
        services.AddSingleton<IpcService>();
        services.AddSingleton<ProcessService>();
        services.AddSingleton<UpdateService>();
        services.AddTransient<MainForm>();

        using ServiceProvider provider = services.BuildServiceProvider();

        try
        {
            var mainForm = provider.GetRequiredService<MainForm>();
            mainForm.Shown += (_, _) => mainForm.OnLauncherShown(UpdateInstaller.ConfirmStartup(args));
            Application.Run(mainForm);
        }
        finally
        {
            GC.KeepAlive(mutex);
        }
    }
}
