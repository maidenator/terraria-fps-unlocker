using System.Text.Json;
using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public sealed class ConfigServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ConfigServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TerrariaFpsUnlockerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ExperimentalProfileSeedsOnceThenOnlyChannelIsShared()
    {
        using var stable = new ConfigService(_tempDir);
        Assert.Equal(UpdateChannel.Stable, stable.Channel);
        stable.Update(c => { c.FPSTarget = 165; c.DisableVSync = c.EnableNineSliceBatch = c.EnableTileScratch = true; });
        stable.Flush();
        stable.SetChannel(UpdateChannel.Experimental);
        using (var trial = new ConfigService(_tempDir, experimental: true))
        {
            Assert.EndsWith("fps_config.experimental.json", trial.ConfigPath);
            Assert.Equal(165, trial.Config.FPSTarget);
            Assert.False(trial.Config.EnableTileScratch);
            Assert.False(trial.Config.DisableVSync);
            Assert.False(trial.Config.EnableNineSliceBatch);
            Assert.Equal(UpdateChannel.Experimental, trial.Channel);
            trial.Update(c => { c.FPSTarget = 240; c.DisableVSync = c.EnableTileScratch = true; });
            trial.SetChannel(UpdateChannel.Stable);
        }
        using var restored = new ConfigService(_tempDir);
        Assert.Equal(165, restored.Config.FPSTarget);
        Assert.Equal(UpdateChannel.Stable, restored.Channel);
        using var again = new ConfigService(_tempDir, experimental: true);
        Assert.Equal(240, again.Config.FPSTarget);
        Assert.True(again.Config.EnableTileScratch);
        Assert.True(again.Config.DisableVSync);
        Assert.Equal(UpdateChannel.Stable, again.Channel);
    }

    [Fact]
    public void Load_WhenMissing_CreatesDefaultConfigFile()
    {
        using var service = new ConfigService(_tempDir);

        Assert.True(File.Exists(service.ConfigPath));
        Assert.Equal(144, service.Config.FPSTarget);
        Assert.Null(service.LastSaveError);
    }

    [Fact]
    public void Update_NotifiesImmediatelyAndPersistsOnFlush()
    {
        using var service = new ConfigService(_tempDir);
        Config? notified = null;
        service.ConfigChanged += cfg => notified = cfg;

        service.Update(c =>
        {
            c.FPSTarget = 240;
            c.EnableTileScratch = true;
            c.EnableNineSliceBatch = true;
            c.EnableRtStagger = false;
            c.RtSliceCount = 4;
            c.EnableGpuLighting = true;
        });

        Assert.NotNull(notified);
        Assert.Equal(240, notified!.FPSTarget);
        Assert.Equal(240, service.Config.FPSTarget);

        service.Flush();

        using var reloaded = new ConfigService(_tempDir);
        Assert.Equal(240, reloaded.Config.FPSTarget);
        Assert.True(reloaded.Config.EnableTileScratch);
        Assert.True(reloaded.Config.EnableNineSliceBatch);
        Assert.False(reloaded.Config.EnableRtStagger);
        Assert.Equal(4, reloaded.Config.RtSliceCount);
        Assert.True(reloaded.Config.EnableGpuLighting);
    }

    [Fact]
    public void Update_DebouncesDiskWrites()
    {
        using var service = new ConfigService(_tempDir);
        service.Update(c => c.FPSTarget = 200);

        // Disk write is delayed (~400 ms), so it is not persisted immediately.
        string json = File.ReadAllText(service.ConfigPath);
        Config onDisk = JsonSerializer.Deserialize<Config>(json)!;
        Assert.Equal(144, onDisk.FPSTarget);

        service.Flush();
        onDisk = JsonSerializer.Deserialize<Config>(File.ReadAllText(service.ConfigPath))!;
        Assert.Equal(200, onDisk.FPSTarget);
    }

    [Fact]
    public void CorruptConfig_IsBackedUpAndDefaultsAreRestored()
    {
        string path = Path.Combine(_tempDir, "fps_config.json");
        File.WriteAllText(path, "{ this is not valid json");

        using var service = new ConfigService(_tempDir);

        Assert.Equal(144, service.Config.FPSTarget);
        Assert.True(File.Exists(path + ".corrupt.bak"));
        Assert.Contains("not valid json", File.ReadAllText(path + ".corrupt.bak"));
        Assert.EndsWith("fps_config.json", service.ConfigPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetChannel_CreatesMissingDirectoryAndPersistsChannel()
    {
        string subDir = Path.Combine(_tempDir, "nested-config");
        using var service = new ConfigService(subDir);
        Directory.Delete(subDir, recursive: true);

        service.SetChannel(UpdateChannel.Experimental);

        Assert.Equal(UpdateChannel.Experimental, service.Channel);
        Assert.Equal("Experimental", File.ReadAllText(Path.Combine(subDir, "update-channel.txt")));
    }
}
