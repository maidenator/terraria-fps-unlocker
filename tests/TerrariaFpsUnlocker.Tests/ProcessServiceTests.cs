using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class ProcessServiceTests
{
    [Fact]
    public void SplitCommandLine_HandlesQuotesAndBackslashes()
    {
        Assert.Equal(
            new[] { "-skipintro", "C:\\Program Files\\Terraria", "plain" },
            ProcessService.SplitCommandLine("-skipintro \"C:\\Program Files\\Terraria\" plain"));
    }

    [Fact]
    public void SplitCommandLine_HandlesEscapedQuotesAndEmptyQuotedArgs()
    {
        Assert.Equal(
            new[] { "a \"b\" c", "", "d" },
            ProcessService.SplitCommandLine("\"a \\\"b\\\" c\" \"\" d"));
    }

    [Fact]
    public void SplitCommandLine_ReturnsEmptyForBlankInput()
    {
        Assert.Empty(ProcessService.SplitCommandLine("   "));
    }

    [Fact]
    public void BuildStubArgumentList_PassesStructuredArgsAndUserArgsAfterSeparator()
    {
        var cfg = new Config
        {
            GamePath = @"C:\Program Files (x86)\Steam\steamapps\common\Terraria\Terraria.exe",
            FPSTarget = 240,
            UsePowerSave = true,
            PowerSaveFps = 20,
            EnableInterpolation = true,
            InterpolateEntities = false,
            InterpolateGore = true,
            ForceFrameSkipOff = true,
            EnableProfiler = true,
            AdditionalCommandLine = "-skipintro \"my arg\""
        };

        List<string> args = ProcessService.BuildStubArgumentList(cfg, "terraria_fps_unlocker");

        Assert.Equal("--game", args[0]);
        Assert.Equal(cfg.GamePath, args[1]);
        Assert.Equal("terraria_fps_unlocker", args[args.IndexOf("--pipe") + 1]);
        Assert.Equal("240", args[args.IndexOf("--fps") + 1]);
        Assert.Equal("1", args[args.IndexOf("--powersave") + 1]);
        Assert.Equal("20", args[args.IndexOf("--powersavefps") + 1]);
        Assert.Equal("0", args[args.IndexOf("--interp-ent") + 1]);
        Assert.Equal("1", args[args.IndexOf("--profiler") + 1]);

        int separator = args.IndexOf("--");
        Assert.True(separator > 0);
        Assert.Equal(new[] { "-skipintro", "my arg" }, args.Skip(separator + 1).ToArray());
    }

    [Fact]
    public void BuildStubArgumentList_UsesZeroForUncappedFps()
    {
        var cfg = new Config { GamePath = @"C:\Terraria.exe", UncappedFps = true };

        List<string> args = ProcessService.BuildStubArgumentList(cfg, "pipe");

        Assert.Equal("0", args[args.IndexOf("--fps") + 1]);
        Assert.DoesNotContain("--", args);
    }
}
