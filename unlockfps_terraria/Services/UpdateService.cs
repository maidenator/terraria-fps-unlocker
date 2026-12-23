using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.Services;

internal sealed record UpdateInfo(string Tag, string Notes, long Size)
{
    private const string Repo = "https://github.com/maidenator/terraria-fps-unlocker/releases/";
    public const string LegacyExe = "unlockfps_terraria.exe";
    public string Exe { get; init; } = LegacyExe;
    public bool ReturnToStable { get; init; }
    public string ReleaseUrl => Repo + "tag/" + Tag;
    public string AssetUrl(string name) => Repo + "download/" + Tag + "/" + name;
}

internal sealed class UpdateService
{
    private const string Api = "https://api.github.com/repos/maidenator/terraria-fps-unlocker/releases";
    private const string Checksums = "SHA256SUMS.txt";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly HttpClient _http;

    public UpdateService() : this(Client) { }
    internal UpdateService(HttpClient http) => _http = http;

    public async Task<UpdateInfo?> CheckAsync(UpdateChannel channel = UpdateChannel.Stable, bool manual = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool experimental = channel == UpdateChannel.Experimental;
        byte[] json = await ReadAsync(Api + (experimental ? "?per_page=100" : "/latest"),
            experimental ? 8 * 1024 * 1024 : 1024 * 1024, timeout.Token);
        return Parse(json, AppVersion.Display, channel, manual);
    }

    // Compare numeric experiment revisions, with the final stable release above every trial of the same core.
    private static (Version Core, int Revision)? ReadVersion(string tag)
    {
        var match = Regex.Match(tag, @"\Av((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?:-experimental\.([1-9][0-9]{0,8}))?\z");
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var core)) return null;
        return (core, match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : int.MaxValue);
    }

    internal static UpdateInfo? Parse(byte[] json, string installed, UpdateChannel channel = UpdateChannel.Stable, bool manual = false)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (channel == UpdateChannel.Experimental)
        {
            (Version Core, int Revision)? best = null;
            foreach (var candidate in document.RootElement.EnumerateArray())
            {
                if (candidate.GetProperty("draft").GetBoolean()) continue;
                var version = ReadVersion(candidate.GetProperty("tag_name").GetString() ?? "");
                if (version == null || candidate.GetProperty("prerelease").GetBoolean() != (version.Value.Revision != int.MaxValue)) continue;
                if (best != null && version.Value.CompareTo(best.Value) <= 0) continue;
                best = version;
                release = candidate;
            }
            if (best == null) return null;
        }
        else if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;

        string tag = release.GetProperty("tag_name").GetString() ?? "";
        var latest = ReadVersion(tag) ?? throw new InvalidDataException("Invalid release version.");
        if (channel == UpdateChannel.Stable && latest.Revision != int.MaxValue) return null;
        string local = installed.Split('+')[0];
        var current = ReadVersion("v" + local) ?? (Core: Version.Parse(local.Split('-')[0]), Revision: 0);
        bool returning = channel == UpdateChannel.Stable && current.Revision is > 0 and < int.MaxValue;
        if (latest.CompareTo(current) <= 0 && !(manual && returning)) return null;

        var assets = release.GetProperty("assets").EnumerateArray();
        long Size(string name) => assets.Single(a => a.GetProperty("name").GetString() == name).GetProperty("size").GetInt64();
        // Older experimental releases also published the stable alias and used it in SHA256SUMS.
        string exe = latest.Revision == int.MaxValue || assets.Any(a => a.GetProperty("name").GetString() == UpdateInfo.LegacyExe)
            ? UpdateInfo.LegacyExe : $"unlockfps_terraria_{tag}.exe";
        long size = Size(exe);
        if (size is <= 0 or > 100 * 1024 * 1024 || Size(Checksums) is <= 0 or > 4096)
            throw new InvalidDataException("Unexpected release file size.");
        // Construct both URLs from the pinned repository, never from release text or arbitrary asset URLs.
        return new(tag, release.GetProperty("body").GetString() ?? "", size) { Exe = exe, ReturnToStable = returning };
    }

    private async Task<HttpResponseMessage> OpenAsync(string url, CancellationToken token)
    {
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("TerrariaFPSUnlocker/" + AppVersion.Display.Split('+')[0]);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == System.Net.HttpStatusCode.OK) return response;
            using (response)
            {
                var next = response.Headers.Location;
                if (redirects >= 3 || (int)response.StatusCode is < 300 or >= 400 ||
                    next is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "",
                        Host: "release-assets.githubusercontent.com" or "objects.githubusercontent.com" })
                    throw new HttpRequestException($"Unexpected GitHub response ({(int)response.StatusCode}).");
                url = next.AbsoluteUri;
            }
        }
    }

    private async Task<byte[]> ReadAsync(string url, int limit, CancellationToken token)
    {
        using var response = await OpenAsync(url, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var bytes = new byte[limit + 1];
        int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count > limit) throw new InvalidDataException("GitHub response too large.");
        return bytes[..count];
    }

    public async Task<string> DownloadAsync(UpdateInfo update, string path, IProgress<long> progress, CancellationToken token)
    {
        byte[] sums = await ReadAsync(update.AssetUrl(Checksums), 4096, token);
        var match = Regex.Match(System.Text.Encoding.ASCII.GetString(sums), @"\A([a-fA-F0-9]{64})  " + Regex.Escape(update.Exe) + @"\r?\n?\z");
        if (!match.Success) throw new InvalidDataException("Invalid release checksum.");
        string expected = match.Groups[1].Value;
        using var response = await OpenAsync(update.AssetUrl(update.Exe), token);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
        try
        {
            var buffer = new byte[65536];
            long total = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, token)) > 0)
            {
                total += count;
                if (total > update.Size) throw new InvalidDataException("Update exceeds its published size.");
                await file.WriteAsync(buffer.AsMemory(0, count), token);
                progress.Report(total);
            }
            if (total != update.Size) throw new InvalidDataException("Incomplete download.");
            file.Position = 0;
            if (!Convert.ToHexString(await SHA256.HashDataAsync(file, token)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 verification failed. Update cancelled.");
            return expected;
        }
        catch
        {
            await file.DisposeAsync();
            File.Delete(path);
            throw;
        }
    }
}
