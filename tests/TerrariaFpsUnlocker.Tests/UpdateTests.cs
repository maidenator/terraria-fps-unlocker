using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using unlockfps_terraria.Services;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("Launcher update ").FullName;
    private string Target => Path.Combine(_dir, "Renamed launcher.exe");
    private string Stage => Target + ".tmp";
    private static readonly byte[] Payload = "new launcher"u8.ToArray();
    private static string Hash => Convert.ToHexString(SHA256.HashData(Payload));
    private static UpdateInfo Release => new("v1.10.0", "notes", Payload.Length);
    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Metadata(string tag, string prerelease = "false") => Encoding.UTF8.GetBytes($$"""
        {"tag_name":"{{tag}}","draft":false,"prerelease":{{prerelease}},"body":"notes","assets":[
            {"name":"unlockfps_terraria.exe","size":12}, {"name":"SHA256SUMS.txt","size":90}]}
        """);

    [Theory]
    [InlineData("1.9.0", true)]
    [InlineData("1.10.0", false)]
    [InlineData("1.10.0+commit", false)]
    [InlineData("1.10.0-beta.1", true)]
    [InlineData("2.0.0", false)]
    public void OnlyOffersNewerStableVersions(string current, bool expected)
    {
        Assert.Equal(expected ? Release : null, UpdateService.Parse(Metadata(Release.Tag), current));
        Assert.Null(UpdateService.Parse(Metadata("v3.0.0-beta", "true"), current));
    }

    private static byte[] Feed(params string[] tags) => Encoding.UTF8.GetBytes("[" + string.Join(",",
        tags.Select(tag => Encoding.UTF8.GetString(Metadata(tag, tag.Contains('-') ? "true" : "false")))) + "]");

    [Fact]
    public void ExperimentalFeedOrdersRevisionsNumericallyAndPromotesStable()
    {
        var trials = Feed("v1.4.0-experimental.2", "v1.4.0-experimental.10", "v1.3.9", "v2.0.0-rc.1", "v3.0.0-experimental.01");
        var next = UpdateService.Parse(trials, "1.4.0-experimental.9", UpdateChannel.Experimental);
        Assert.Equal("v1.4.0-experimental.10", next?.Tag);
        Assert.Null(UpdateService.Parse(trials, "1.4.0-experimental.10", UpdateChannel.Experimental));
        Assert.Null(UpdateService.Parse(trials, "1.4.0", UpdateChannel.Experimental, manual: true));
        var promoted = Feed("v1.4.0-experimental.11", "v1.4.0");
        Assert.Equal("v1.4.0", UpdateService.Parse(promoted, "1.4.0-experimental.10", UpdateChannel.Experimental)?.Tag);
    }

    [Fact]
    public void DowngradeRequiresManualStableCheckFromExperimentalBuild()
    {
        var stable = Metadata("v1.2.0");
        const string trial = "1.3.0-experimental.1";
        Assert.Null(UpdateService.Parse(stable, trial));
        Assert.Null(UpdateService.Parse(stable, "1.3.0", manual: true));
        Assert.True(UpdateService.Parse(stable, trial, manual: true)?.ReturnToStable);
        Assert.Null(UpdateService.Parse(Metadata("v1.3.0-experimental.2"), trial, manual: true));
        Assert.Null(UpdateService.Parse(Metadata("v1.3.0-experimental.2", "true"), "1.2.0"));
    }

    [Fact]
    public void RejectsInvalidTagOrIncompleteRelease()
    {
        Assert.Throws<InvalidDataException>(() => UpdateService.Parse(Metadata("v3.0.0/../"), "1.0.0"));
        var missing = Encoding.UTF8.GetString(Metadata(Release.Tag)).Replace("SHA256SUMS.txt", "other.txt");
        Assert.Throws<InvalidOperationException>(() => UpdateService.Parse(Encoding.UTF8.GetBytes(missing), "1.0.0"));
    }

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    private static HttpClient Client(string checksum) => new(new Handler(uri =>
    {
        Assert.Equal("github.com", uri.Host);
        return new HttpResponseMessage { Content = uri.AbsoluteUri == Release.AssetUrl("SHA256SUMS.txt")
            ? new StringContent(checksum + "  unlockfps_terraria.exe\r\n") : new ByteArrayContent(Payload) };
    }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExperimentalDownloadUsesPublishedNameAndMatchingChecksum(bool legacy)
    {
        const string tag = "v1.4.0-experimental.2";
        const string versioned = "unlockfps_terraria_v1.4.0-experimental.2.exe";
        string expected = legacy ? "unlockfps_terraria.exe" : versioned;
        string feed = Encoding.UTF8.GetString(Feed(tag)).Replace("unlockfps_terraria.exe", expected);
        var update = UpdateService.Parse(Encoding.UTF8.GetBytes(feed), "1.3.1", UpdateChannel.Experimental)!;
        string checksumName = legacy ? versioned : "unlockfps_terraria.exe";
        using var http = new HttpClient(new Handler(uri =>
        {
            if (uri.AbsoluteUri == update.AssetUrl("SHA256SUMS.txt"))
                return new HttpResponseMessage { Content = new StringContent($"{Hash}  {checksumName}" + Environment.NewLine) };
            Assert.Equal(update.AssetUrl(expected), uri.AbsoluteUri);
            return new HttpResponseMessage { Content = new ByteArrayContent(Payload) };
        }));
        var service = new UpdateService(http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(update, Stage, new Progress<long>(), default));
        checksumName = expected;
        Assert.Equal(Hash, await service.DownloadAsync(update, Stage, new Progress<long>(), default));
    }

    [Fact]
    public async Task ValidDownloadReplacesOnlyLauncher()
    {
        using var http = Client(Hash);
        string hash = await new UpdateService(http).DownloadAsync(Release, Stage, new Progress<long>(), default);
        File.WriteAllText(Target, "old");
        UpdateInstaller.Replace(Target, Stage, hash, () => true);
        Assert.Equal(Payload, File.ReadAllBytes(Target));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("malformed", 0)]
    [InlineData("mismatch", 0)]
    [InlineData("valid", 1)]
    [InlineData("valid", -1)]
    public async Task BadDownloadLeavesNoPartialFiles(string type, int delta)
    {
        using var http = Client(type == "valid" ? Hash : type == "mismatch" ? new string('0', 64) : "bad");
        await Assert.ThrowsAsync<InvalidDataException>(() => new UpdateService(http).DownloadAsync(
            Release with { Size = Release.Size + delta }, Stage, new Progress<long>(), default));
        Assert.False(File.Exists(Stage));
    }

    [Fact]
    public async Task RedirectOutsideGitHubIsRejected()
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.Found)
            { Headers = { Location = new Uri("https://example.org/untrusted") } }));
        await Assert.ThrowsAsync<HttpRequestException>(() => new UpdateService(http).CheckAsync());
    }

    [Fact]
    public async Task CancellationCleansUpPartialDownload()
    {
        using var cts = new CancellationTokenSource();
        using var http = Client(Hash);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new UpdateService(http).DownloadAsync(
            Release, Stage, new CancelProgress(cts), cts.Token));
        Assert.False(File.Exists(Stage));
    }

    private sealed class CancelProgress(CancellationTokenSource cts) : IProgress<long>
    {
        public void Report(long value) => cts.Cancel();
    }

    [Fact]
    public void ExistingConfigsOptInAndCanDisableChecks()
    {
        File.WriteAllText(Path.Combine(_dir, "fps_config.json"), "{}");
        using (var settings = new ConfigService(_dir))
        {
            Assert.True(settings.Config.CheckForUpdatesOnStartup);
            settings.Update(c => c.CheckForUpdatesOnStartup = false);
            settings.Flush();
        }
        using var reloaded = new ConfigService(_dir);
        Assert.False(reloaded.Config.CheckForUpdatesOnStartup);
    }

    [Fact]
    public void LockedTargetRemainsIntact()
    {
        File.WriteAllText(Target, "old");
        File.WriteAllBytes(Stage, Payload);
        using (File.OpenRead(Target))
            Assert.Throws<IOException>(() => UpdateInstaller.Replace(Target, Stage, Hash, () => true));
        Assert.Equal("old", File.ReadAllText(Target));
    }

    [Fact]
    public void FailureToStartRestoresOriginal()
    {
        File.WriteAllText(Target, "old");
        File.WriteAllBytes(Stage, Payload);
        Assert.False(UpdateInstaller.Replace(Target, Stage, Hash, () => false));
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void TamperingAfterDownloadPreventsReplacement()
    {
        File.WriteAllText(Target, "old");
        File.WriteAllText(Stage, "changed");
        Assert.Throws<InvalidDataException>(() => UpdateInstaller.Replace(Target, Stage, Hash, () => true));
        Assert.Equal("old", File.ReadAllText(Target));
    }
}
