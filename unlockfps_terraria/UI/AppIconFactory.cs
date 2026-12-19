using System.Reflection;

namespace unlockfps_terraria.UI;

internal static class AppIconFactory
{
    private const string IconResourceName = "unlockfps_terraria.Resources.app.ico";

    public static Icon CreateAppIcon()
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(IconResourceName);
            if (stream != null)
            {
                return new Icon(stream);
            }
        }
        catch
        {
        }

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                Icon? associated = Icon.ExtractAssociatedIcon(exePath);
                if (associated != null) return associated;
            }
        }
        catch
        {
        }

        return (Icon)SystemIcons.Application.Clone();
    }
}
