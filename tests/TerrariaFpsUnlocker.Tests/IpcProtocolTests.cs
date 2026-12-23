using TerrariaFpsShared;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class IpcProtocolTests
{
    [Fact]
    public void BuildConfig_RoundTripsThroughParser()
    {
        string line = IpcProtocol.BuildConfig(new IpcConfigMessage
        {
            Fps = 165,
            PowerSave = true,
            PowerSaveFps = 25,
            UiFps = 75,
            Interpolation = true,
            InterpolateEntities = false,
            InterpolateGore = true,
            FrameSkipOff = true,
            EnableProfiler = true,
            EnableTileScratch = true,
            EnableNineSliceBatch = true,
            EnableRtStagger = false,
            RtSliceCount = 4,
            EnableGpuLighting = true,
            EnableWaterOpt = false,
            EnableParticleCache = true,
            EnableEntityOpt = false,
            EnableTextCache = true
        });

        var values = new Dictionary<string, string>();
        bool parsed = IpcProtocol.TryParseConfig(line, (k, v) => values[k] = v);

        Assert.True(parsed);
        Assert.Equal(IpcProtocol.Version.ToString(), values["v"]);
        Assert.Equal("165", values["fps"]);
        Assert.Equal("1", values["powersave"]);
        Assert.Equal("25", values["powersavefps"]);
        Assert.Equal("75", values["ui_fps"]);
        Assert.Equal("1", values["interp"]);
        Assert.Equal("0", values["interp_ent"]);
        Assert.Equal("1", values["interp_gore"]);
        Assert.Equal("1", values["frameskip_off"]);
        Assert.Equal("1", values["profiler"]);
        Assert.Equal("1", values["tile_scratch"]);
        Assert.Equal("1", values["nine_slice_batch"]);
        Assert.Equal("0", values["rt_stagger"]);
        Assert.Equal("4", values["rt_slice"]);
        Assert.Equal("1", values["gpu_light"]);
        Assert.Equal("0", values["water_opt"]);
        Assert.Equal("1", values["particle_cache"]);
        Assert.Equal("0", values["entity_opt"]);
        Assert.Equal("1", values["text_cache"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("TELEMETRY|fps=60")]
    [InlineData("CONFIG")]
    [InlineData("CONFIG|novalue|fps=")]
    public void TryParseConfig_RejectsNonConfigOrEmptyKeyValueLines(string line)
    {
        var values = new Dictionary<string, string>();
        bool parsed = IpcProtocol.TryParseConfig(line, (k, v) => values[k] = v);

        Assert.False(parsed);
        Assert.Empty(values);
    }

    [Fact]
    public void BuildTelemetry_SanitizesStatusAndRoundTrips()
    {
        string line = IpcProtocol.BuildTelemetry(new IpcTelemetryMessage
        {
            Fps = 143.96,
            Tps = 60.02,
            Focused = true,
            Menu = false,
            Status = "Active (degraded: foo|bar)\nline2"
        });

        Assert.Single(line.Split('\n'));
        Assert.True(IpcProtocol.TryParseTelemetry(line, out IpcTelemetryMessage parsed));
        Assert.Equal(144.0, parsed.Fps, 1);
        Assert.Equal(60.0, parsed.Tps, 1);
        Assert.True(parsed.Focused);
        Assert.False(parsed.Menu);
        Assert.Contains("degraded", parsed.Status);
        Assert.DoesNotContain("|", parsed.Status.Replace("TELEMETRY", ""));
        Assert.EndsWith("status=Unknown", IpcProtocol.BuildTelemetry(new IpcTelemetryMessage { Status = null! }));
    }

    [Fact]
    public void TryParseTelemetry_UsesDefaultsForMissingKeys()
    {
        Assert.True(IpcProtocol.TryParseTelemetry("TELEMETRY|fps=59.9|status=Active", out IpcTelemetryMessage parsed));
        Assert.Equal(59.9, parsed.Fps, 1);
        Assert.Equal(0, parsed.Tps);
        Assert.True(parsed.Focused);
        Assert.False(parsed.Menu);
        Assert.Equal("Active", parsed.Status);

        Assert.False(IpcProtocol.TryParseTelemetry("CONFIG|fps=60", out _));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    public void TryParseBool_HandlesExpectedValues(string input, bool expected)
    {
        bool ok = IpcProtocol.TryParseBool(input, out bool result);
        if (input == "yes")
        {
            Assert.False(ok);
        }
        else
        {
            Assert.True(ok);
            Assert.Equal(expected, result);
        }
    }
}
