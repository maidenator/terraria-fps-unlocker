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
}
