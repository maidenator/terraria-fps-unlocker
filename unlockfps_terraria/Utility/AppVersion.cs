using System.Reflection;

namespace unlockfps_terraria.Utility;

internal static class AppVersion
{
#if EXPERIMENTAL
    public static bool Experimental => true;
#else
    public static bool Experimental => false;
#endif

    public static string Display
    {
        get
        {
            Assembly assembly = typeof(AppVersion).Assembly;
            string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                return informational;
            }

            return assembly.GetName().Version?.ToString(3) ?? "unknown";
        }
    }
}
