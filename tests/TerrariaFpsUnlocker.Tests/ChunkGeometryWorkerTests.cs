using System.Runtime.InteropServices;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class ChunkGeometryWorkerTests
{
    private static FlatTileCell MakeActiveTile(
        ushort type,
        short frameX = 0,
        short frameY = 0,
        byte paint = 0,
        bool solid = true,
        bool halfBrick = false,
        byte slope = 0,
        bool invisible = false,
        bool fullbright = false)
    {
        byte flags = FlatTileCell.PackFlags(
            active: true,
            solid: solid,
            halfBrick: halfBrick,
            slope: slope,
            invisible: invisible,
            fullbright: fullbright);
        return new FlatTileCell(type, frameX, frameY, paint, flags);
    }

    private static FlatTileCell[] CreateUniformSnapshot(ushort tileType, byte paint = 0, int count = ChunkGeometryWorker.TilesPerChunk)
    {
        var cells = new FlatTileCell[ChunkGeometryWorker.TilesPerChunk];
        for (int i = 0; i < count; i++)
        {
            cells[i] = MakeActiveTile(tileType, frameX: (short)((i & 15) * 18), frameY: (short)((i >> 4) * 18), paint: paint);
        }
        return cells;
    }

    [Fact]
    public void FlatTileCell_IsCompactEightBytesAndPacksAllFlags()
    {
        Assert.Equal(8, Marshal.SizeOf(typeof(FlatTileCell)));
        Assert.Equal(FlatTileCell.SizeInBytes, Marshal.SizeOf(typeof(FlatTileCell)));

        FlatTileCell cell = MakeActiveTile(
            type: 58,
            frameX: 18,
            frameY: 36,
            paint: 14,
            solid: true,
            halfBrick: true,
            slope: 3,
            invisible: true,
            fullbright: true);

        Assert.Equal((ushort)58, cell.Type);
        Assert.Equal((short)18, cell.FrameX);
        Assert.Equal((short)36, cell.FrameY);
        Assert.Equal((byte)14, cell.Paint);
        Assert.True(cell.IsActive);
        Assert.True(cell.IsSolid);
        Assert.True(cell.IsHalfBrick);
        Assert.True(cell.IsSloped);
        Assert.Equal((byte)3, cell.Slope);
        Assert.True(cell.IsInvisible);
        Assert.True(cell.IsFullbright);
    }

    [Fact]
    public void DirtyChunkTracker_InteriorAndBorderNeighborMarking()
    {
        var tracker = new DirtyChunkTracker(maxResidentChunks: 64);

        // Interior tile (20, 20) -> only chunk (1, 1)
        tracker.MarkTileDirty(20, 20, includeBorderNeighbors: true);
        Assert.Equal(1, tracker.DirtyCount);
        Assert.True(tracker.Contains(1, 1));

        tracker.InvalidateAll();

        // Top-left corner of chunk (1, 1) at tile (16, 16) -> marks (1,1), (0,1), (1,0), (0,0)
        tracker.MarkTileDirty(16, 16, includeBorderNeighbors: true);
        Assert.Equal(4, tracker.DirtyCount);
        Assert.True(tracker.Contains(1, 1));
        Assert.True(tracker.Contains(0, 1));
        Assert.True(tracker.Contains(1, 0));
        Assert.True(tracker.Contains(0, 0));

        tracker.InvalidateAll();

        // Bottom-right corner of chunk (1, 1) at tile (31, 31) -> marks (1,1), (2,1), (1,2), (2,2)
        tracker.MarkTileDirty(31, 31, includeBorderNeighbors: true);
        Assert.Equal(4, tracker.DirtyCount);
        Assert.True(tracker.Contains(1, 1));
        Assert.True(tracker.Contains(2, 1));
        Assert.True(tracker.Contains(1, 2));
        Assert.True(tracker.Contains(2, 2));

        tracker.InvalidateAll();

        // Left border non-corner tile (16, 20) -> marks (1,1) and (0,1)
        tracker.MarkTileDirty(16, 20, includeBorderNeighbors: true);
        Assert.Equal(2, tracker.DirtyCount);
        Assert.True(tracker.Contains(1, 1));
        Assert.True(tracker.Contains(0, 1));

        tracker.InvalidateAll();

        // World origin (0, 0) -> never emits negative chunk coordinates
        tracker.MarkTileDirty(0, 0, includeBorderNeighbors: true);
        Assert.Equal(1, tracker.DirtyCount);
        Assert.True(tracker.Contains(0, 0));
        Assert.False(tracker.Contains(-1, 0));
        Assert.False(tracker.Contains(0, -1));
    }

    [Fact]
    public void DirtyChunkTracker_ReDirtyBumpsVersionWithoutDuplicateQueueEntries()
    {
        var tracker = new DirtyChunkTracker(maxResidentChunks: 32);

        int v1 = tracker.MarkDirty(4, 7);
        int v2 = tracker.MarkDirty(4, 7);

        Assert.True(v2 > v1);
        Assert.Equal(1, tracker.ResidentCount);
        Assert.Equal(1, tracker.DirtyCount);

        Assert.True(tracker.TryDequeueDirty(out int cx, out int cy, out int ver, out int epoch));
        Assert.Equal(4, cx);
        Assert.Equal(7, cy);
        Assert.Equal(v2, ver);
        Assert.Equal(0, tracker.DirtyCount);
        Assert.False(tracker.IsCurrent(4, 7, v1, epoch));
        Assert.True(tracker.IsCurrent(4, 7, v2, epoch));
    }

    [Fact]
    public void DirtyChunkTracker_EnforcesBoundedX86ResidentCapWithLruEviction()
    {
        const int cap = 8;
        var tracker = new DirtyChunkTracker(maxResidentChunks: cap);

        for (int i = 0; i < cap; i++)
        {
            tracker.MarkDirty(i, 0);
        }

        Assert.Equal(cap, tracker.ResidentCount);
        Assert.Equal(0, tracker.Evictions);

        // Touch (0, 0) so (1, 0) becomes least-recently-used
        tracker.MarkDirty(0, 0);

        // Insert new chunk (8, 0) -> should evict (1, 0), keeping (0, 0)
        tracker.MarkDirty(8, 0);
        Assert.Equal(cap, tracker.ResidentCount);
        Assert.Equal(1, tracker.Evictions);
        Assert.True(tracker.Contains(0, 0));
        Assert.False(tracker.Contains(1, 0));
        Assert.True(tracker.Contains(8, 0));

        // Stress with 64 more chunks: resident count must never exceed cap
        for (int i = 9; i < 73; i++)
        {
            tracker.MarkDirty(i, 2);
            Assert.InRange(tracker.ResidentCount, 1, cap);
        }

        Assert.Equal(cap, tracker.ResidentCount);
        Assert.Equal(1 + 64, tracker.Evictions);
    }

    [Fact]
    public void Worker_BuildsMaterialSortedQuadsAndContiguousTextureRuns()
    {
        using var worker = new ChunkGeometryWorker(workerCount: 1, maxResidentChunks: 32);

        var cells = new FlatTileCell[ChunkGeometryWorker.TilesPerChunk];
        // Interleave three materials + inactive + invisible tiles across the 16x16 grid
        int expectedType1Paint0 = 0;
        int expectedType1Paint5 = 0;
        int expectedType2Paint0 = 0;

        for (int y = 0; y < ChunkGeometryWorker.ChunkSize; y++)
        {
            for (int x = 0; x < ChunkGeometryWorker.ChunkSize; x++)
            {
                int idx = (y << ChunkGeometryWorker.ChunkShift) + x;
                int mod = (x + y) % 5;
                if (mod == 0)
                {
                    cells[idx] = MakeActiveTile(type: 2, frameX: 18, frameY: 0, paint: 0);
                    expectedType2Paint0++;
                }
                else if (mod == 1)
                {
                    cells[idx] = MakeActiveTile(type: 1, frameX: 36, frameY: 18, paint: 5, halfBrick: true);
                    expectedType1Paint5++;
                }
                else if (mod == 2)
                {
                    cells[idx] = MakeActiveTile(type: 1, frameX: 0, frameY: 0, paint: 0, slope: 1);
                    expectedType1Paint0++;
                }
                else if (mod == 3)
                {
                    // Invisible echo-coated tile should emit no quad
                    cells[idx] = MakeActiveTile(type: 3, paint: 0, invisible: true);
                }
                // mod == 4 left inactive (default)
            }
        }

        int expectedTotalQuads = expectedType1Paint0 + expectedType1Paint5 + expectedType2Paint0;

        Assert.True(worker.TrySubmitSnapshot(2, 3, cells));
        Assert.True(worker.WaitForIdle(2000));

        int capturedQuads = 0;
        int capturedVerts = 0;
        int capturedRuns = 0;
        ChunkTextureRun[]? copiedRuns = null;
        ChunkQuadVertex[]? copiedVerts = null;

        int drained = worker.DrainCompleted(4, mesh =>
        {
            Assert.Equal(2, mesh.ChunkX);
            Assert.Equal(3, mesh.ChunkY);
            capturedQuads = mesh.QuadCount;
            capturedVerts = mesh.VertexCount;
            capturedRuns = mesh.RunCount;
            copiedRuns = new ChunkTextureRun[mesh.RunCount];
            Array.Copy(mesh.Runs, copiedRuns, mesh.RunCount);
            copiedVerts = new ChunkQuadVertex[mesh.VertexCount];
            Array.Copy(mesh.Vertices, copiedVerts, mesh.VertexCount);
        });

        Assert.Equal(1, drained);
        Assert.Equal(expectedTotalQuads, capturedQuads);
        Assert.Equal(expectedTotalQuads * 4, capturedVerts);
        Assert.Equal(3, capturedRuns);
        Assert.NotNull(copiedRuns);
        Assert.NotNull(copiedVerts);

        // Strictly sorted by (TileType, Paint): (1,0) < (1,5) < (2,0)
        Assert.Equal(ChunkTextureRun.MakeTextureKey(1, 0), copiedRuns![0].TextureKey);
        Assert.Equal(0, copiedRuns[0].StartQuad);
        Assert.Equal(expectedType1Paint0, copiedRuns[0].QuadCount);

        Assert.Equal(ChunkTextureRun.MakeTextureKey(1, 5), copiedRuns[1].TextureKey);
        Assert.Equal(expectedType1Paint0, copiedRuns[1].StartQuad);
        Assert.Equal(expectedType1Paint5, copiedRuns[1].QuadCount);

        Assert.Equal(ChunkTextureRun.MakeTextureKey(2, 0), copiedRuns[2].TextureKey);
        Assert.Equal(expectedType1Paint0 + expectedType1Paint5, copiedRuns[2].StartQuad);
        Assert.Equal(expectedType2Paint0, copiedRuns[2].QuadCount);

        // Verify slope 1 collapsed top-right onto bottom-right for first quad in run 0
        Assert.Equal(copiedVerts![2].X, copiedVerts[1].X);
        Assert.Equal(copiedVerts[2].Y, copiedVerts[1].Y);

        // Verify half-brick top Y/V shifted by +8px in run 1
        int halfBrickVertBase = copiedRuns[1].StartQuad * 4;
        Assert.Equal(8f, copiedVerts[halfBrickVertBase + 2].Y - copiedVerts[halfBrickVertBase + 0].Y);
        Assert.Equal(18f + 8f, copiedVerts[halfBrickVertBase + 0].V);

        Assert.Equal(1, worker.ChunksSubmitted);
        Assert.Equal(1, worker.ChunksBuilt);
        Assert.Equal(1, worker.ChunksUploaded);
        Assert.Equal(0, worker.ChunksDiscardedStale);
        Assert.Equal(expectedTotalQuads, worker.TotalQuadsBuilt);
        Assert.Equal(3, worker.TotalDrawRuns);
    }

    [Fact]
    public void Worker_DiscardsStaleResultWhenChunkReDirtiedMidBuild()
    {
        using var worker = new ChunkGeometryWorker(workerCount: 1, maxResidentChunks: 32);
        using var workerEnteredBuild = new ManualResetEventSlim(false);
        using var allowWorkerProceed = new ManualResetEventSlim(false);

        int hookCalls = 0;
        worker.BeforeBuildHook = (cx, cy, ver) =>
        {
            if (Interlocked.Increment(ref hookCalls) == 1)
            {
                workerEnteredBuild.Set();
                allowWorkerProceed.Wait(2000);
            }
        };

        FlatTileCell[] v1Cells = CreateUniformSnapshot(tileType: 1, count: 16);
        FlatTileCell[] v2Cells = CreateUniformSnapshot(tileType: 7, count: 32);

        worker.MarkChunkDirty(3, 4);
        Assert.True(worker.TrySubmitSnapshot(3, 4, v1Cells));

        Assert.True(workerEnteredBuild.Wait(2000));

        // Mutate chunk (3, 4) while version 1 is mid-build
        worker.MarkChunkDirty(3, 4);
        allowWorkerProceed.Set();

        Assert.True(worker.WaitForIdle(2000));

        int uploads = 0;
        Assert.Equal(0, worker.DrainCompleted(8, _ => uploads++));
        Assert.Equal(0, uploads);
        Assert.True(worker.ChunksDiscardedStale >= 1);

        // Now submit the fresh version 2 and verify it builds and uploads cleanly
        worker.BeforeBuildHook = null;
        Assert.True(worker.TrySubmitSnapshot(3, 4, v2Cells));
        Assert.True(worker.WaitForIdle(2000));

        int uploadedQuads = 0;
        Assert.Equal(1, worker.DrainCompleted(8, mesh => uploadedQuads = mesh.QuadCount));
        Assert.Equal(32, uploadedQuads);
        Assert.Equal(1, worker.ChunksUploaded);
    }

    [Fact]
    public void Worker_DiscardsPostBuildStaleChunkWithoutSpendingDrainBudget()
    {
        using var worker = new ChunkGeometryWorker(workerCount: 1, maxResidentChunks: 32);
        FlatTileCell[] cells = CreateUniformSnapshot(tileType: 3, count: 8);

        Assert.True(worker.TrySubmitSnapshot(1, 1, cells));
        Assert.True(worker.TrySubmitSnapshot(2, 2, cells));
        Assert.True(worker.WaitForIdle(2000));

        // Re-dirty (1, 1) AFTER the worker has finished building it, before DrainCompleted
        worker.MarkChunkDirty(1, 1);

        var uploadedChunks = new List<(int x, int y)>();
        // Budget of 1 should discard stale (1, 1) and still upload valid (2, 2)
        int drained = worker.DrainCompleted(1, mesh => uploadedChunks.Add((mesh.ChunkX, mesh.ChunkY)));

        Assert.Equal(1, drained);
        Assert.Single(uploadedChunks);
        Assert.Equal((2, 2), uploadedChunks[0]);
        Assert.Equal(1, worker.ChunksDiscardedStale);
        Assert.Equal(1, worker.ChunksUploaded);
    }

    [Fact]
    public void Worker_EnforcesPerFrameDrainCompletedUploadBudget()
    {
        using var worker = new ChunkGeometryWorker(workerCount: 1, maxResidentChunks: 64, queueCapacity: 32);
        FlatTileCell[] cells = CreateUniformSnapshot(tileType: 4, count: 10);

        for (int i = 0; i < 10; i++)
        {
            Assert.True(worker.TrySubmitSnapshot(i, 0, cells));
        }

        Assert.True(worker.WaitForIdle(2000));

        int totalUploaded = 0;
        Assert.Equal(0, worker.DrainCompleted(0, _ => totalUploaded++));
        Assert.Equal(3, worker.DrainCompleted(3, _ => totalUploaded++));
        Assert.Equal(3, worker.DrainCompleted(3, _ => totalUploaded++));
        Assert.Equal(3, worker.DrainCompleted(3, _ => totalUploaded++));
        Assert.Equal(1, worker.DrainCompleted(3, _ => totalUploaded++));
        Assert.Equal(0, worker.DrainCompleted(3, _ => totalUploaded++));

        Assert.Equal(10, totalUploaded);
        Assert.Equal(10, worker.ChunksUploaded);
    }

    [Fact]
    public void Worker_MultiWorkerThreadSafetyAndPoolRecycling()
    {
        // Queue capacity of 16 with 96 submitted chunks verifies buffer pool recycling under 2 workers
        using var worker = new ChunkGeometryWorker(workerCount: 2, maxResidentChunks: 128, queueCapacity: 16);
        Assert.Equal(2, worker.WorkerCount);

        FlatTileCell[] cellsA = CreateUniformSnapshot(tileType: 5, paint: 0, count: 20);
        FlatTileCell[] cellsB = CreateUniformSnapshot(tileType: 6, paint: 2, count: 12);

        int uploaded = 0;
        for (int batch = 0; batch < 12; batch++)
        {
            for (int i = 0; i < 8; i++)
            {
                int cx = batch * 8 + i;
                worker.MarkChunkDirty(cx, 1);
                FlatTileCell[] src = (i & 1) == 0 ? cellsA : cellsB;
                Assert.True(worker.SubmitDirtyChunks(1, (x, y, dst) =>
                {
                    Array.Copy(src, 0, dst, 0, ChunkGeometryWorker.TilesPerChunk);
                    return true;
                }) == 1);
            }

            Assert.True(worker.WaitForIdle(2000));
            uploaded += worker.DrainCompleted(16, mesh =>
            {
                Assert.True(mesh.QuadCount == 20 || mesh.QuadCount == 12);
                Assert.Equal(1, mesh.RunCount);
            });
        }

        Assert.Equal(96, uploaded);
        Assert.Equal(96, worker.ChunksSubmitted);
        Assert.Equal(96, worker.ChunksUploaded);
        Assert.Equal(0, worker.ChunksDiscardedStale);
    }

    [Fact]
    public void Worker_ClampsWorkerCountAndShutsDownCleanly()
    {
        var wLow = new ChunkGeometryWorker(workerCount: 0);
        var wHigh = new ChunkGeometryWorker(workerCount: 8);
        try
        {
            Assert.Equal(1, wLow.WorkerCount);
            Assert.Equal(2, wHigh.WorkerCount);

            wLow.InvalidateAll();
            wLow.Shutdown(200);
            wLow.Shutdown(200); // idempotent

            Assert.True(wLow.IsShutdown);
            Assert.False(wLow.TrySubmitSnapshot(0, 0, CreateUniformSnapshot(1, count: 4)));
            Assert.Equal(0, wLow.SubmitDirtyChunks(4, (_, _, _) => true));
            Assert.Equal(0, wLow.DrainCompleted(4, _ => { }));
        }
        finally
        {
            wLow.Shutdown(200);
            wHigh.Shutdown(200);
        }
    }
}
