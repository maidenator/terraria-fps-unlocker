using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class StubLaunchOptionsTests
{
    [Fact]
    public void Parse_ReadsAllOptionsAndPassthroughArgs()
    {
        StubLaunchOptions opts = StubLaunchOptions.Parse(new[]
        {
            "--game", @"C:\Games\Terraria\Terraria.exe",
            "--pipe", "terraria_fps_unlocker",
            "--fps", "165",
            "--powersave", "0",
            "--powersavefps", "25",
            "--interp", "0",
            "--interp-ent", "0",
            "--interp-gore", "1",
            "--frameskip-off", "1",
            "--profiler", "1",
            "--tile-scratch", "1",
            "--nine-slice-batch", "1",
            "--", "-skipintro", "second arg"
        });

        Assert.Equal(@"C:\Games\Terraria\Terraria.exe", opts.GamePath);
        Assert.Equal("terraria_fps_unlocker", opts.PipeName);
        Assert.Equal(165, opts.TargetFps);
        Assert.False(opts.PowerSaveEnabled);
        Assert.Equal(25, opts.PowerSaveFps);
        Assert.False(opts.EnableInterpolation);
        Assert.False(opts.InterpolateEntities);
        Assert.True(opts.InterpolateGore);
        Assert.True(opts.ForceFrameSkipOff);
        Assert.True(opts.EnableProfiler);
        Assert.True(opts.EnableTileScratch);
        Assert.True(opts.EnableNineSliceBatch);
        Assert.Equal(new[] { "-skipintro", "second arg" }, opts.GameArgs);
    }

    [Fact]
    public void Parse_UsesDefaultsWhenArgsMissingOrInvalid()
    {
        StubLaunchOptions opts = StubLaunchOptions.Parse(new[] { "--fps", "not-a-number", "--powersave", "1", "--dangling" });

        Assert.Null(opts.GamePath);
        Assert.Equal(144, opts.TargetFps);
        Assert.True(opts.PowerSaveEnabled);
        Assert.Equal(30, opts.PowerSaveFps);
        Assert.True(opts.EnableInterpolation);
        Assert.False(opts.EnableProfiler);
        Assert.False(opts.EnableTileScratch);
        Assert.False(opts.EnableNineSliceBatch);
        Assert.Empty(opts.GameArgs);
    }

    [Fact]
    public void Parse_ReadsBenchOptionsOnlyWhenBenchModeIsValid()
    {
        StubLaunchOptions opts = StubLaunchOptions.Parse(new[]
        {
            "--bench", "Minecart",
            "--bench-player", "KayZo",
            "--bench-world", "FPS_Benchmark_1462_Heavy",
            "--bench-warmup", "8",
            "--bench-duration", "30",
            "--bench-lighting", "Retro",
            "--bench-chaos", "1",
            "--bench-out", @"C:\BenchOut",
            "--bench-tag", "baseline"
        });

        Assert.NotNull(opts.Bench);
        Assert.True(opts.Bench!.Enabled);
        Assert.Equal("minecart", opts.Bench.Mode);
        Assert.Equal("KayZo", opts.Bench.PlayerName);
        Assert.Equal("FPS_Benchmark_1462_Heavy", opts.Bench.WorldName);
        Assert.Equal(8, opts.Bench.WarmupSeconds);
        Assert.Equal(30, opts.Bench.DurationSeconds);
        Assert.Equal("Retro", opts.Bench.LightingMode);
        Assert.True(opts.Bench.TriggerChaos);
        Assert.Equal(@"C:\BenchOut", opts.Bench.OutputDir);
        Assert.Equal("baseline", opts.Bench.Tag);

        StubLaunchOptions disabled = StubLaunchOptions.Parse(new[] { "--bench-out", @"C:\BenchOut", "--bench", "invalid" });
        Assert.Null(disabled.Bench);
    }
    [Fact]
    public void Parse_ReadsRtStaggerAndSliceFlags()
    {
        StubLaunchOptions defaults = StubLaunchOptions.Parse(new string[0]);
        Assert.True(defaults.EnableRtStagger);
        Assert.Equal(0, defaults.RtSliceCount);
        Assert.False(defaults.EnableGpuLighting);
        StubLaunchOptions custom = StubLaunchOptions.Parse(new[] { "--rt-stagger", "0", "--rt-slice", "4", "--gpu-light", "1" });
        Assert.False(custom.EnableRtStagger);
        Assert.Equal(4, custom.RtSliceCount);
        Assert.True(custom.EnableGpuLighting);
        StubLaunchOptions clamped = StubLaunchOptions.Parse(new[] { "--rt-stagger", "1", "--rt-slice", "99" });
        Assert.True(clamped.EnableRtStagger);
        Assert.Equal(16, clamped.RtSliceCount);
    }

    [Fact]
    public void Parse_VanillaBaselineDisablesAllRendererOptimizations()
    {
        StubLaunchOptions opts = StubLaunchOptions.Parse(new[]
        {
            "--fps", "0",
            "--disable-vsync", "1",
            "--tile-scratch", "1",
            "--nine-slice-batch", "1",
            "--rt-stagger", "1",
            "--rt-slice", "4",
            "--gpu-light", "1",
            "--vanilla-baseline", "1"
        });

        Assert.True(opts.VanillaBaseline);
        Assert.Equal(0, opts.TargetFps);
        Assert.True(opts.DisableVSync);
        Assert.False(opts.EnableTileScratch);
        Assert.False(opts.EnableNineSliceBatch);
        Assert.False(opts.EnableRtStagger);
        Assert.Equal(0, opts.RtSliceCount);
        Assert.False(opts.EnableGpuLighting);
    }
}
