using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.Services;

internal sealed record DxvkReleaseInfo(string Tag, string AssetName, long Size)
{
    private const string Repo = "https://github.com/doitsujin/dxvk/releases/";
    public string DownloadUrl => Repo + "download/" + Tag + "/" + AssetName;
}

/// <summary>
/// On-demand downloader for official DXVK releases from doitsujin/dxvk on GitHub.
/// Downloads the release .tar.gz, extracts only x32/d3d9.dll in memory via .NET 8's built-in
/// GZipStream + TarReader, validates it with ProcessService.IsValidDxvkDll, and writes it
/// atomically to %LocalAppData%\TerrariaFpsUnlocker\dxvk\d3d9.dll.
/// </summary>
internal sealed class DxvkInstallerService
{
    private const string LatestApi = "https://api.github.com/repos/doitsujin/dxvk/releases/latest";
    private const long MaxMetadataBytes = 1024 * 1024;
    private const long MaxArchiveBytes = 50 * 1024 * 1024;
    private const long MaxDllBytes = 32 * 1024 * 1024;

    private static readonly Regex ValidTagRegex = new(@"\Av[0-9]+\.[0-9]+(?:\.[0-9]+)?\z", RegexOptions.Compiled);
    private static readonly Regex ValidArchiveNameRegex = new(@"\Adxvk-[0-9]+\.[0-9]+(?:\.[0-9]+)?\.tar\.gz\z", RegexOptions.Compiled);

    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly HttpClient _http;

    public DxvkInstallerService() : this(SharedClient) { }
    internal DxvkInstallerService(HttpClient http) => _http = http;

    public static string GetDxvkPath(ConfigService configService)
    {
        string dataDir = Path.GetDirectoryName(configService.ConfigPath)!;
        return ProcessService.GetDxvkSourcePath(dataDir);
    }

    public static bool IsInstalled(string dxvkPath) => File.Exists(dxvkPath);

    /// <summary>
    /// Ensures DXVK x32/d3d9.dll is present, prompting the user to download the latest official
    /// release from doitsujin/dxvk on GitHub if missing. Returns true when ready to enable.
    /// </summary>
    public static async Task<bool> EnsureInstalledInteractiveAsync(
        Form owner,
        ConfigService configService,
        IProgress<string>? status = null)
    {
        string targetPath = GetDxvkPath(configService);
        if (IsInstalled(targetPath))
        {
            return true;
        }

        var choice = MessageBox.Show(
            owner,
            "DXVK (d3d9.dll) is not installed yet.\n\n" +
            "Download the latest official release from GitHub (doitsujin/dxvk) now?\n\n" +
            "Note: Use Borderless Window in Terraria's video settings when DXVK is enabled.",
            "Download DXVK",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (choice != DialogResult.Yes)
        {
            return false;
        }

        Cursor prevCursor = owner.Cursor;
        owner.Cursor = Cursors.WaitCursor;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var installer = new DxvkInstallerService();
            string tag = await installer.DownloadAndInstallAsync(targetPath, status, cts.Token);
            if (!owner.IsDisposed)
            {
                MessageBox.Show(
                    owner,
                    $"DXVK {tag} has been installed.\n\nUse Borderless Window in Terraria's video settings and restart Terraria to apply.",
                    "DXVK Installed",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!owner.IsDisposed)
            {
                MessageBox.Show(
                    owner,
                    $"Could not download DXVK: {ex.Message}\n\nYou can also place official x32/d3d9.dll manually in:\n{Path.GetDirectoryName(targetPath)}",
                    "DXVK Download Failed",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            return false;
        }
        finally
        {
            if (!owner.IsDisposed)
            {
                owner.Cursor = prevCursor;
            }
        }
    }

    internal static DxvkReleaseInfo ParseLatestRelease(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean())
            throw new InvalidDataException("Latest DXVK release is a draft.");
        if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
            throw new InvalidDataException("Latest DXVK release is a prerelease.");

        string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        if (!ValidTagRegex.IsMatch(tag))
            throw new InvalidDataException($"Unexpected DXVK release tag '{tag}'.");

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("DXVK release metadata contains no assets.");

        foreach (var asset in assets.EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? string.Empty;
            if (!ValidArchiveNameRegex.IsMatch(name)) continue;

            long size = asset.GetProperty("size").GetInt64();
            if (size is <= 0 or > MaxArchiveBytes)
                throw new InvalidDataException($"Unexpected DXVK archive size ({size} bytes).");

            return new DxvkReleaseInfo(tag, name, size);
        }

        throw new InvalidDataException($"No official dxvk-*.tar.gz archive found in release '{tag}'.");
    }

    internal static byte[] ExtractX32D3d9FromTarGz(Stream tarGzStream)
    {
        using var gzip = new GZipStream(tarGzStream, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new TarReader(gzip, leaveOpen: false);

        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) != null)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;

            string normalized = entry.Name.Replace('\\', '/');
            if (!normalized.EndsWith("/x32/d3d9.dll", StringComparison.OrdinalIgnoreCase) &&
                !normalized.Equals("x32/d3d9.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.Length is <= 0 or > MaxDllBytes || entry.DataStream == null)
                throw new InvalidDataException($"Invalid x32/d3d9.dll entry size ({entry.Length} bytes) in DXVK archive.");

            using var ms = new MemoryStream((int)entry.Length);
            CopyBounded(entry.DataStream, ms, MaxDllBytes);
            byte[] dll = ms.ToArray();

            if (!ProcessService.IsValidDxvkDll(dll))
                throw new InvalidDataException("Extracted x32/d3d9.dll failed 32-bit Direct3D 9 PE validation.");

            return dll;
        }

        throw new InvalidDataException("Could not find x32/d3d9.dll inside the DXVK archive.");
    }

    public async Task<string> DownloadAndInstallAsync(
        string targetPath,
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        status?.Report("Checking latest official DXVK release...");
        byte[] metadata = await ReadBytesWithSafeRedirectsAsync(LatestApi, MaxMetadataBytes, ct).ConfigureAwait(false);
        DxvkReleaseInfo release = ParseLatestRelease(metadata);

        status?.Report($"Downloading DXVK {release.Tag} ({release.Size / (1024.0 * 1024.0):F1} MB)...");
        byte[] archive = await ReadBytesWithSafeRedirectsAsync(release.DownloadUrl, MaxArchiveBytes, ct).ConfigureAwait(false);

        status?.Report("Extracting and validating x32/d3d9.dll...");
        byte[] dll;
        using (var ms = new MemoryStream(archive, writable: false))
        {
            dll = ExtractX32D3d9FromTarGz(ms);
        }

        string dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        string tempPath = targetPath + ".tmp";
        File.WriteAllBytes(tempPath, dll);
        File.Move(tempPath, targetPath, overwrite: true);

        return release.Tag;
    }

    private async Task<byte[]> ReadBytesWithSafeRedirectsAsync(string url, long maxBytes, CancellationToken ct)
    {
        Uri current = new(url);
        for (int hop = 0; hop < 5; hop++)
        {
            if (!IsAllowedDownloadUri(current))
                throw new InvalidDataException($"Refusing to download from unexpected host '{current.Host}'.");

            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("terraria-fps-unlocker", FormatUserAgentVersion(AppVersion.Display)));
            if (current.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                Uri? location = resp.Headers.Location;
                if (location == null) throw new InvalidDataException("Redirect response missing Location header.");
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes)
                throw new InvalidDataException($"Download size ({cl} bytes) exceeds limit.");

            using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            await CopyBoundedAsync(stream, ms, maxBytes, ct).ConfigureAwait(false);
            return ms.ToArray();
        }

        throw new InvalidDataException("Too many redirects while downloading DXVK.");
    }

    internal static string FormatUserAgentVersion(string displayVersion)
    {
        if (string.IsNullOrWhiteSpace(displayVersion)) return "0.0.0";
        int plus = displayVersion.IndexOf('+');
        string clean = plus >= 0 ? displayVersion[..plus] : displayVersion;
        clean = clean.Trim();
        return string.IsNullOrEmpty(clean) ? "0.0.0" : clean;
    }

    internal static bool IsAllowedDownloadUri(Uri uri)
    {
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host;
        return host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyBounded(Stream src, Stream dst, long maxBytes)
    {
        byte[] buf = new byte[65536];
        long total = 0;
        int read;
        while ((read = src.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("File exceeds maximum allowed size.");
            dst.Write(buf, 0, read);
        }
    }

    private static async Task CopyBoundedAsync(Stream src, Stream dst, long maxBytes, CancellationToken ct)
    {
        byte[] buf = new byte[65536];
        long total = 0;
        int read;
        while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("Download exceeds maximum allowed size.");
            dst.Write(buf, 0, read);
        }
    }
}
