using System.Collections.Generic;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class RenderTargetSchedulerTests
{
    [Fact]
    public void HighFpsCycle_SpreadsRenderCount3AcrossThreeSeparateFrames()
    {
        var sched = new RenderTargetScheduler();

        sched.EnqueueFromRenderCount(1);
        Assert.Equal(RenderTargetJob.Water, sched.DequeueNext());
        Assert.Equal(0, sched.PendingCount);

        sched.EnqueueFromRenderCount(99);
        Assert.Equal(RenderTargetJob.None, sched.DequeueNext());

        sched.EnqueueFromRenderCount(2);
        Assert.Equal(RenderTargetJob.BackWater, sched.DequeueNext());
        Assert.Equal(RenderTargetJob.Background, sched.DequeueNext());
        Assert.Equal(0, sched.PendingCount);

        sched.EnqueueFromRenderCount(3);
        Assert.Equal(RenderTargetJob.Tile, sched.DequeueNext());
        Assert.True(sched.HasPendingTile);

        sched.EnqueueFromRenderCount(99);
        Assert.Equal(RenderTargetJob.Wall, sched.DequeueNext());
        Assert.True(sched.HasPendingTile);

        sched.EnqueueFromRenderCount(99);
        Assert.Equal(RenderTargetJob.Tile2, sched.DequeueNext());
        Assert.False(sched.HasPendingTile);
        Assert.Equal(0, sched.PendingCount);
    }

    [Fact]
    public void LowFps4FrameCycle_DeduplicatesWithoutStarvingAnyTarget()
    {
        var sched = new RenderTargetScheduler();
        int water = 0, backWater = 0, bg = 0, wall = 0, tile = 0, tile2 = 0;

        int[] pattern = { 1, 2, 3, 0 };
        for (int f = 0; f < 100; f++)
        {
            sched.EnqueueFromRenderCount(pattern[f % 4]);
            switch (sched.DequeueNext())
            {
                case RenderTargetJob.Water: water++; break;
                case RenderTargetJob.BackWater: backWater++; break;
                case RenderTargetJob.Background: bg++; break;
                case RenderTargetJob.Wall: wall++; break;
                case RenderTargetJob.Tile: tile++; break;
                case RenderTargetJob.Tile2: tile2++; break;
            }
        }

        Assert.Equal(100, water + backWater + bg + wall + tile + tile2);
        Assert.True(water >= 12, $"water={water}");
        Assert.True(backWater >= 12, $"backWater={backWater}");
        Assert.True(bg >= 6, $"bg={bg}");
        Assert.True(tile >= 12, $"tile={tile}");
        Assert.True(wall >= 10, $"wall={wall}");
        Assert.True(tile2 >= 10, $"tile2={tile2}");
    }

    [Fact]
    public void NotifyCompleted_RemovesPendingJobSoOffscreenCatchupDoesNotDoubleRender()
    {
        var sched = new RenderTargetScheduler();
        sched.EnqueueFromRenderCount(3);
        Assert.Equal(RenderTargetJob.Tile, sched.DequeueNext());

        sched.NotifyCompleted(RenderTargetJob.Wall);
        Assert.Equal(RenderTargetJob.Tile2, sched.DequeueNext());
        Assert.Equal(RenderTargetJob.None, sched.DequeueNext());
    }

    [Fact]
    public void EnqueueFromRenderCount_ThrottlesWaterWhenDivisorSet_AndOffscreenResetsPhase()
    {
        var sched = new RenderTargetScheduler();
        int waterEnqueued = 0, backWaterEnqueued = 0;

        for (int i = 0; i < 9; i++)
        {
            sched.EnqueueFromRenderCount(1, waterThrottleDivisor: 3);
            if (sched.DequeueNext() == RenderTargetJob.Water) waterEnqueued++;
            sched.EnqueueFromRenderCount(2, waterThrottleDivisor: 3);
            RenderTargetJob j;
            while ((j = sched.DequeueNext()) != RenderTargetJob.None)
            {
                if (j == RenderTargetJob.BackWater) backWaterEnqueued++;
            }
        }

        Assert.Equal(3, waterEnqueued);
        Assert.Equal(3, backWaterEnqueued);

        // Offscreen water completion delays the next scheduled water enqueue
        sched.NotifyOffscreenWaterCompleted(isBackWater: false);
        sched.EnqueueFromRenderCount(1, waterThrottleDivisor: 3);
        Assert.Equal(RenderTargetJob.None, sched.DequeueNext());
    }

    [Fact]
    public void EnqueueFromRenderCount_ThrottlesTile2WhenDivisorSet_AndOffscreenResetsPhase()
    {
        var sched = new RenderTargetScheduler();
        int tile2Enqueued = 0;

        for (int i = 0; i < 9; i++)
        {
            sched.EnqueueFromRenderCount(3, waterThrottleDivisor: 1, tile2ThrottleDivisor: 3);
            RenderTargetJob j;
            while ((j = sched.DequeueNext()) != RenderTargetJob.None)
            {
                if (j == RenderTargetJob.Tile2) tile2Enqueued++;
            }
        }

        Assert.Equal(3, tile2Enqueued);

        sched.NotifyOffscreenTile2Completed();
        sched.EnqueueFromRenderCount(3, waterThrottleDivisor: 1, tile2ThrottleDivisor: 3);
        var jobs = new List<RenderTargetJob>();
        RenderTargetJob next;
        while ((next = sched.DequeueNext()) != RenderTargetJob.None) jobs.Add(next);
        Assert.DoesNotContain(RenderTargetJob.Tile2, jobs);
    }

    [Fact]
    public void Reset_ClearsQueueAndMask()
    {
        var sched = new RenderTargetScheduler();
        sched.EnqueueFromRenderCount(3);
        sched.Reset();

        Assert.Equal(0, sched.PendingCount);
        Assert.Equal(RenderTargetJob.None, sched.PendingMask);
        Assert.Equal(RenderTargetJob.None, sched.DequeueNext());
    }

    [Theory]
    [InlineData(180, 293, 2)]
    [InlineData(180, 293, 3)]
    [InlineData(180, 293, 4)]
    [InlineData(180, 293, 6)]
    [InlineData(4, 10, 8)]
    public void ComputeSliceRange_PartitionsExactContiguousDisjointBands(int start, int endExclusive, int slices)
    {
        var seen = new List<int>();
        int prevEnd = start;
        for (int s = 0; s < slices; s++)
        {
            RenderTargetScheduler.ComputeSliceRange(start, endExclusive, s, slices, out int s0, out int s1);
            Assert.Equal(prevEnd, s0);
            Assert.True(s1 >= s0);
            for (int y = s0; y < s1; y++) seen.Add(y);
            prevEnd = s1;
        }

        Assert.Equal(endExclusive, prevEnd);
        Assert.Equal(endExclusive - start, seen.Count);
        for (int i = 0; i < seen.Count; i++)
        {
            Assert.Equal(start + i, seen[i]);
        }
    }

    [Fact]
    public void ComputeWallSliceCount_ScalesWithTileSlices()
    {
        Assert.Equal(0, RenderTargetScheduler.ComputeWallSliceCount(0));
        Assert.Equal(0, RenderTargetScheduler.ComputeWallSliceCount(1));
        Assert.Equal(2, RenderTargetScheduler.ComputeWallSliceCount(2));
        Assert.Equal(2, RenderTargetScheduler.ComputeWallSliceCount(3));
        Assert.Equal(2, RenderTargetScheduler.ComputeWallSliceCount(4));
        Assert.Equal(3, RenderTargetScheduler.ComputeWallSliceCount(6));
    }

    [Fact]
    public void ComputeNonSolidSliceCount_UsesFullBudgetWithGpuLightAndHalfWithout()
    {
        Assert.Equal(0, RenderTargetScheduler.ComputeNonSolidSliceCount(0, false));
        Assert.Equal(0, RenderTargetScheduler.ComputeNonSolidSliceCount(1, true));
        Assert.Equal(2, RenderTargetScheduler.ComputeNonSolidSliceCount(4, false));
        Assert.Equal(4, RenderTargetScheduler.ComputeNonSolidSliceCount(4, true));
        Assert.Equal(3, RenderTargetScheduler.ComputeNonSolidSliceCount(6, false));
        Assert.Equal(6, RenderTargetScheduler.ComputeNonSolidSliceCount(6, true));
    }

    private sealed class FakeTileDrawing
    {
        public int[] SpecialsCount = new int[4];
        public (int X, int Y)[][] SpecialPositions = new (int, int)[4][];
        public List<(int X, int Y)> VineRoots = new();
        public List<(int X, int Y)> ReverseVineRoots = new();

        public FakeTileDrawing()
        {
            for (int i = 0; i < SpecialPositions.Length; i++)
                SpecialPositions[i] = new (int, int)[8];
        }
    }

    private static NonSolidSpecialCacheBuffer CreateBuffer() =>
        new NonSolidSpecialCacheBuffer(
            o => ((FakeTileDrawing)o).SpecialsCount,
            (o, v) => ((FakeTileDrawing)o).SpecialsCount = (int[])v,
            o => ((FakeTileDrawing)o).SpecialPositions,
            (o, v) => ((FakeTileDrawing)o).SpecialPositions = ((int, int)[][])v,
            o => ((FakeTileDrawing)o).VineRoots,
            (o, v) => ((FakeTileDrawing)o).VineRoots = (List<(int, int)>)v,
            o => ((FakeTileDrawing)o).ReverseVineRoots,
            (o, v) => ((FakeTileDrawing)o).ReverseVineRoots = (List<(int, int)>)v);

    [Fact]
    public void NonSolidSpecialCacheBuffer_KeepsFrontIntactDuringIntermediateSlicesAndCommitsAtomically()
    {
        var td = new FakeTileDrawing();
        td.SpecialsCount[0] = 1;
        td.SpecialPositions[0][0] = (10, 20);
        td.VineRoots.Add((1, 2));
        td.ReverseVineRoots.Add((3, 4));

        var frontCount = td.SpecialsCount;
        var frontVines = td.VineRoots;
        var buf = CreateBuffer();

        // Slice 0: writes into back buffer, restores intact front buffer on EndSlice(commit: false)
        Assert.True(buf.BeginSlice(td));
        Assert.NotSame(frontCount, td.SpecialsCount);
        td.SpecialsCount[0] = 1;
        td.SpecialPositions[0][0] = (50, 60);
        td.VineRoots.Clear();
        td.VineRoots.Add((5, 6));
        buf.EndSlice(td, commit: false);

        Assert.Same(frontCount, td.SpecialsCount);
        Assert.Same(frontVines, td.VineRoots);
        Assert.Equal((10, 20), td.SpecialPositions[0][0]);
        Assert.Equal(new[] { (1, 2) }, td.VineRoots);

        // Slice 1 (final): appends into same back buffer and commits atomically
        Assert.True(buf.BeginSlice(td));
        Assert.Equal(1, td.SpecialsCount[0]);
        td.SpecialPositions[0][1] = (70, 80);
        td.SpecialsCount[0] = 2;
        td.VineRoots.Add((7, 8));
        buf.EndSlice(td, commit: true);

        Assert.NotSame(frontCount, td.SpecialsCount);
        Assert.Equal(2, td.SpecialsCount[0]);
        Assert.Equal((50, 60), td.SpecialPositions[0][0]);
        Assert.Equal((70, 80), td.SpecialPositions[0][1]);
        Assert.Equal(new[] { (5, 6), (7, 8) }, td.VineRoots);

        // Next cycle reuses original front buffers without allocating new ones
        Assert.True(buf.BeginSlice(td));
        Assert.Same(frontCount, td.SpecialsCount);
        Assert.Same(frontVines, td.VineRoots);
        buf.EndSlice(td, commit: false);
        Assert.NotSame(frontCount, td.SpecialsCount);
    }

    [Fact]
    public void NonSolidSpecialCacheBuffer_ReallocatesBackBuffersIfOwnerFieldsAreReplacedExternally()
    {
        var td = new FakeTileDrawing();
        var buf = CreateBuffer();

        Assert.True(buf.BeginSlice(td));
        buf.EndSlice(td, commit: false);

        var replacementCount = new int[4];
        replacementCount[2] = 9;
        td.SpecialsCount = replacementCount;

        Assert.True(buf.BeginSlice(td));
        Assert.NotSame(replacementCount, td.SpecialsCount);
        buf.EndSlice(td, commit: false);
        Assert.Same(replacementCount, td.SpecialsCount);
        Assert.Equal(9, td.SpecialsCount[2]);
    }

    [Fact]
    public void LiquidBoundsMath_ShrinksToPaddedLiquidBoxAndClampsToFullViewport()
    {
        bool ok = LiquidBoundsMath.ComputeTightRect(
            fullX: 100, fullY: 200, fullW: 180, fullH: 114,
            foundLiquid: true, minX: 150, maxX: 164, minY: 280, maxY: 287,
            padTiles: 4,
            out int tx, out int ty, out int tw, out int th);

        Assert.True(ok);
        Assert.Equal(146, tx);
        Assert.Equal(276, ty);
        Assert.Equal(23, tw);  // 164 - 150 + 1 + 8
        Assert.Equal(16, th);  // 287 - 280 + 1 + 8

        // Edge clamping against full viewport bounds
        Assert.True(LiquidBoundsMath.ComputeTightRect(
            100, 200, 180, 114,
            true, 101, 279, 201, 313,
            4, out tx, out ty, out tw, out th));
        Assert.Equal(100, tx);
        Assert.Equal(200, ty);
        Assert.Equal(180, tw);
        Assert.Equal(114, th);

        // No liquid -> false
        Assert.False(LiquidBoundsMath.ComputeTightRect(100, 200, 180, 114, false, 0, 0, 0, 0, 4, out _, out _, out _, out _));
    }

    [Fact]
    public void LiquidBoundsMath_IsKnownDryOutsideTightBox_OnlyGuardsInsideFullViewport()
    {
        // Inside full [100..280, 200..314), outside tight [146..169, 276..292) -> dry (true)
        Assert.True(LiquidBoundsMath.IsKnownDryOutsideTightBox(110, 210, 100, 200, 180, 114, 146, 276, 23, 16));
        // Inside tight box -> not known dry (false, let LiquidRenderer check _drawCache)
        Assert.False(LiquidBoundsMath.IsKnownDryOutsideTightBox(155, 282, 100, 200, 180, 114, 146, 276, 23, 16));
        // Outside full viewport -> preserve vanilla behavior (false)
        Assert.False(LiquidBoundsMath.IsKnownDryOutsideTightBox(50, 210, 100, 200, 180, 114, 146, 276, 23, 16));
    }
}
