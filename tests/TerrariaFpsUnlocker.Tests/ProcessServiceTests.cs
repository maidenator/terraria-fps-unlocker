using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class ProcessServiceTests
{
    [Fact]
    public void EmbeddedRuntime_ContainsTheTelemetryFixAndGroupedProfiler()
    {
        using var resource=typeof(ProcessService).Assembly.GetManifestResourceStream("unlockfps_terraria.Resources.TerrariaFpsStub.exe");
        Assert.NotNull(resource);
        using var pe=new PEReader(resource);
        var metadata=pe.GetMetadataReader();
        var types=metadata.TypeDefinitions.Select(handle=>metadata.GetString(metadata.GetTypeDefinition(handle).Name)).ToArray();
        Assert.Contains("TickRateCounter",types);
        Assert.Contains("GroupedDrawHooks",types);
        bool experimental = unlockfps_terraria.Utility.AppVersion.Display.Contains("-experimental.");
        Assert.Equal(experimental, unlockfps_terraria.Utility.AppVersion.Experimental);
        foreach (string name in new[] { "TileDrawScratchHooks", "TileDrawScratchPool", "NineSliceBatchHooks", "NineSliceEmitter", "NineSliceGeometry", "VSyncHooks" })
            Assert.Equal(experimental, types.Contains(name));
        Assert.NotEqual(Guid.Empty,metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
        Assert.Equal(Machine.I386,pe.PEHeaders.CoffHeader.Machine);
    }
    [Fact]
    public void RuntimeBuildId_IsStableAndChangesWithEitherEmbeddedPayload()
    {
        byte[] stub = { 1, 2, 3 }, harmony = { 4, 5 };
        string id = ProcessService.GetRuntimeBuildId(stub, harmony);
        Assert.Equal(id, ProcessService.GetRuntimeBuildId((byte[])stub.Clone(), (byte[])harmony.Clone()));
        Assert.Equal(64, id.Length);
        Assert.NotEqual(id, ProcessService.GetRuntimeBuildId(new byte[] { 1, 2, 9 }, harmony));
        Assert.NotEqual(id, ProcessService.GetRuntimeBuildId(stub, new byte[] { 4, 9 }));
        Assert.NotEqual(ProcessService.GetRuntimeBuildId(new byte[] { 1 }, new byte[] { 2, 3 }),
            ProcessService.GetRuntimeBuildId(new byte[] { 1, 2 }, new byte[] { 3 }));
    }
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
            EnableTileScratch = true,
            EnableNineSliceBatch = true,
            EnableRtStagger = false,
            RtSliceCount = 4,
            EnableGpuLighting = true,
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
        Assert.Equal("1", args[args.IndexOf("--tile-scratch") + 1]);
        Assert.Equal("1", args[args.IndexOf("--nine-slice-batch") + 1]);
        Assert.Equal("0", args[args.IndexOf("--rt-stagger") + 1]);
        Assert.Equal("4", args[args.IndexOf("--rt-slice") + 1]);
        Assert.Equal("1", args[args.IndexOf("--gpu-light") + 1]);

        var parsed = TerrariaFpsStub.StubLaunchOptions.Parse(args.ToArray());
        Assert.False(parsed.EnableRtStagger);
        Assert.Equal(4, parsed.RtSliceCount);
        Assert.True(parsed.EnableGpuLighting);

        int separator = args.IndexOf("--");
        Assert.True(separator > 0);
        Assert.Equal(new[] { "-skipintro", "my arg" }, args.Skip(separator + 1).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VSyncOverride_IsExperimentalAndIndependentOfCap(bool uncapped)
    {
        var cfg = new Config { FPSTarget = 240, UncappedFps = uncapped };
        var defaults = ProcessService.BuildStubArgumentList(cfg, "pipe");
        Assert.False(TerrariaFpsStub.StubLaunchOptions.Parse(defaults.ToArray()).DisableVSync);
        cfg.DisableVSync = true;
        var args = ProcessService.BuildStubArgumentList(cfg, "pipe");
        var options = TerrariaFpsStub.StubLaunchOptions.Parse(args.ToArray());
        Assert.Equal(unlockfps_terraria.Utility.AppVersion.Experimental, options.DisableVSync);
        Assert.Equal(uncapped ? 0 : 240, options.TargetFps);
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
