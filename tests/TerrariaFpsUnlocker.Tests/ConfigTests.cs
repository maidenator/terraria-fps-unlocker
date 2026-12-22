using unlockfps_terraria.Models;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class ConfigTests
{
    [Fact]
    public void Defaults_AreSane()
    {
        var cfg = new Config();
        cfg.Sanitize();

        Assert.Equal(144, cfg.FPSTarget);
        Assert.Equal(144, cfg.EffectiveConfiguredFps);
        Assert.Equal(30, cfg.PowerSaveFps);
        Assert.Equal(3, cfg.Priority);
        Assert.False(cfg.EnableProfiler);
        Assert.False(cfg.EnableTileScratch);
        Assert.False(cfg.EnableNineSliceBatch);
        Assert.True(cfg.EnableRtStagger);
        Assert.Equal(0, cfg.RtSliceCount);
        Assert.False(cfg.EnableGpuLighting);
    }

    [Fact]
    public void EffectiveConfiguredFps_ClampsAndSupportsUncapped()
    {
        Assert.Equal(30, new Config { FPSTarget = 1 }.EffectiveConfiguredFps);
        Assert.Equal(1000, new Config { FPSTarget = 5000 }.EffectiveConfiguredFps);
        Assert.Equal(500, new Config { FPSTarget = 500 }.EffectiveConfiguredFps);
        Assert.Equal(0, new Config { FPSTarget = 500, UncappedFps = true }.EffectiveConfiguredFps);
    }

    [Fact]
    public void Sanitize_ClampsAllBoundsAndNullsStrings()
    {
        var cfg = new Config
        {
            FPSTarget = -10,
            PowerSaveFps = 999,
            Priority = 42,
            CustomResX = 1,
            CustomResY = 99999,
            MonitorNum = -3,
            RtSliceCount = 99,
            GamePath = null!,
            AdditionalCommandLine = null!
        };

        cfg.Sanitize();

        Assert.Equal(30, cfg.FPSTarget);
        Assert.Equal(120, cfg.PowerSaveFps);
        Assert.Equal(5, cfg.Priority);
        Assert.Equal(800, cfg.CustomResX);
        Assert.Equal(4320, cfg.CustomResY);
        Assert.Equal(1, cfg.MonitorNum);
        Assert.Equal(16, cfg.RtSliceCount);
        Assert.Equal(string.Empty, cfg.GamePath);
        Assert.Equal(string.Empty, cfg.AdditionalCommandLine);

        cfg.RtSliceCount = -5;
        cfg.Sanitize();
        Assert.Equal(0, cfg.RtSliceCount);
    }

    [Fact]
    public void Clone_IsIndependentCopy()
    {
        var cfg = new Config { FPSTarget = 240 };
        Config clone = cfg.Clone();
        clone.FPSTarget = 60;

        Assert.Equal(240, cfg.FPSTarget);
        Assert.Equal(60, clone.FPSTarget);
    }
}
