using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using unlockfps_terraria.Services;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class DxvkInstallerServiceTests
{
    [Fact]
    public void ParseLatestRelease_PicksOfficialTarGzAndPinsDownloadUrl()
    {
        byte[] json = Encoding.UTF8.GetBytes("""
        {
          "tag_name": "v2.5.3",
          "draft": false,
          "prerelease": false,
          "assets": [
            { "name": "dxvk-native-2.5.3-steamrt-sniper.tar.gz", "size": 4000000 },
            { "name": "dxvk-2.5.3.tar.gz", "size": 10485760 }
          ]
        }
        """);

        DxvkReleaseInfo info = DxvkInstallerService.ParseLatestRelease(json);

        Assert.Equal("v2.5.3", info.Tag);
        Assert.Equal("dxvk-2.5.3.tar.gz", info.AssetName);
        Assert.Equal(10485760, info.Size);
        Assert.Equal("https://github.com/doitsujin/dxvk/releases/download/v2.5.3/dxvk-2.5.3.tar.gz", info.DownloadUrl);
    }

    [Fact]
    public void ParseLatestRelease_RejectsDraftPrereleaseAndUnexpectedTags()
    {
        byte[] draft = Encoding.UTF8.GetBytes("""{"tag_name":"v2.5.3","draft":true,"prerelease":false,"assets":[{"name":"dxvk-2.5.3.tar.gz","size":1024}]}""");
        byte[] pre = Encoding.UTF8.GetBytes("""{"tag_name":"v2.5.3","draft":false,"prerelease":true,"assets":[{"name":"dxvk-2.5.3.tar.gz","size":1024}]}""");
        byte[] badTag = Encoding.UTF8.GetBytes("""{"tag_name":"../evil","draft":false,"prerelease":false,"assets":[{"name":"dxvk-2.5.3.tar.gz","size":1024}]}""");
        byte[] huge = Encoding.UTF8.GetBytes("""{"tag_name":"v2.5.3","draft":false,"prerelease":false,"assets":[{"name":"dxvk-2.5.3.tar.gz","size":999999999}]}""");

        Assert.Throws<InvalidDataException>(() => DxvkInstallerService.ParseLatestRelease(draft));
        Assert.Throws<InvalidDataException>(() => DxvkInstallerService.ParseLatestRelease(pre));
        Assert.Throws<InvalidDataException>(() => DxvkInstallerService.ParseLatestRelease(badTag));
        Assert.Throws<InvalidDataException>(() => DxvkInstallerService.ParseLatestRelease(huge));
    }

    [Fact]
    public void IsAllowedDownloadUri_OnlyPermitsHttpsGitHubHosts()
    {
        Assert.True(DxvkInstallerService.IsAllowedDownloadUri(new Uri("https://api.github.com/repos/doitsujin/dxvk/releases/latest")));
        Assert.True(DxvkInstallerService.IsAllowedDownloadUri(new Uri("https://github.com/doitsujin/dxvk/releases/download/v2.5.3/dxvk-2.5.3.tar.gz")));
        Assert.True(DxvkInstallerService.IsAllowedDownloadUri(new Uri("https://objects.githubusercontent.com/some-asset")));
        Assert.True(DxvkInstallerService.IsAllowedDownloadUri(new Uri("https://release-assets.githubusercontent.com/some-asset")));

        Assert.False(DxvkInstallerService.IsAllowedDownloadUri(new Uri("http://github.com/doitsujin/dxvk/releases/download/v2.5.3/dxvk-2.5.3.tar.gz")));
        Assert.False(DxvkInstallerService.IsAllowedDownloadUri(new Uri("https://evil.example.com/dxvk-2.5.3.tar.gz")));
    }

    [Theory]
    [InlineData("1.3.4", "1.3.4")]
    [InlineData("1.3.4-experimental.1", "1.3.4-experimental.1")]
    [InlineData("1.3.4+abc1234", "1.3.4")]
    [InlineData("1.3.4-experimental.1+deadbeef", "1.3.4-experimental.1")]
    [InlineData("", "0.0.0")]
    public void FormatUserAgentVersion_StripsBuildMetadataForValidProductInfoHeader(string raw, string expected)
    {
        string formatted = DxvkInstallerService.FormatUserAgentVersion(raw);
        Assert.Equal(expected, formatted);
        var header = new System.Net.Http.Headers.ProductInfoHeaderValue("terraria-fps-unlocker", formatted);
        Assert.Equal(expected, header.Product?.Version);
    }

    [Fact]
    public void ExtractX32D3d9FromTarGz_ExtractsValidX86D3d9AndRejectsInvalid()
    {
        // Use Windows' SysWOW64 d3d9.dll as a valid native x86 D3D9 PE fixture (never executed).
        string sysX86D3d9 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "d3d9.dll");
        byte[] validDll = File.ReadAllBytes(sysX86D3d9);

        using var validArchive = BuildTarGz(
            ("dxvk-2.5.3/x64/d3d9.dll", Encoding.UTF8.GetBytes("wrong-arch")),
            ("dxvk-2.5.3/x32/d3d9.dll", validDll));

        byte[] extracted = DxvkInstallerService.ExtractX32D3d9FromTarGz(validArchive);
        Assert.True(validDll.AsSpan().SequenceEqual(extracted));

        using var invalidDllArchive = BuildTarGz(("dxvk-2.5.3/x32/d3d9.dll", Encoding.UTF8.GetBytes("not a pe")));
        Assert.Throws<InvalidDataException>(() => DxvkInstallerService.ExtractX32D3d9FromTarGz(invalidDllArchive));

        using var missingArchive = BuildTarGz(("dxvk-2.5.3/x64/d3d9.dll", validDll));
        Assert.Throws<InvalidDataException>(() => DxvkInstallerService.ExtractX32D3d9FromTarGz(missingArchive));
    }

    private static MemoryStream BuildTarGz(params (string Name, byte[] Data)[] files)
    {
        var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data, writable: false)
                };
                tar.WriteEntry(entry);
            }
        }
        output.Position = 0;
        return output;
    }
}
