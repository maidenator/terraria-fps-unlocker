using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class FrameProfilerTests
{
    private const long TicksPerSecond = 1_000_000; // 1 tick = 1 microsecond, 1000 ticks = 1 ms

    [Fact]
    public void Report_ComputesPerPassAveragesOtherResidualAndSortsDescending()
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.Reset();

        // 2 frames, each 10.0 ms DoDraw
        profiler.RecordFrameDraw(10_000, TicksPerSecond);
        profiler.RecordFrameDraw(10_000, TicksPerSecond);

        // Top-level passes: TilesDraw = 4.0ms total (2.0ms/f), RenderTargets = 6.0ms total (3.0ms/f), Ui = 2.0ms total (1.0ms/f)
        // Expected Other = 10.0 - (2.0 + 3.0 + 1.0) = 4.0ms/f
        profiler.BeginAt(ProfilePass.TilesDraw, 0);
        profiler.EndAt(ProfilePass.TilesDraw, 1_500);
        profiler.BeginAt(ProfilePass.TilesDraw, 2_000);
        profiler.EndAt(ProfilePass.TilesDraw, 4_500); // 2.5ms max

        profiler.BeginAt(ProfilePass.RenderTargets, 10_000);
        // Sub-pass inside RenderTargets MUST NOT be subtracted from Other
        profiler.BeginAt(ProfilePass.RtTiles, 10_500);
        profiler.EndAt(ProfilePass.RtTiles, 14_500); // 4.0ms
        profiler.EndAt(ProfilePass.RenderTargets, 16_000); // 6.0ms

        profiler.BeginAt(ProfilePass.Ui, 20_000);
        profiler.EndAt(ProfilePass.Ui, 22_000);

        // Logic tick outside DoDraw MUST NOT be subtracted from Other
        profiler.BeginAt(ProfilePass.DoUpdateInWorld, 30_000);
        profiler.EndAt(ProfilePass.DoUpdateInWorld, 35_000);

        FrameProfilerReport report = profiler.BuildReportAndReset(
            fps: 180.0,
            tps: 60.0,
            inMenu: false,
            lightingMode: "Color",
            ticksPerSecond: TicksPerSecond,
            timestamp: new DateTime(2026, 12, 20, 16, 0, 0),
            gc0: 10,
            gc1: 2,
            gc2: 1,
            managedBytes: 50 * 1024 * 1024);

        Assert.Equal(2, report.FrameCount);
        Assert.Equal(10.0, report.DrawAvgMs, 3);
        Assert.Equal(10.0, report.DrawMaxMs, 3);
        Assert.Equal(4.0, report.OtherMsPerFrame, 3);
        Assert.Equal(1, report.UpdateCalls);
        Assert.Equal(5.0, report.UpdateAvgMs, 3);
        Assert.Equal(5.0, report.UpdateMaxMs, 3);

        // Descending sort: RT (3.00) before TilesDraw (2.00) before UI (1.00)
        int rtPos = report.PassesLine.IndexOf("RT=3.00(6.00/1)", StringComparison.Ordinal);
        int tilesPos = report.PassesLine.IndexOf("TilesDraw=2.00(2.50/2)", StringComparison.Ordinal);
        int uiPos = report.PassesLine.IndexOf("UI=1.00(2.00/1)", StringComparison.Ordinal);
        Assert.True(rtPos > 0 && tilesPos > rtPos && uiPos > tilesPos, report.PassesLine);
        Assert.Contains("Other=4.00", report.PassesLine);
        Assert.Contains("rtTiles=4.00(4.00/1)", report.RenderTargetsLine);

        // CSV header and row column counts must match exactly
        int headerCols = FrameProfiler.CsvHeader.Split(',').Length;
        int rowCols = report.CsvRow.Split(',').Length;
        Assert.Equal(headerCols, rowCols);
    }

    [Fact]
    public void ReentrancyDepthGuard_DoesNotDoubleCountNestedCalls()
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.RecordFrameDraw(10_000, TicksPerSecond);

        profiler.BeginAt(ProfilePass.Filters, 1_000);
        profiler.BeginAt(ProfilePass.Filters, 2_000); // nested call
        profiler.EndAt(ProfilePass.Filters, 4_000);
        profiler.EndAt(ProfilePass.Filters, 6_000); // outer duration = 5.0ms, 1 call

        FrameProfilerReport report = profiler.BuildReportAndReset(
            120, 60, false, "Color", TicksPerSecond, DateTime.UtcNow, 0, 0, 0, 0);

        Assert.Contains("Filters=5.00(5.00/1)", report.PassesLine);
        Assert.Equal(5.0, report.OtherMsPerFrame, 3);
    }

    [Fact]
    public void Percentiles_ComputeP95P99AndMaxAcrossRingWraparound()
    {
        var profiler = new FrameProfiler { Enabled = true };

        // Push 600 frames (>512 ring capacity): first 88 are 50ms spikes (evicted from ring),
        // last 512 are 1..512 ms? Use 0.1..51.2 ms in order (wait: test exact known values).
        for (int i = 0; i < 88; i++)
        {
            profiler.RecordFrameDraw(99_000, TicksPerSecond); // 99ms (evicted from ring, still tracked in window Max)
        }
        for (int i = 1; i <= 512; i++)
        {
            profiler.RecordFrameDraw(i * 100, TicksPerSecond); // 0.1ms .. 51.2ms
        }

        FrameProfilerReport report = profiler.BuildReportAndReset(
            144, 60, false, "Color", TicksPerSecond, DateTime.UtcNow, 0, 0, 0, 0);

        Assert.Equal(600, report.FrameCount);
        Assert.Equal(99.0, report.DrawMaxMs, 2);
        // 95% of 512 = ceil(486.4) = 487th element = 48.7ms
        Assert.Equal(48.7, report.DrawP95Ms, 2);
        // 99% of 512 = ceil(506.88) = 507th element = 50.7ms
        Assert.Equal(50.7, report.DrawP99Ms, 2);
    }

    [Fact]
    public void DisabledProfiler_IsNoOp_AndReportResetsWindowAndTracksGcDeltas()
    {
        var profiler = new FrameProfiler { Enabled = false };
        profiler.Begin(ProfilePass.TilesDraw);
        profiler.End(ProfilePass.TilesDraw);
        profiler.RecordFrameDraw(5_000);

        FrameProfilerReport first = profiler.BuildReportAndReset(
            60, 60, true, "Color", TicksPerSecond, DateTime.UtcNow, 5, 2, 1, 10 * 1024 * 1024);

        Assert.Equal(0, first.FrameCount);
        Assert.Equal(0, first.Gc0Delta);

        profiler.Enabled = true;
        profiler.RecordFrameDraw(4_000, TicksPerSecond);
        FrameProfilerReport second = profiler.BuildReportAndReset(
            180, 60, false, "Color", TicksPerSecond, DateTime.UtcNow, 8, 3, 1, 14 * 1024 * 1024);

        Assert.Equal(1, second.FrameCount);
        Assert.Equal(3, second.Gc0Delta);
        Assert.Equal(1, second.Gc1Delta);
        Assert.Equal(0, second.Gc2Delta);
        Assert.Contains("gc=(3/1/0 +4.0MB)", second.SummaryLine);

        // Next window starts fresh
        FrameProfilerReport third = profiler.BuildReportAndReset(
            180, 60, false, "Color", TicksPerSecond, DateTime.UtcNow, 8, 3, 1, 14 * 1024 * 1024);
        Assert.Equal(0, third.FrameCount);
        Assert.Equal(0.0, third.DrawAvgMs, 3);
    }

    [Fact]
    public void CsvWriter_WritesHeaderOnceAndAppendsRows()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "terraria-fps-prof-test-" + Guid.NewGuid().ToString("N"));
        string csvPath = Path.Combine(tempDir, "profiler.csv");
        try
        {
            var writer = new ProfilerCsvWriter(csvPath);
            writer.WriteRow("row1");
            writer.WriteRow("row2");

            string[] lines = File.ReadAllLines(csvPath);
            Assert.Equal(3, lines.Length);
            Assert.Equal(FrameProfiler.CsvHeader, lines[0]);
            Assert.Equal("row1", lines[1]);
            Assert.Equal("row2", lines[2]);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
