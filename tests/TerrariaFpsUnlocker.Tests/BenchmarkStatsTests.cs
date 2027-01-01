using System.IO;
using System.Text.Json;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class BenchmarkStatsTests
{
    [Fact]
    public void ComputeSummary_CalculatesExactPercentilesAndLows()
    {
        const long freq = 10_000_000; // 10,000 ticks = 1 ms
        var stats = new BenchmarkStats(capacity: 256);
        long t = 1_000_000;
        stats.Start(t);

        // First frame anchors previous timestamp
        stats.RecordFrame(t, 20_000, 0, focused: true);

        // 98 frames at 5.0 ms (2.0 ms draw), 1 frame at 15.0 ms (10.0 ms draw), 1 frame at 25.0 ms (20.0 ms draw)
        for (int i = 0; i < 98; i++)
        {
            t += 50_000;
            stats.RecordFrame(t, 20_000, (uint)(i % 3 == 0 ? 1 : 0), focused: true);
        }

        t += 150_000;
        stats.RecordFrame(t, 100_000, 1, focused: true);

        t += 250_000;
        stats.RecordFrame(t, 200_000, 1, focused: false);

        BenchmarkSummary s = stats.ComputeSummary(freq, t);

        Assert.Equal(100, s.FrameCount);
        Assert.Equal(1, s.UnfocusedFrames);
        Assert.Equal(5.0, s.FrameMinMs, 2);
        Assert.Equal(5.0, s.FrameP50Ms, 2);
        Assert.Equal(25.0, s.FrameMaxMs, 2);
        Assert.Equal(2, s.FrameOver8Ms);
        Assert.Equal(2, s.FrameOver12Ms);
        Assert.Equal(1, s.FrameOver16Ms);
        Assert.Equal(1, s.FrameOver20Ms);
        Assert.Equal(40.0, s.OnePercentLowFps, 1); // slowest 1 of 100 frames is 25ms -> 40 FPS
        Assert.Equal(2.0, s.DrawP50Ms, 2);
        Assert.Equal(20.0, s.DrawMaxMs, 2);
    }

    [Fact]
    public void WriteArtifacts_WritesValidJsonAndCsv()
    {
        const long freq = 10_000_000;
        var stats = new BenchmarkStats(capacity: 32);
        long t = 500_000;
        stats.Start(t);
        stats.RecordFrame(t, 10_000, 0, focused: true);
        stats.RecordFrame(t + 60_000, 25_000, 1, focused: true);
        stats.RecordFrame(t + 120_000, 30_000, 0, focused: true);

        BenchmarkSummary summary = stats.ComputeSummary(freq, t + 120_000);
        var meta = new BenchmarkRunMetadata
        {
            TimestampUtc = "2026-12-22T12:00:00.000Z",
            Tag = "unit-test",
            Mode = "minecart",
            PlayerName = "KayZo",
            WorldName = "FPS_Benchmark_1462_Heavy",
            LightingMode = "Color",
            TargetFps = 177,
            DisableVSync = true,
            EnableInterpolation = true,
            WarmupSeconds = 6,
            DurationSeconds = 25,
            HookStatus = "Active"
        };

        string tempDir = Path.Combine(Path.GetTempPath(), "tfu-bench-test-" + System.Guid.NewGuid().ToString("N"));
        try
        {
            stats.WriteArtifacts(tempDir, freq, summary, meta);

            string jsonText = File.ReadAllText(Path.Combine(tempDir, "bench-summary.json"));
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            Assert.Equal("minecart", doc.RootElement.GetProperty("mode").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("frames").GetInt32());
            Assert.Equal(6.0, doc.RootElement.GetProperty("frame_avg_ms").GetDouble(), 2);

            string[] csvLines = File.ReadAllLines(Path.Combine(tempDir, "bench-frames.csv"));
            Assert.Equal(3, csvLines.Length);
            Assert.Equal("frame,elapsed_ms,frame_ms,draw_ms,tick_delta", csvLines[0]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void BenchLaunchOptions_SupportsWalkStraightAndHideUi()
    {
        Assert.True(BenchLaunchOptions.IsValidMode("walk-straight"));
        Assert.True(BenchLaunchOptions.IsValidMode("WALK-STRAIGHT"));
        Assert.Equal("walk-straight", BenchLaunchOptions.NormalizeMode("  WALK-STRAIGHT "));

        StubLaunchOptions parsed = StubLaunchOptions.Parse(new[]
        {
            "--bench", "walk-straight",
            "--bench-chaos", "1",
            "--bench-hide-ui", "1",
            "--bench-warmup", "4",
            "--bench-duration", "20"
        });

        Assert.NotNull(parsed.Bench);
        Assert.True(parsed.Bench!.Enabled);
        Assert.Equal("walk-straight", parsed.Bench.Mode);
        Assert.True(parsed.Bench.TriggerChaos);
        Assert.True(parsed.Bench.HideUi);
        Assert.Equal(4, parsed.Bench.WarmupSeconds);
        Assert.Equal(20, parsed.Bench.DurationSeconds);
    }
}
