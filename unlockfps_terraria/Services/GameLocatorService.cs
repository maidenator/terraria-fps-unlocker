using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace unlockfps_terraria.Services;

public sealed class GameLocatorService
{
    private static readonly Regex SteamLibraryPathRegex = new("\"path\"\\s+\"([^\"]+)\"", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public string? FindTerrariaExecutable()
    {
        foreach (string candidate in EnumerateCandidatePaths())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
            }
        }

        return null;
    }

    public static bool IsValidGamePath(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
               && File.Exists(path)
               && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateCandidatePaths()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Steam installation & all Steam library folders (libraryfolders.vdf)
        foreach (string steamRoot in GetSteamRoots())
        {
            string defaultCandidate = Path.Combine(steamRoot, "steamapps", "common", "Terraria", "Terraria.exe");
            if (seen.Add(defaultCandidate)) yield return defaultCandidate;

            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                foreach (string libRoot in ParseSteamLibraryFolders(vdfPath))
                {
                    string libCandidate = Path.Combine(libRoot, "steamapps", "common", "Terraria", "Terraria.exe");
                    if (seen.Add(libCandidate)) yield return libCandidate;
                }
            }
        }

        // 2. GOG Galaxy registry entry (Terraria GOG ID: 1207665503)
        foreach (string gogDir in GetGogInstallDirs())
        {
            string gogCandidate = Path.Combine(gogDir, "Terraria.exe");
            if (seen.Add(gogCandidate)) yield return gogCandidate;
        }

        // 3. Common fallback locations across drives
        string[] relativeFallbacks =
        [
            @"Program Files (x86)\Steam\steamapps\common\Terraria\Terraria.exe",
            @"Program Files\Steam\steamapps\common\Terraria\Terraria.exe",
            @"SteamLibrary\steamapps\common\Terraria\Terraria.exe",
            @"Games\Steam\steamapps\common\Terraria\Terraria.exe",
            @"Games\Terraria\Terraria.exe",
            @"GOG Games\Terraria\Terraria.exe"
        ];

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;

            foreach (string rel in relativeFallbacks)
            {
                string candidate = Path.Combine(drive.RootDirectory.FullName, rel);
                if (seen.Add(candidate)) yield return candidate;
            }
        }
    }

    private static IEnumerable<string> GetSteamRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        TryReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", roots);
        TryReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath", roots);
        TryReadRegistryString(Registry.CurrentUser, @"SOFTWARE\Valve\Steam", "SteamPath", roots);

        return roots;
    }

    private static IEnumerable<string> GetGogInstallDirs()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        TryReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\GOG.com\Games\1207665503", "path", dirs);
        TryReadRegistryString(Registry.LocalMachine, @"SOFTWARE\GOG.com\Games\1207665503", "path", dirs);

        return dirs;
    }

    private static void TryReadRegistryString(RegistryKey root, string subKey, string valueName, HashSet<string> target)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(subKey);
            string? val = key?.GetValue(valueName) as string;
            if (!string.IsNullOrWhiteSpace(val))
            {
                target.Add(val.Replace('/', Path.DirectorySeparatorChar));
            }
        }
        catch
        {
        }
    }

    private static IEnumerable<string> ParseSteamLibraryFolders(string vdfPath)
    {
        try
        {
            return ParseSteamLibraryFoldersContent(File.ReadAllText(vdfPath));
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    internal static IReadOnlyList<string> ParseSteamLibraryFoldersContent(string text)
    {
        var results = new List<string>();
        if (string.IsNullOrEmpty(text)) return results;

        foreach (Match match in SteamLibraryPathRegex.Matches(text))
        {
            if (match.Groups.Count > 1)
            {
                string raw = match.Groups[1].Value.Replace(@"\\", @"\");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    results.Add(raw);
                }
            }
        }
        return results;
    }
}
