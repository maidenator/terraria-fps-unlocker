using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class FrameProfilerTests
{
    private const long TicksPerSecond = 1_000_000; // 1 tick = 1 microsecond, 1000 ticks = 1 ms

    private static FrameProfilerReport Report(FrameProfiler profiler) => profiler.BuildReportAndReset(
        180, 60, false, "Trippy", TicksPerSecond, new DateTime(2026, 12, 21), 0, 0, 0, 0);

    [Fact]
    public void GroupedCoverage_SubtractsUnionAndExportsAllBucketsAndIdentity()
    {
        var profiler=new FrameProfiler { Enabled=true }; profiler.BeginFrame(0);
        profiler.BeginAt(ProfilePass.CachedEntities,1000);
        profiler.BeginAt(ProfilePass.Particles,2000);
        profiler.EndAt(ProfilePass.CachedEntities,4000);
        profiler.EndAt(ProfilePass.Particles,5000);
        profiler.BeginAt(ProfilePass.Capture,5000);
        profiler.BeginAt(ProfilePass.RenderTargets,5000);
        profiler.BeginAt(ProfilePass.WorldFx,5500);
        profiler.EndAt(ProfilePass.WorldFx,6000);
        profiler.EndAt(ProfilePass.RenderTargets,6500);
        profiler.EndAt(ProfilePass.Capture,7000);
        profiler.BeginAt(ProfilePass.Map,7500); profiler.EndAt(ProfilePass.Map,8000);
        profiler.RecordFrameDraw(10000,TicksPerSecond);
        var report=Report(profiler);
        Assert.Equal(3.5,report.OtherMsPerFrame,3);
        var fields=FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(',')).ToDictionary(x=>x.First,x=>x.Second);
        Assert.Equal("3.000",fields["cached_entities_ms"]);
        Assert.Equal("3.000",fields["particles_ms"]);
        Assert.Equal("2.000",fields["capture_ms"]);
        Assert.Equal("0.500",fields["world_fx_ms"]);
        Assert.Equal("0.500",fields["map_ms"]);
        var slow=FrameProfiler.SlowCsvHeader.Split(',').Zip(report.SlowCsvRows.Trim().Split(',')).ToDictionary(x=>x.First,x=>x.Second);
        Assert.Equal("3.500",slow["other_ms"]);
        Assert.Equal("3.000000",slow["CachedEntities_ms"]);
        Assert.Equal(FrameProfiler.RuntimeBuildId,slow["runtime_build"]);
        Assert.Equal(FrameProfiler.CsvHeader.Split(',').Length,report.CsvRow.Split(',').Length);
        Assert.Equal(FrameProfiler.SlowCsvHeader.Split(',').Length,report.SlowCsvRows.Trim().Split(',').Length);
    }

    [Fact]
    public void TileSetupSamples_ExportAndResetWithoutDoubleCountingOther()
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.BeginFrame(0);
        profiler.BeginAt(ProfilePass.RenderTargets, 0);
        profiler.BeginAt(ProfilePass.SolidSingleTile, 1000);
        var passes = new[] { ProfilePass.SolidScratch, ProfilePass.SolidLayer, ProfilePass.SolidSpecialCache,
            ProfilePass.SolidEffects, ProfilePass.SolidSpecialDraw, ProfilePass.SolidExtraQueue };
        foreach (var pass in passes) { profiler.BeginAt(pass, 1200); profiler.EndAt(pass, 1400); }
        profiler.EndAt(ProfilePass.SolidSingleTile, 4000);
        profiler.EndAt(ProfilePass.RenderTargets, 8000);
        profiler.RecordFrameDraw(10000, TicksPerSecond);
        var report = Report(profiler);
        Assert.Equal(2, report.OtherMsPerFrame, 3);
        var fields = FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(',')).ToDictionary(x=>x.First,x=>x.Second);
        var slow = FrameProfiler.SlowCsvHeader.Split(',').Zip(report.SlowCsvRows.Trim().Split(',')).ToDictionary(x=>x.First,x=>x.Second);
        Assert.Equal("3.000000", fields["sampleSingleTile_avg_ms"]);
        Assert.Equal("3.000000", slow["sampleSingleTile_ms"]);
        foreach (var pass in passes)
        {
            string name = FrameProfiler.GetPassName(pass);
            Assert.Equal("0.200000", fields[name+"_avg_ms"]);
            Assert.Equal("1", fields[name+"_n"]);
            Assert.Equal("0.200000", slow[name+"_ms"]);
        }
        var reset = Report(profiler);
        fields = FrameProfiler.CsvHeader.Split(',').Zip(reset.CsvRow.Split(',')).ToDictionary(x=>x.First,x=>x.Second);
        Assert.Equal("0", fields["sampleSingleTile_n"]);
        foreach (var pass in passes) Assert.Equal("0", fields[FrameProfiler.GetPassName(pass)+"_n"]);
    }

    [Fact]
    public void TileDetails_KeepLayersSeparateWithoutChangingAggregateOrOther()
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.BeginFrame(0);
        profiler.BeginAt(ProfilePass.RenderTargets, 0);
        profiler.BeginAt(ProfilePass.RtTiles, 0);
        profiler.BeginAt(ProfilePass.RtSolidTiles, 0);
        profiler.BeginAt(ProfilePass.TileDrawCore, 0);
        profiler.EndAt(ProfilePass.TileDrawCore, 4_000);
        profiler.BeginAt(ProfilePass.TileFlush, 4_000);
        profiler.EndAt(ProfilePass.TileFlush, 6_000);
        profiler.EndAt(ProfilePass.RtSolidTiles, 6_000);
        profiler.EndAt(ProfilePass.RtTiles, 6_000);
        profiler.BeginAt(ProfilePass.RtTiles, 6_000);
        profiler.BeginAt(ProfilePass.RtNonSolidTiles, 6_000);
        profiler.EndAt(ProfilePass.RtNonSolidTiles, 8_000);
        profiler.EndAt(ProfilePass.RtTiles, 8_000);
        profiler.EndAt(ProfilePass.RenderTargets, 8_000);
        profiler.RecordFrameDraw(10_000, TicksPerSecond);
        var report = Report(profiler);
        Assert.Equal(2, report.OtherMsPerFrame, 3);
        Assert.Contains("rtTiles=4.00(6.00/2)", report.RenderTargetsLine);
        Assert.Contains("rtSolid=6.000(6.000/1)", report.RenderDetailsLine);
        Assert.Contains("rtNonSolid=2.000(2.000/1)", report.RenderDetailsLine);
        Assert.Contains("tileCore=4.000", report.SlowFramesLines);
        Assert.Contains("tileFlush=2.000", report.SlowFramesLines);
        Assert.Equal(FrameProfiler.CsvHeader.Split(',').Length, report.CsvRow.Split(',').Length);
        Assert.Equal(FrameProfiler.SlowCsvHeader.Split(',').Length, report.SlowCsvRows.Split(',').Length);
    }

    [Fact]
    public void ScratchToggle_DiscardsMixedWindowAndLabelsNextCleanWindow()
    {
        var profiler = new FrameProfiler { Enabled = true };
        long second = System.Diagnostics.Stopwatch.Frequency;
        profiler.ObserveContext(true, false, false, 3, 0, false);
        Report(profiler);
        profiler.ObserveContext(true, false, false, 3, 3 * second, true);
        Assert.True(Report(profiler).Exclusion.HasFlag(ProfileExclusion.Transition));
        profiler.ObserveContext(true, false, false, 3, 6 * second, true);
        var clean = Report(profiler);
        Assert.Equal(ProfileExclusion.None, clean.Exclusion);
        var fields = FrameProfiler.CsvHeader.Split(',').Zip(clean.CsvRow.Split(',')).ToDictionary(x => x.First, x => x.Second);
        Assert.Equal("1", fields["tile_scratch"]);
    }

    [Fact]
    public void NineSliceToggle_DiscardsMixedWindowAndLabelsEffectiveState()
    {
        var profiler = new FrameProfiler { Enabled = true };
        long second = System.Diagnostics.Stopwatch.Frequency;
        profiler.ObserveContext(true, false, false, 3, 0, true, false);
        Report(profiler);
        profiler.ObserveContext(true, false, false, 3, 3 * second, true, true);
        Assert.True(Report(profiler).Exclusion.HasFlag(ProfileExclusion.Transition));
        profiler.ObserveContext(true, false, false, 3, 6 * second, true, true);
        var report = Report(profiler);
        var fields = FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(',')).ToDictionary(x => x.First, x => x.Second);
        Assert.Equal(ProfileExclusion.None, report.Exclusion);
        Assert.Equal("1", fields["nine_slice_batch"]);
    }

    [Fact]
    public void Context_DiscardsWholeWindowEvenWhenFocusReturnsBeforeNextDraw()
    {
        var profiler = new FrameProfiler { Enabled = true };
        long second = System.Diagnostics.Stopwatch.Frequency;
        profiler.ObserveContext(true, false, false, 1, 0);
        Report(profiler); // First partial window / startup warmup.
        profiler.ObserveContext(true, false, false, 1, 3 * second);
        profiler.RecordFrameDraw(10_000, TicksPerSecond);
        Assert.Equal(ProfileExclusion.None, Report(profiler).Exclusion);

        profiler.ObserveContext(false, false, false, 1, 4 * second);
        profiler.ObserveContext(true, false, false, 1, 5 * second);
        profiler.RecordFrameDraw(10_000, TicksPerSecond);
        var discarded = Report(profiler);
        Assert.True(discarded.Exclusion.HasFlag(ProfileExclusion.Unfocused));
        Assert.True(discarded.Exclusion.HasFlag(ProfileExclusion.Transition));
        Assert.Contains(",1,discarded,", discarded.CsvRow);

        profiler.ObserveContext(true, false, false, 1, 8 * second);
        profiler.RecordFrameDraw(2_000, TicksPerSecond);
        Assert.Equal(ProfileExclusion.None, Report(profiler).Exclusion);
    }

    [Fact]
    public void Context_RejectsMenuSplashLightingTransitionsWarmupAndFailedDraws()
    {
        var profiler = new FrameProfiler { Enabled = true };
        long second = System.Diagnostics.Stopwatch.Frequency;
        profiler.ObserveContext(true, true, true, 0, 0);
        var splash = Report(profiler);
        Assert.True(splash.Exclusion.HasFlag(ProfileExclusion.Menu));
        Assert.True(splash.Exclusion.HasFlag(ProfileExclusion.Splash));
        profiler.ObserveContext(true, false, false, 0, 3 * second);
        Report(profiler);
        profiler.ObserveContext(true, false, false, 0, 4 * second);
        Assert.Equal(ProfileExclusion.Warmup, Report(profiler).Exclusion);
        profiler.ObserveContext(true, false, false, 1, 6 * second);
        Assert.True(Report(profiler).Exclusion.HasFlag(ProfileExclusion.Transition));
        profiler.RejectDraw();
        Assert.Equal(ProfileExclusion.DrawException, Report(profiler).Exclusion);
        profiler.RejectContext();
        Assert.Equal(ProfileExclusion.ContextUnavailable, Report(profiler).Exclusion);
    }

    [Fact]
    public void OverlappingCategories_SubtractUnionFromOther()
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.BeginFrame(0);
        profiler.BeginAt(ProfilePass.RenderTargets, 0);
        profiler.BeginAt(ProfilePass.WaterDraw, 2_000);
        profiler.EndAt(ProfilePass.WaterDraw, 5_000);
        profiler.EndAt(ProfilePass.RenderTargets, 6_000);
        profiler.RecordFrameDraw(10_000, TicksPerSecond);
        var report = Report(profiler);
        Assert.Equal(4, report.OtherMsPerFrame, 3);
        Assert.Contains("RT=6.000", report.SlowFramesLines);
        Assert.Contains("Water=3.000", report.SlowFramesLines);
        Assert.Contains("Other=4.000", report.SlowFramesLines);
    }

    [Fact]
    public void SlowFrames_KeepEightWorstWithTheirOwnPassesAndRedrawReasons()
    {
        var profiler = new FrameProfiler { Enabled = true };
        for (int frame = 1; frame <= 10; frame++)
        {
            profiler.BeginFrame(frame * 100_000);
            profiler.RecordTileRedraw(TileRedrawReason.Scheduled | TileRedrawReason.Offscreen);
            profiler.BeginAt(ProfilePass.RtTiles, frame * 100_000);
            profiler.EndAt(ProfilePass.RtTiles, frame * 100_000 + frame * 1_000);
            profiler.RecordFrameDraw((20 - frame) * 1_000, TicksPerSecond);
        }
        var report = Report(profiler);
        string[] lines = report.SlowFramesLines.Split(Environment.NewLine);
        Assert.Equal(8, lines.Length);
        Assert.Contains("frame=1 startTicks=100000 draw=19.000ms", lines[0]);
        Assert.Contains("rtTiles=1.000", lines[0]);
        Assert.Contains("tileReasons=Scheduled, Offscreen", lines[0]);
        Assert.DoesNotContain("frame=10 ", report.SlowFramesLines);
        var csvLines = report.SlowCsvRows.Split(Environment.NewLine);
        Assert.Equal(8, csvLines.Length);
        Assert.All(csvLines, line => Assert.Equal(FrameProfiler.SlowCsvHeader.Split(',').Length, line.Split(',').Length));

        // Report boundaries clear snapshots; the frame identifier remains monotonic.
        profiler.BeginFrame(2_000_000);
        profiler.BeginAt(ProfilePass.Ui, 0);
        profiler.EndAt(ProfilePass.Ui, 9_000);
        profiler.RecordFrameDraw(10_000, TicksPerSecond);
        var next = Report(profiler);
        Assert.Contains("frame=11 ", next.SlowFramesLines);
        Assert.Contains("UI=9.000", next.SlowFramesLines);
        Assert.DoesNotContain("rtTiles=", next.SlowFramesLines);
        Assert.Contains("tileReasons=0", next.SlowFramesLines);
    }

    [Fact]
    public void CaptureHotPath_DoesNotAllocateAfterInitialization()
    {
        var profiler = new FrameProfiler { Enabled = true };
        for (int i = 0; i < 20; i++) Capture(i); // JIT all paths, including replacing a slow snapshot.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 20; i < 1020; i++) Capture(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Capture(int i)
        {
            profiler.ObserveContext(true, false, false, 0, i * System.Diagnostics.Stopwatch.Frequency);
            profiler.BeginFrame(i);
            profiler.RecordTileRedraw(TileRedrawReason.Forced);
            profiler.BeginAt(ProfilePass.RenderTargets, 0);
            profiler.BeginAt(ProfilePass.RtTiles, 100);
            profiler.EndAt(ProfilePass.RtTiles, 2_000);
            profiler.EndAt(ProfilePass.RenderTargets, 5_000);
            profiler.RecordFrameDraw(10_000 + i, TicksPerSecond);
        }
    }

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
            Assert.True(writer.Flush(2000));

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

    [Fact]
    public void SlowCsvWriter_InitializesEmptyCaptureWithoutLeavingPreviousSessionRows()
    {
        string path = Path.Combine(Path.GetTempPath(), "terraria-slow-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            File.WriteAllText(path, "old capture");
            var writer = new ProfilerCsvWriter(path, FrameProfiler.SlowCsvHeader);
            writer.WriteRow(string.Empty);
            Assert.True(writer.Flush(2000));
            Assert.Equal(new[] { FrameProfiler.SlowCsvHeader }, File.ReadAllLines(path));
            writer.WriteRow("new frame");
            writer.WriteRow(string.Empty);
            Assert.True(writer.Flush(2000));
            Assert.Equal(new[] { FrameProfiler.SlowCsvHeader, "new frame" }, File.ReadAllLines(path));
        }
        finally { File.Delete(path); }
    }
}
