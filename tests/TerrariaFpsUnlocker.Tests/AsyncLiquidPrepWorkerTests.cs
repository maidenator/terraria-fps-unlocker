using System.Runtime.InteropServices;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class AsyncLiquidPrepWorkerTests
{
    private static LiquidTileCell MakeWater(byte level = 255, bool hasWall = false) => new()
    {
        Liquid = level,
        LiquidType = LiquidTileCell.LiquidWater,
        Flags = hasWall ? LiquidTileCell.FlagHasWall : (byte)0
    };

    private static LiquidTileCell MakeLiquid(byte type, byte level = 255, bool hasWall = false) => new()
    {
        Liquid = level,
        LiquidType = type,
        Flags = hasWall ? LiquidTileCell.FlagHasWall : (byte)0
    };

    private static LiquidTileCell MakeSolid(byte trappedLiquid = 0, bool hasWall = false) => new()
    {
        Liquid = trappedLiquid,
        LiquidType = LiquidTileCell.LiquidWater,
        Flags = (byte)(LiquidTileCell.FlagActive | LiquidTileCell.FlagSolid | (hasWall ? LiquidTileCell.FlagHasWall : 0))
    };

    private static LiquidTileCell MakeHalfBrick(byte liquid = 0) => new()
    {
        Liquid = liquid,
        LiquidType = LiquidTileCell.LiquidWater,
        Flags = (byte)(LiquidTileCell.FlagActive | LiquidTileCell.FlagSolid | LiquidTileCell.FlagHalfBrick)
    };

    private static PreparedLiquidCell[] RunPure(LiquidTileCell[] grid, int w, int h, out int visibleCount, out bool hasShimmer)
    {
        var output = new PreparedLiquidCell[w * h];
        var scratch = new AsyncLiquidPrepWorker.LiquidWorkCell[w * h];
        AsyncLiquidPrepWorker.ComputePreparedCells(grid, w, h, output, scratch, null, out visibleCount, out hasShimmer);
        return output;
    }

    [Fact]
    public void LiquidTileCell_IsCompactFourBytes()
    {
        Assert.Equal(4, Marshal.SizeOf(typeof(LiquidTileCell)));
    }

    [Fact]
    public void EmptyTiles_ProduceZeroVisibleCells()
    {
        const int w = 5;
        const int h = 5;
        var grid = new LiquidTileCell[w * h];

        PreparedLiquidCell[] result = RunPure(grid, w, h, out int visibleCount, out bool hasShimmer);

        Assert.Equal(0, visibleCount);
        Assert.False(hasShimmer);
        for (int i = 0; i < result.Length; i++)
        {
            Assert.False(result[i].IsVisible);
            Assert.Equal(0f, result[i].Opacity);
            Assert.Equal(0, result[i].VisibleSidesMask);
            Assert.Equal(0f, result[i].VisibleLeftWall);
            Assert.Equal(0f, result[i].VisibleRightWall);
            Assert.Equal(0f, result[i].VisibleTopWall);
            Assert.Equal(0f, result[i].VisibleBottomWall);
        }
    }

    [Fact]
    public void SubmergedAndSurfaceTiles_ComputeVisibilitySidesAndSmoothing()
    {
        // 5x4 grid:
        // y=0: air
        // y=1: water surface (levels 255, 128, 128, 128, 64 across x=0..4)
        // y=2: full submerged water across x=0..4
        // y=3: full submerged water across x=0..4
        const int w = 5;
        const int h = 4;
        var grid = new LiquidTileCell[w * h];

        byte[] surfaceLevels = { 255, 128, 128, 128, 64 };
        for (int x = 0; x < w; x++)
        {
            grid[AsyncLiquidPrepWorker.CellIndex(x, 1, h)] = MakeWater(surfaceLevels[x], hasWall: x == 2);
            grid[AsyncLiquidPrepWorker.CellIndex(x, 2, h)] = MakeWater(255, hasWall: true);
            grid[AsyncLiquidPrepWorker.CellIndex(x, 3, h)] = MakeWater(255, hasWall: false);
        }

        PreparedLiquidCell[] result = RunPure(grid, w, h, out int visibleCount, out bool hasShimmer);

        Assert.Equal(15, visibleCount);
        Assert.False(hasShimmer);

        // Air row stays invisible
        Assert.False(result[AsyncLiquidPrepWorker.CellIndex(2, 0, h)].IsVisible);

        // Flat center surface tile (x=2, y=1): neighbors are also 128, so exact top wall = 1 - 128/255
        PreparedLiquidCell centerSurface = result[AsyncLiquidPrepWorker.CellIndex(2, 1, h)];
        Assert.True(centerSurface.IsVisible);
        Assert.True(centerSurface.IsSurfaceLiquid);
        Assert.True(centerSurface.HasWall);
        Assert.Equal(PreparedLiquidCell.SideTop, centerSurface.VisibleSidesMask);
        Assert.Equal((double)(1f - (128f / 255f)), (double)centerSurface.VisibleTopWall, precision: 4);
        Assert.Equal(1f, centerSurface.VisibleBottomWall);
        Assert.Equal((double)AsyncLiquidPrepWorker.DefaultWaterOpacity, (double)centerSurface.Opacity, precision: 4);

        // Neighbor smoothing: x=1 (128 between 255 and 128) is higher (smaller TopWall) than flat x=2,
        // and x=3 (128 between 128 and 64) is lower (larger TopWall) than flat x=2.
        PreparedLiquidCell leftSmooth = result[AsyncLiquidPrepWorker.CellIndex(1, 1, h)];
        PreparedLiquidCell rightSmooth = result[AsyncLiquidPrepWorker.CellIndex(3, 1, h)];
        Assert.True(leftSmooth.VisibleTopWall < centerSurface.VisibleTopWall);
        Assert.True(rightSmooth.VisibleTopWall > centerSurface.VisibleTopWall);

        // Interior submerged tile (x=2, y=2): surrounded by water on all 4 sides -> no exposed sides, full [0..1]
        PreparedLiquidCell submerged = result[AsyncLiquidPrepWorker.CellIndex(2, 2, h)];
        Assert.True(submerged.IsVisible);
        Assert.False(submerged.IsSurfaceLiquid);
        Assert.True(submerged.HasWall);
        Assert.Equal(0, submerged.VisibleSidesMask);
        Assert.Equal(0f, submerged.VisibleTopWall);
        Assert.Equal(1f, submerged.VisibleBottomWall);
        Assert.Equal(0f, submerged.VisibleLeftWall);
        Assert.Equal(1f, submerged.VisibleRightWall);
    }

    [Fact]
    public void ShallowSurfacePuddle_ClampsToMinLiquidSize()
    {
        const int w = 3;
        const int h = 3;
        var grid = new LiquidTileCell[w * h];
        grid[AsyncLiquidPrepWorker.CellIndex(1, 1, h)] = MakeWater(level: 8);

        PreparedLiquidCell[] result = RunPure(grid, w, h, out int visibleCount, out _);

        Assert.Equal(1, visibleCount);
        PreparedLiquidCell puddle = result[AsyncLiquidPrepWorker.CellIndex(1, 1, h)];
        Assert.True(puddle.IsVisible);
        Assert.True(puddle.IsSurfaceLiquid);
        Assert.Equal((double)(1f - AsyncLiquidPrepWorker.MinLiquidSize), (double)puddle.VisibleTopWall, precision: 4);
        Assert.Equal(
            (byte)(PreparedLiquidCell.SideLeft | PreparedLiquidCell.SideRight | PreparedLiquidCell.SideTop | PreparedLiquidCell.SideBottom),
            puddle.VisibleSidesMask);
    }

    [Fact]
    public void SolidNeighborClipping_OccludesTrappedLiquidClipsEdgesAndHalfBricks()
    {
        // 5x5 grid:
        // (1,1) = solid ceiling with trapped liquid (must stay invisible)
        // (0,2) = solid left wall
        // (1,2) = water bounded by solid ceiling, left wall, right wall, and half-brick floor at (1,3)
        // (2,2) = solid right wall
        // (1,3) = half-brick below water -> top half fills [0.0, 0.5]
        const int w = 5;
        const int h = 5;
        var grid = new LiquidTileCell[w * h];

        grid[AsyncLiquidPrepWorker.CellIndex(1, 1, h)] = MakeSolid(trappedLiquid: 255);
        grid[AsyncLiquidPrepWorker.CellIndex(0, 2, h)] = MakeSolid();
        grid[AsyncLiquidPrepWorker.CellIndex(1, 2, h)] = MakeWater(255);
        grid[AsyncLiquidPrepWorker.CellIndex(2, 2, h)] = MakeSolid();
        grid[AsyncLiquidPrepWorker.CellIndex(1, 3, h)] = MakeHalfBrick();

        PreparedLiquidCell[] result = RunPure(grid, w, h, out int visibleCount, out _);

        // Solid block with trapped liquid is occluded
        Assert.False(result[AsyncLiquidPrepWorker.CellIndex(1, 1, h)].IsVisible);

        // Enclosed water cell has top, left, right clipped by solids and bottom connected to half-brick water
        PreparedLiquidCell enclosed = result[AsyncLiquidPrepWorker.CellIndex(1, 2, h)];
        Assert.True(enclosed.IsVisible);
        Assert.False(enclosed.IsSurfaceLiquid);
        Assert.Equal(0, enclosed.VisibleSidesMask);
        Assert.Equal(0f, enclosed.VisibleTopWall);
        Assert.Equal(1f, enclosed.VisibleBottomWall);

        // Half-brick below water fills only the upper half [0.0..0.5] and clips its bottom side
        PreparedLiquidCell halfBrick = result[AsyncLiquidPrepWorker.CellIndex(1, 3, h)];
        Assert.True(halfBrick.IsVisible);
        Assert.Equal(0f, halfBrick.VisibleTopWall);
        Assert.Equal(0.5f, halfBrick.VisibleBottomWall);
        Assert.Equal(0, halfBrick.VisibleSidesMask & PreparedLiquidCell.SideBottom);
        Assert.Equal(2, visibleCount);
    }

    [Fact]
    public void LiquidTypes_AssignWaterLavaHoneyAndShimmerOpacitiesAndFlags()
    {
        const int w = 4;
        const int h = 1;
        var grid = new LiquidTileCell[w * h];
        grid[AsyncLiquidPrepWorker.CellIndex(0, 0, h)] = MakeLiquid(LiquidTileCell.LiquidWater, 255);
        grid[AsyncLiquidPrepWorker.CellIndex(1, 0, h)] = MakeLiquid(LiquidTileCell.LiquidLava, 255);
        grid[AsyncLiquidPrepWorker.CellIndex(2, 0, h)] = MakeLiquid(LiquidTileCell.LiquidHoney, 255);
        grid[AsyncLiquidPrepWorker.CellIndex(3, 0, h)] = MakeLiquid(LiquidTileCell.LiquidShimmer, 255);

        PreparedLiquidCell[] result = RunPure(grid, w, h, out int visibleCount, out bool hasShimmer);

        Assert.Equal(4, visibleCount);
        Assert.True(hasShimmer);

        Assert.Equal(LiquidTileCell.LiquidWater, result[0].Type);
        Assert.Equal((double)AsyncLiquidPrepWorker.DefaultWaterOpacity, (double)result[0].Opacity, precision: 4);

        Assert.Equal(LiquidTileCell.LiquidLava, result[1].Type);
        Assert.Equal((double)AsyncLiquidPrepWorker.DefaultLavaOpacity, (double)result[1].Opacity, precision: 4);

        Assert.Equal(LiquidTileCell.LiquidHoney, result[2].Type);
        Assert.Equal((double)AsyncLiquidPrepWorker.DefaultHoneyOpacity, (double)result[2].Opacity, precision: 4);

        Assert.Equal(LiquidTileCell.LiquidShimmer, result[3].Type);
        Assert.Equal((double)AsyncLiquidPrepWorker.DefaultShimmerOpacity, (double)result[3].Opacity, precision: 4);
    }

    [Fact]
    public void DoubleBufferedWorker_SwapsAcrossTwoPreallocatedBuffersWithoutReallocation()
    {
        using var worker = new AsyncLiquidPrepWorker(maxWidth: 32, maxHeight: 32, maxCells: 32 * 32);

        const int w = 4;
        const int h = 4;
        var gridA = new LiquidTileCell[w * h];
        gridA[AsyncLiquidPrepWorker.CellIndex(1, 1, h)] = MakeLiquid(LiquidTileCell.LiquidWater, 255);

        var gridB = new LiquidTileCell[w * h];
        gridB[AsyncLiquidPrepWorker.CellIndex(2, 2, h)] = MakeLiquid(LiquidTileCell.LiquidLava, 255);

        var gridC = new LiquidTileCell[w * h];
        gridC[AsyncLiquidPrepWorker.CellIndex(0, 0, h)] = MakeLiquid(LiquidTileCell.LiquidHoney, 255);

        // Snapshot 1 -> buffer slot 0
        Assert.True(worker.SubmitSnapshot(gridA, w, h, 10, 20, w, h, animFrame: 1, tick: 100));
        Assert.True(worker.WaitForIdle(1000));
        Assert.True(worker.TryConsumeMatching(10, 20, w, h, animFrame: 1, tick: 100, out PreparedLiquidResult resA));
        Assert.Equal(1, resA.VisibleCount);
        Assert.Equal(LiquidTileCell.LiquidWater, resA.Cells[AsyncLiquidPrepWorker.CellIndex(1, 1, h)].Type);

        // Snapshot 2 -> swaps to buffer slot 1 (distinct pre-allocated array)
        Assert.True(worker.SubmitSnapshot(gridB, w, h, 10, 20, w, h, animFrame: 2, tick: 101));
        Assert.True(worker.WaitForIdle(1000));
        Assert.True(worker.TryConsumeMatching(10, 20, w, h, animFrame: 2, tick: 101, out PreparedLiquidResult resB));
        Assert.NotSame(resA.Cells, resB.Cells);
        Assert.Equal(1, resB.VisibleCount);
        Assert.Equal(LiquidTileCell.LiquidLava, resB.Cells[AsyncLiquidPrepWorker.CellIndex(2, 2, h)].Type);

        // Snapshot 3 -> wraps back to buffer slot 0 (zero new output array allocations)
        Assert.True(worker.SubmitSnapshot(gridC, w, h, 10, 20, w, h, animFrame: 3, tick: 102));
        Assert.True(worker.WaitForIdle(1000));
        Assert.True(worker.TryConsumeMatching(10, 20, w, h, animFrame: 3, tick: 102, out PreparedLiquidResult resC));
        Assert.Same(resA.Cells, resC.Cells);
        Assert.Equal(LiquidTileCell.LiquidHoney, resC.Cells[AsyncLiquidPrepWorker.CellIndex(0, 0, h)].Type);

        Assert.Equal(3, worker.SnapshotsSubmitted);
        Assert.Equal(3, worker.ComputationsCompleted);
        Assert.Equal(3, worker.CacheHits);
        Assert.Equal(0, worker.SyncFallbacks);
    }

    [Fact]
    public void KeyMatching_ExactMatchHitsAndMismatchesFallBack()
    {
        using var worker = new AsyncLiquidPrepWorker(maxWidth: 32, maxHeight: 32, maxCells: 32 * 32);

        // Before any submission -> miss/fallback
        Assert.False(worker.TryConsumeMatching(50, 60, 4, 4, animFrame: 0, tick: 10, out _));
        Assert.Equal(1, worker.SyncFallbacks);
        Assert.Equal(0, worker.CacheHits);

        var grid = new LiquidTileCell[16];
        grid[AsyncLiquidPrepWorker.CellIndex(1, 1, 4)] = MakeWater(200);
        Assert.True(worker.SubmitSnapshot(grid, 4, 4, 50, 60, 4, 4, animFrame: 7, tick: 42));
        Assert.True(worker.WaitForIdle(1000));

        // Exact match hits
        Assert.True(worker.TryBeginConsumeMatching(50, 60, 4, 4, animFrame: 7, tick: 42, out PreparedLiquidResult hit));
        Assert.Equal(1, hit.VisibleCount);
        worker.EndConsume();
        Assert.Equal(1, worker.CacheHits);

        // Camera jump (rectX mismatch) -> fallback
        Assert.False(worker.TryConsumeMatching(51, 60, 4, 4, animFrame: 7, tick: 42, out _));
        // Rect size mismatch -> fallback
        Assert.False(worker.TryConsumeMatching(50, 60, 5, 4, animFrame: 7, tick: 42, out _));
        // Animation frame mismatch -> fallback
        Assert.False(worker.TryConsumeMatching(50, 60, 4, 4, animFrame: 8, tick: 42, out _));
        // Exact tick mismatch when maxTickDrift == 0 -> fallback
        Assert.False(worker.TryConsumeMatching(50, 60, 4, 4, animFrame: 7, tick: 43, out _));
        Assert.Equal(5, worker.SyncFallbacks);

        // Bounded static-liquid tick drift matches when explicitly allowed
        Assert.True(worker.TryConsumeMatching(50, 60, 4, 4, animFrame: 7, tick: 43, out _, maxTickDrift: 1));
        Assert.Equal(2, worker.CacheHits);
    }

    [Fact]
    public void OversizedRects_ClampSafelyToBudgetAndNeverThrow()
    {
        Assert.False(AsyncLiquidPrepWorker.ClampRectToBudget(0, 10, 256, 256, 65536, out _, out _));
        Assert.False(AsyncLiquidPrepWorker.ClampRectToBudget(10, -1, 256, 256, 65536, out _, out _));

        Assert.True(AsyncLiquidPrepWorker.ClampRectToBudget(500, 400, 256, 256, 65536, out int cw, out int ch));
        Assert.Equal(256, cw);
        Assert.Equal(256, ch);

        Assert.True(AsyncLiquidPrepWorker.ClampRectToBudget(20, 20, 32, 32, 100, out cw, out ch));
        Assert.True(cw > 0 && ch > 0 && cw * ch <= 100);

        using var worker = new AsyncLiquidPrepWorker(maxWidth: 8, maxHeight: 8, maxCells: 64);
        Assert.False(worker.CanFitExact(12, 12));
        Assert.True(worker.CanFitExact(8, 8));

        // Submit an oversized 12x10 rect: worker clamps to 8x8 cleanly
        var bigGrid = new LiquidTileCell[12 * 10];
        bigGrid[AsyncLiquidPrepWorker.CellIndex(2, 2, 10)] = MakeWater(255);
        Assert.True(worker.SubmitSnapshot(bigGrid, 12, 10, 100, 200, 12, 10, animFrame: 3, tick: 99));
        Assert.True(worker.WaitForIdle(1000));

        // Querying the unclamped oversized dimensions safely falls back
        Assert.False(worker.TryConsumeMatching(100, 200, 12, 10, animFrame: 3, tick: 99, out _));
        // Querying the clamped dimensions succeeds and contains the copied liquid cell
        Assert.True(worker.TryConsumeMatching(100, 200, 8, 8, animFrame: 3, tick: 99, out PreparedLiquidResult clamped));
        Assert.Equal(1, clamped.VisibleCount);
        Assert.True(clamped.Cells[AsyncLiquidPrepWorker.CellIndex(2, 2, 8)].IsVisible);
    }

    [Fact]
    public void ResetAndShutdown_InvalidateStateAndTerminateWorkerCleanly()
    {
        var worker = new AsyncLiquidPrepWorker(maxWidth: 16, maxHeight: 16, maxCells: 256);
        Assert.True(worker.IsRunning);
        Assert.False(worker.IsShutdown);

        var grid = new LiquidTileCell[16];
        grid[AsyncLiquidPrepWorker.CellIndex(0, 0, 4)] = MakeWater(255);
        Assert.True(worker.SubmitSnapshot(grid, 4, 4, 0, 0, 4, 4, animFrame: 0, tick: 1));
        Assert.True(worker.WaitForIdle(1000));
        Assert.True(worker.HasReadyResult);

        // Reset invalidates ready result while keeping worker usable
        worker.Reset();
        Assert.False(worker.HasReadyResult);
        Assert.False(worker.TryConsumeMatching(0, 0, 4, 4, animFrame: 0, tick: 1, out _));

        Assert.True(worker.SubmitSnapshot(grid, 4, 4, 0, 0, 4, 4, animFrame: 1, tick: 2));
        Assert.True(worker.WaitForIdle(1000));
        Assert.True(worker.TryConsumeMatching(0, 0, 4, 4, animFrame: 1, tick: 2, out _));

        // Shutdown stops background thread cleanly and is idempotent
        worker.Shutdown(timeoutMs: 500);
        Assert.True(worker.IsShutdown);
        Assert.False(worker.IsRunning);
        Assert.False(worker.HasReadyResult);
        Assert.False(worker.SubmitSnapshot(grid, 4, 4, 0, 0, 4, 4, animFrame: 2, tick: 3));

        // Repeated shutdown is a safe no-op
        worker.Shutdown(timeoutMs: 200);
    }
}
