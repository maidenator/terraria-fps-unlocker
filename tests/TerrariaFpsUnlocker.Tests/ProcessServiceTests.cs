using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class ProcessServiceTests
{
    [Fact]
    public void Dxvk_IsDisabledByDefaultInConfigAndRuntimeStaging()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var cfg = new Config { GamePath = Path.Combine(root, "game", "Terraria.exe"), EnableDxvk = true };
            Assert.False(ProcessService.DxvkFeatureEnabled);

            // Even before Sanitize(), PrepareRuntime must not stage DXVK while the feature flag is off.
            var psi = ProcessService.PrepareRuntime(cfg, root);
            Assert.False(Directory.Exists(Path.Combine(root, "dxvk")));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(psi.FileName)!, "d3d9.dll")));

            cfg.Sanitize();
            Assert.False(cfg.EnableDxvk);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Dxvk_OnlyStagesForOptedInHost_AndNeverUsesStaleCopy()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var cfg = new Config { GamePath = Path.Combine(root, "game", "Terraria.exe") };
            Assert.False(cfg.EnableDxvk);
            var normal = ProcessService.PrepareRuntime(cfg, root, allowDxvk: true);
            string sourceDir = Path.Combine(root, "dxvk");
            Assert.False(Directory.Exists(sourceDir));
            cfg.EnableDxvk = true;
            Assert.Throws<FileNotFoundException>(() => ProcessService.PrepareRuntime(cfg, root, allowDxvk: true));
            string source = Path.Combine(sourceDir, "d3d9.dll");
            File.WriteAllText(source, "not a DLL");
            Assert.Throws<InvalidDataException>(() => ProcessService.PrepareRuntime(cfg, root, allowDxvk: true));
            File.Copy(Path.Combine(Environment.SystemDirectory, "d3d9.dll"), source, true);
            if (Environment.Is64BitProcess)
                Assert.Throws<InvalidDataException>(() => ProcessService.PrepareRuntime(cfg, root, allowDxvk: true));

            // Use Windows' x86 D3D9 as a native PE fixture. Never execute it.
            string x86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
            File.Copy(Path.Combine(x86, "user32.dll"), source, true);
            Assert.Throws<InvalidDataException>(() => ProcessService.PrepareRuntime(cfg, root, allowDxvk: true));
            File.Copy(Path.Combine(x86, "d3d9.dll"), source, true);
            var enabled = ProcessService.PrepareRuntime(cfg, root, allowDxvk: true);
            Assert.NotEqual(normal.FileName, enabled.FileName);
            Assert.True(File.Exists(enabled.FileName));
            Assert.Equal(sourceDir, enabled.Environment["DXVK_LOG_PATH"]);
            string staged = Path.Combine(Path.GetDirectoryName(enabled.FileName)!, "d3d9.dll");
            Assert.True(File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(staged)));
            File.Delete(source);
            Assert.Throws<FileNotFoundException>(() => ProcessService.PrepareRuntime(cfg, root, allowDxvk: true));
            cfg.EnableDxvk = false;
            Assert.Equal(normal.FileName, ProcessService.PrepareRuntime(cfg, root, allowDxvk: true).FileName);
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(normal.FileName)!, "d3d9.dll")));
            Assert.False(Directory.Exists(normal.WorkingDirectory));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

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
        Assert.Contains("VSyncHooks",types);
        bool experimental = unlockfps_terraria.Utility.AppVersion.Display.Contains("-experimental.");
        Assert.Equal(experimental, unlockfps_terraria.Utility.AppVersion.Experimental);
        foreach (string name in new[] { "TileDrawScratchHooks", "TileDrawScratchPool", "NineSliceBatchHooks", "NineSliceEmitter", "NineSliceGeometry" })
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
            UiFps = 60,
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
        Assert.Equal(60, parsed.UiFps);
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
    public void VSyncOverride_IsIndependentOfCap(bool uncapped)
    {
        var cfg = new Config { FPSTarget = 240, UncappedFps = uncapped };
        var defaults = ProcessService.BuildStubArgumentList(cfg, "pipe");
        Assert.False(TerrariaFpsStub.StubLaunchOptions.Parse(defaults.ToArray()).DisableVSync);
        cfg.DisableVSync = true;
        var args = ProcessService.BuildStubArgumentList(cfg, "pipe");
        var options = TerrariaFpsStub.StubLaunchOptions.Parse(args.ToArray());
        Assert.True(options.DisableVSync);
        Assert.Equal(uncapped ? 0 : 240, options.TargetFps);
    }

    [Theory]
    [InlineData(true, 1920, 1080, true)]
    [InlineData(false, 1920, 1080, false)]
    [InlineData(true, 1920, 0, false)]
    public void CustomResolutionReachesStubOnlyWhenEnabledAndValid(bool enabled, int width, int height, bool applied)
    {
        var cfg = new Config { UseCustomRes = enabled, CustomResX = width, CustomResY = height, AdditionalCommandLine = "-skipintro" };
        var options = TerrariaFpsStub.StubLaunchOptions.Parse(ProcessService.BuildStubArgumentList(cfg, "pipe").ToArray());
        Assert.Equal(applied ? width : 0, options.ResolutionWidth);
        Assert.Equal(applied ? height : 0, options.ResolutionHeight);
        Assert.Equal(new[] { "-skipintro" }, options.GameArgs);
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
