using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class AsyncMinimapWorkerTests
{
    private static bool SpinWaitUntil(Func<bool> predicate, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                return false;
            }
            Thread.Sleep(1);
        }
        return true;
    }

    private static uint PackAbgr(byte r, byte g, byte b, byte a = 255)
    {
        return r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
    }

    [Fact]
    public void StructLayouts_AreCompact8BytesPerEntry()
    {
        Assert.Equal(8, Marshal.SizeOf<MinimapTileEntry>());
        Assert.Equal(8, Marshal.SizeOf<PreparedMinimapPixel>());
    }

    [Fact]
    public void RingBuffer_EnqueueAndOverflow_CountsDropsWithoutBlocking()
    {
        using var worker = new AsyncMinimapWorker(autoStart: false);
        worker.SetPalette(new[] { 0u, PackAbgr(100, 150, 200) });

        // Fill the entire 8192-entry ring deterministically before starting the worker.
        for (int i = 0; i < AsyncMinimapWorker.QueueCapacity; i++)
        {
            Assert.True(worker.Enqueue((short)(i & 127), (short)(i >> 7), 1, 255, 0));
        }

        Assert.Equal(AsyncMinimapWorker.QueueCapacity, worker.EnqueuedTiles);
        Assert.Equal(0, worker.DroppedTiles);
        Assert.Equal(AsyncMinimapWorker.QueueCapacity, worker.PendingInputCount);

        // Overflowing must never block and must accurately count every dropped update.
        const int overflowCount = 500;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < overflowCount; i++)
        {
            Assert.False(worker.Enqueue((short)i, 0, 1, 255, 0));
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Overflow enqueue should never block (took {sw.ElapsedMilliseconds}ms).");
        Assert.Equal(AsyncMinimapWorker.QueueCapacity, worker.EnqueuedTiles);
        Assert.Equal(overflowCount, worker.DroppedTiles);

        // Starting the worker now drains all 8192 queued entries cleanly.
        worker.Start();
        int totalDrained = 0;
        bool done = SpinWaitUntil(() =>
        {
            totalDrained += worker.DrainPrepared(1024, (Action<PreparedMinimapPixel[], int>?)null);
            return totalDrained >= AsyncMinimapWorker.QueueCapacity;
        });

        Assert.True(done, $"Timed out draining queued items (drained={totalDrained}).");
        Assert.Equal(AsyncMinimapWorker.QueueCapacity, totalDrained);
        Assert.Equal(AsyncMinimapWorker.QueueCapacity, worker.DrainedPixels);
        Assert.True(worker.Shutdown(1000));
    }

    [Fact]
    public void ComputePackedColor_ScalesPaletteByLightAndOptionalPaint()
    {
        uint baseColor = PackAbgr(200, 100, 50, 255);

        // Full light preserves exact base ABGR color.
        Assert.Equal(baseColor, AsyncMinimapWorker.ComputePackedColor(baseColor, 255));

        // Zero light produces transparent black.
        Assert.Equal(0u, AsyncMinimapWorker.ComputePackedColor(baseColor, 0));

        // Transparent palette entry remains transparent even at full light.
        Assert.Equal(0u, AsyncMinimapWorker.ComputePackedColor(PackAbgr(200, 100, 50, 0), 255));

        // Half-ish light (128/255) scales RGB while preserving alpha.
        uint scaled = AsyncMinimapWorker.ComputePackedColor(baseColor, 128);
        Assert.Equal(PackAbgr((byte)((200 * 128) / 255), (byte)((100 * 128) / 255), (byte)((50 * 128) / 255), 255), scaled);

        // Optional paint tint modulates RGB before light scaling.
        uint[] paintLookup = new uint[4];
        paintLookup[2] = PackAbgr(255, 128, 0, 255);
        uint painted = AsyncMinimapWorker.ComputePackedColor(PackAbgr(200, 200, 200, 255), 255, 2, paintLookup);
        Assert.Equal(PackAbgr(200, (byte)((200 * 128) / 255), 0, 255), painted);
    }

    [Fact]
    public void Worker_ComputesPaletteAndBrightnessColorsEndToEnd()
    {
        using var worker = new AsyncMinimapWorker();
        uint dirtColor = PackAbgr(151, 107, 75, 255);
        uint stoneColor = PackAbgr(128, 128, 128, 255);
        uint[] palette = new[] { 0u, dirtColor, stoneColor };
        worker.SetPalette(palette);

        // Mutating caller's array after SetPalette must not affect the worker's defensive copy.
        palette[1] = 0u;

        Assert.True(worker.Enqueue(10, 20, 1, 255, 0));
        Assert.True(worker.Enqueue(11, 20, 1, 128, 0));
        Assert.True(worker.Enqueue(12, 20, 2, 64, 0));
        Assert.True(worker.Enqueue(13, 20, 99, 255, 0)); // out-of-range type -> 0u

        var results = new List<PreparedMinimapPixel>();
        bool ready = SpinWaitUntil(() =>
        {
            worker.DrainPrepared(64, (buf, count) =>
            {
                for (int i = 0; i < count; i++)
                {
                    results.Add(buf[i]);
                }
            });
            return results.Count >= 4;
        });

        Assert.True(ready, $"Expected 4 prepared pixels, got {results.Count}.");
        Assert.Equal(4, results.Count);

        Assert.Equal(new PreparedMinimapPixel(10, 20, dirtColor), results[0]);
        Assert.Equal(new PreparedMinimapPixel(11, 20, AsyncMinimapWorker.ComputePackedColor(dirtColor, 128)), results[1]);
        Assert.Equal(new PreparedMinimapPixel(12, 20, AsyncMinimapWorker.ComputePackedColor(stoneColor, 64)), results[2]);
        Assert.Equal(new PreparedMinimapPixel(13, 20, 0u), results[3]);
    }

    [Fact]
    public void DrainPrepared_EnforcesPerFramePixelBudgetAcrossMultipleFrames()
    {
        using var worker = new AsyncMinimapWorker(autoStart: false);
        worker.SetPalette(new[] { 0u, PackAbgr(40, 200, 80, 255) });

        const int totalTiles = 1500;
        for (int i = 0; i < totalTiles; i++)
        {
            short x = (short)(i % 64);
            short y = (short)(i / 64);
            Assert.True(worker.Enqueue(x, y, 1, 255, 0));
        }

        worker.Start();
        Assert.True(SpinWaitUntil(() => worker.PreparedPixels >= totalTiles),
            $"Worker only prepared {worker.PreparedPixels}/{totalTiles} pixels.");
        Assert.Equal(3, worker.BatchesCompleted); // 512 + 512 + 476 = 1500

        // Zero and negative budgets must drain nothing and never invoke callback.
        int callbackInvocations = 0;
        Assert.Equal(0, worker.DrainPrepared(0, (_, _) => callbackInvocations++));
        Assert.Equal(0, worker.DrainPrepared(-10, (_, _) => callbackInvocations++));
        Assert.Equal(0, callbackInvocations);

        // Drain with a strict 200-pixel per-frame budget.
        const int frameBudget = 200;
        var seen = new HashSet<(short X, short Y)>();
        int frames = 0;

        while (seen.Count < totalTiles && frames < 100)
        {
            frames++;
            int deliveredThisFrame = 0;
            int returned = worker.DrainPrepared(frameBudget, (pixels, count) =>
            {
                Assert.True(count > 0 && count <= frameBudget);
                deliveredThisFrame += count;
                for (int i = 0; i < count; i++)
                {
                    Assert.True(seen.Add((pixels[i].X, pixels[i].Y)),
                        $"Duplicate pixel ({pixels[i].X}, {pixels[i].Y}) delivered.");
                    Assert.Equal(PackAbgr(40, 200, 80, 255), pixels[i].PackedColor);
                }
            });

            Assert.Equal(deliveredThisFrame, returned);
            Assert.True(returned <= frameBudget, $"Exceeded per-frame budget: {returned} > {frameBudget}.");
        }

        Assert.Equal(totalTiles, seen.Count);
        Assert.Equal(totalTiles, worker.DrainedPixels);
        Assert.Equal(8, frames); // 1500 / 200 = 7.5 -> 8 frames
    }

    [Fact]
    public void SpatialMicroBatching_SplitsDistantTeleportJumpsIntoTightDirtyRects()
    {
        using var worker = new AsyncMinimapWorker(autoStart: false);
        worker.SetPalette(new[] { 0u, PackAbgr(255, 255, 255, 255) });

        // Cluster A around (10, 10)
        for (int i = 0; i < 16; i++)
        {
            Assert.True(worker.Enqueue((short)(10 + i), 10, 1, 255, 0));
        }

        // Cluster B after a distant teleport to (500, 400)
        for (int i = 0; i < 16; i++)
        {
            Assert.True(worker.Enqueue((short)(500 + i), 400, 1, 255, 0));
        }

        worker.Start();
        Assert.True(SpinWaitUntil(() => worker.PreparedPixels >= 32));

        var rects = new List<MinimapDirtyRect>();
        int drained = worker.DrainPrepared(100, (_, _, rect) => rects.Add(rect));

        Assert.Equal(32, drained);
        Assert.Equal(2, rects.Count);
        Assert.True((rects[0].MaxX - rects[0].MinX) <= AsyncMinimapWorker.MaxBatchSpatialSpan);
        Assert.True((rects[1].MaxX - rects[1].MinX) <= AsyncMinimapWorker.MaxBatchSpatialSpan);
        Assert.Equal(10, rects[0].MinX);
        Assert.Equal(25, rects[0].MaxX);
        Assert.Equal(500, rects[1].MinX);
        Assert.Equal(515, rects[1].MaxX);
    }

    [Fact]
    public void Reset_DiscardsQueuedInFlightAndPreparedStaleEntries()
    {
        using var worker = new AsyncMinimapWorker();
        uint staleRed = PackAbgr(255, 0, 0, 255);
        uint freshGreen = PackAbgr(0, 255, 0, 255);
        worker.SetPalette(new[] { 0u, staleRed, freshGreen });

        // Queue a large burst of stale red tiles so some become prepared and some remain in-flight/queued.
        for (int i = 0; i < 2000; i++)
        {
            worker.Enqueue((short)(i & 63), (short)(i >> 6), 1, 255, 0);
        }

        // Wait until at least one stale batch has reached the output ring.
        Assert.True(SpinWaitUntil(() => worker.BatchesCompleted > 0));

        // Reset must invalidate all pre-reset entries across input, in-flight, and output buffers.
        int genBefore = worker.Generation;
        worker.Reset();
        Assert.Equal(genBefore + 1, worker.Generation);

        // Immediately enqueue fresh green tiles post-reset.
        const int freshCount = 200;
        for (int i = 0; i < freshCount; i++)
        {
            Assert.True(worker.Enqueue((short)(i % 32), (short)(i / 32), 2, 255, 0));
        }

        int freshDrained = 0;
        int staleSeen = 0;
        bool done = SpinWaitUntil(() =>
        {
            worker.DrainPrepared(64, (pixels, count) =>
            {
                for (int i = 0; i < count; i++)
                {
                    if (pixels[i].PackedColor == staleRed)
                    {
                        staleSeen++;
                    }
                    else if (pixels[i].PackedColor == freshGreen)
                    {
                        freshDrained++;
                    }
                }
            });
            return freshDrained >= freshCount;
        });

        Assert.True(done, $"Timed out waiting for fresh tiles (got {freshDrained}/{freshCount}).");
        Assert.Equal(0, staleSeen);
        Assert.Equal(freshCount, freshDrained);
    }

    [Fact]
    public void ConcurrentProducerConsumerStress_PreservesDataIntegrityWithoutDeadlock()
    {
        using var worker = new AsyncMinimapWorker();

        // Build a 256-entry palette with unique recognizable colors per type.
        var palette = new uint[256];
        for (int t = 1; t < palette.Length; t++)
        {
            palette[t] = PackAbgr((byte)t, (byte)(255 - t), (byte)((t * 37) & 0xFF), 255);
        }
        worker.SetPalette(palette);

        const int totalAttempts = 25000;
        int producerDone = 0;

        var producer = new Thread(() =>
        {
            for (int i = 0; i < totalAttempts; i++)
            {
                short x = (short)(i & 0x7FFF);
                short y = (short)((i >> 8) & 0xFF);
                ushort type = (ushort)((x % 255) + 1);
                byte light = (byte)((y & 0x7F) | 0x80); // 128..255
                worker.Enqueue(x, y, type, light, 0);

                if ((i & 511) == 511)
                {
                    Thread.Yield();
                }
            }
            Volatile.Write(ref producerDone, 1);
        }) { IsBackground = true };
        producer.Start();

        long verifiedPixels = 0;
        int corruptedPixels = 0;

        bool completed = SpinWaitUntil(() =>
        {
            worker.DrainPrepared(256, (pixels, count) =>
            {
                for (int i = 0; i < count; i++)
                {
                    PreparedMinimapPixel p = pixels[i];
                    ushort expectedType = (ushort)((p.X % 255) + 1);
                    byte expectedLight = (byte)((p.Y & 0x7F) | 0x80);
                    uint expectedColor = AsyncMinimapWorker.ComputePackedColor(palette[expectedType], expectedLight);
                    if (p.PackedColor != expectedColor)
                    {
                        corruptedPixels++;
                    }
                    verifiedPixels++;
                }
            });

            return Volatile.Read(ref producerDone) != 0 &&
                   verifiedPixels >= worker.EnqueuedTiles &&
                   worker.PendingInputCount == 0 &&
                   worker.PendingBatchCount == 0;
        }, timeoutMs: 5000);

        Assert.True(producer.Join(5000), "Producer thread did not finish in time.");
        Assert.True(completed,
            $"Consumer did not finish draining (verified={verifiedPixels}, enqueued={worker.EnqueuedTiles}, dropped={worker.DroppedTiles}).");
        Assert.Equal(0, corruptedPixels);
        Assert.Equal(totalAttempts, worker.EnqueuedTiles + worker.DroppedTiles);
        Assert.Equal(worker.EnqueuedTiles, verifiedPixels);
        Assert.Equal(worker.EnqueuedTiles, worker.DrainedPixels);
        Assert.True(worker.BatchesCompleted > 0);
    }

    [Fact]
    public void Shutdown_StopsWorkerCleanlyAndIsIdempotent()
    {
        var worker = new AsyncMinimapWorker();
        Assert.True(worker.IsRunning);

        worker.SetPalette(new[] { 0u, PackAbgr(10, 20, 30, 255) });
        worker.Enqueue(1, 2, 1, 255, 0);

        Assert.True(worker.Shutdown(1000));
        Assert.False(worker.IsRunning);

        // Idempotent second shutdown and post-shutdown safety checks.
        Assert.True(worker.Shutdown(1000));
        Assert.False(worker.Enqueue(3, 4, 1, 255, 0));
        worker.Reset();
        Assert.Equal(0, worker.DrainPrepared(100, (Action<PreparedMinimapPixel[], int>?)null));
    }
}
