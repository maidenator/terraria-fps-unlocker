using System.Diagnostics;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class AsyncLightPackWorkerTests
{
    private static bool WaitForConsume(
        AsyncLightPackWorker worker,
        ref int seq,
        out uint[] pixels,
        out int areaX,
        out int areaY,
        out int width,
        out int height,
        int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (worker.TryConsumePacked(ref seq, out pixels, out areaX, out areaY, out width, out height))
                return true;
            spin.SpinOnce();
        }

        pixels = Array.Empty<uint>();
        areaX = areaY = width = height = 0;
        return false;
    }

    private static bool WaitUntil(Func<bool> predicate, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return true;
            spin.SpinOnce();
        }
        return predicate();
    }

    [Fact]
    public void Pack_ColumnMajorToRowMajor_MatchesGpuLightingMathPackRgbBitForBit()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 256);

        const int w = 17;
        const int h = 11;
        const float brightness = 0.85f;
        var srcRgb = new float[w * h * 3];

        // Fill column-major [x * h + y] with edge values (negative, fractional, > 1.0)
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                int idx = (x * h + y) * 3;
                srcRgb[idx] = (x - 2) / 12f;
                srcRgb[idx + 1] = y / 10f;
                srcRgb[idx + 2] = ((x + y) % 15) / 10f;
            }
        }

        Assert.True(worker.SubmitRawRgb(srcRgb, areaX: 42, areaY: 99, width: w, height: h, globalBrightness: brightness));

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] pixels, out int ax, out int ay, out int pw, out int ph));

        Assert.True(seq > 0);
        Assert.Equal(42, ax);
        Assert.Equal(99, ay);
        Assert.Equal(w, pw);
        Assert.Equal(h, ph);
        Assert.True(pixels.Length >= w * h);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int srcIdx = (x * h + y) * 3;
                uint expected = GpuLightingMath.PackRgb(srcRgb[srcIdx], srcRgb[srcIdx + 1], srcRgb[srcIdx + 2], brightness);
                Assert.Equal(expected, pixels[y * w + x]);
            }
        }

        Assert.Equal(1, worker.SubmittedFrames);
        Assert.Equal(1, worker.CompletedFrames);
        Assert.Equal(0, worker.DroppedSubmissions);
        Assert.Equal(1, worker.ConsumedFrames);
    }

    [Fact]
    public void TryBeginSubmit_And_CommitSubmit_PacksDirectStagingBuffer()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 128);

        Assert.True(worker.TryBeginSubmit(8, 6, out float[] rgb, out int cw, out int ch));
        Assert.Equal(8, cw);
        Assert.Equal(6, ch);

        for (int x = 0; x < cw; x++)
        {
            for (int y = 0; y < ch; y++)
            {
                int idx = (x * ch + y) * 3;
                rgb[idx] = x / 7f;
                rgb[idx + 1] = y / 5f;
                rgb[idx + 2] = 0.5f;
            }
        }

        worker.CommitSubmit(areaX: 10, areaY: 20, width: cw, height: ch, globalBrightness: 1f);

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] pixels, out int ax, out int ay, out int pw, out int ph));
        Assert.Equal(10, ax);
        Assert.Equal(20, ay);
        Assert.Equal(8, pw);
        Assert.Equal(6, ph);

        for (int y = 0; y < ch; y++)
        {
            for (int x = 0; x < cw; x++)
            {
                uint expected = GpuLightingMath.PackRgb(x / 7f, y / 5f, 0.5f, 1f);
                Assert.Equal(expected, pixels[y * cw + x]);
            }
        }
    }

    [Fact]
    public void DoubleBuffer_NonBlockingConsumption_PreservesConsumedBufferWhileWorkerPacksNext()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 64);

        // Frame 1: pure red
        var redRgb = new float[4 * 4 * 3];
        for (int i = 0; i < 16; i++)
        {
            redRgb[i * 3] = 1f;
            redRgb[i * 3 + 1] = 0f;
            redRgb[i * 3 + 2] = 0f;
        }
        Assert.True(worker.SubmitRawRgb(redRgb, 1, 2, 4, 4, 1f));

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] buf1, out _, out _, out _, out _));
        uint expectedRed = GpuLightingMath.PackRgb(1f, 0f, 0f, 1f);
        Assert.Equal(expectedRed, buf1[0]);

        // Frame 2: pure green, paused mid-worker via overlay gate
        using var workerEntered = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);

        var greenRgb = new float[4 * 4 * 3];
        for (int i = 0; i < 16; i++)
        {
            greenRgb[i * 3] = 0f;
            greenRgb[i * 3 + 1] = 1f;
            greenRgb[i * 3 + 2] = 0f;
        }

        Assert.True(worker.SubmitRawRgb(
            greenRgb, 3, 4, 4, 4, 1f,
            visionMask: GpuLightingMath.VisionSpelunker,
            visionOverlay: (px, ax, ay, w, h, mask) =>
            {
                workerEntered.Set();
                allowFinish.Wait(2000);
            }));

        Assert.True(workerEntered.Wait(2000));

        // While worker is blocked on Frame 2, TryConsumePacked must return false immediately (non-blocking)
        Assert.False(worker.TryConsumePacked(ref seq, out _, out _, out _, out _, out _));
        // Frame 1's consumed buffer must remain untouched
        for (int i = 0; i < 16; i++)
            Assert.Equal(expectedRed, buf1[i]);

        allowFinish.Set();

        // Now Frame 2 completes and publishes into a distinct output buffer
        int seqBefore = seq;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] buf2, out int ax2, out int ay2, out _, out _));
        Assert.True(seq > seqBefore);
        Assert.Equal(3, ax2);
        Assert.Equal(4, ay2);
        Assert.False(ReferenceEquals(buf1, buf2));

        uint expectedGreen = GpuLightingMath.PackRgb(0f, 1f, 0f, 1f);
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(expectedRed, buf1[i]);
            Assert.Equal(expectedGreen, buf2[i]);
        }

        // Even if worker packs 2 more frames while main thread is still holding buf2,
        // buf2 must NEVER be overwritten until main thread calls TryConsumePacked again.
        var blueRgb = new float[4 * 4 * 3];
        for (int i = 0; i < 16; i++) blueRgb[i * 3 + 2] = 1f;

        Assert.True(worker.SubmitRawRgb(blueRgb, 5, 6, 4, 4, 1f));
        Assert.True(WaitUntil(() => worker.CompletedFrames >= 3));
        Assert.True(worker.SubmitRawRgb(redRgb, 7, 8, 4, 4, 1f));
        Assert.True(WaitUntil(() => worker.CompletedFrames >= 4));

        for (int i = 0; i < 16; i++)
            Assert.Equal(expectedGreen, buf2[i]);
    }

    [Fact]
    public void TryConsumePacked_ReturnsFalseWhenUpToDate_AndSupportsZeroSeqReRead()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 32);

        var rgb = new float[2 * 2 * 3];
        rgb[0] = 1f;
        Assert.True(worker.SubmitRawRgb(rgb, 11, 22, 2, 2, 1f));

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] first, out int ax1, out int ay1, out _, out _));
        Assert.False(worker.TryConsumePacked(ref seq, out _, out _, out _, out _, out _));

        // Passing lastConsumedSeq = 0 allows re-acquiring the current buffer (e.g. after device recovery)
        int resetSeq = 0;
        Assert.True(worker.TryConsumePacked(ref resetSeq, out uint[] reread, out int ax2, out int ay2, out _, out _));
        Assert.Equal(seq, resetSeq);
        Assert.Same(first, reread);
        Assert.Equal(ax1, ax2);
        Assert.Equal(ay1, ay2);
    }

    [Fact]
    public void RapidSubmissions_CoalesceWithoutDeadlockOrSteadyStateAllocation()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 64 * 64);

        const int w = 32;
        const int h = 24;
        int seq = 0;

        // Warm up JIT and pre-allocated buffers
        for (int warm = 0; warm < 4; warm++)
        {
            Assert.True(worker.TryBeginSubmit(w, h, out float[] warmBuf, out int cw, out int ch));
            warmBuf[0] = 0.25f;
            worker.CommitSubmit(warm, warm, cw, ch, 1f);
            Assert.True(WaitForConsume(worker, ref seq, out _, out _, out _, out _, out _));
        }

        worker.ResetStats();

        const int burstCount = 200;
        int totalSubmitted = 0;
        AllocationTestHelper.AssertZeroAllocations(() =>
        {
            for (int i = 0; i < burstCount; i++)
            {
                Assert.True(worker.TryBeginSubmit(w, h, out float[] rgb, out int cw, out int ch));
                float val = (i == burstCount - 1) ? 1f : (i % 10) / 20f;
                rgb[0] = val;
                rgb[1] = val;
                rgb[2] = val;
                worker.CommitSubmit(areaX: i, areaY: i * 2, width: cw, height: ch, globalBrightness: 1f);
                totalSubmitted++;
            }
        });

        // Wait until worker drains all submissions
        Assert.True(WaitUntil(() => worker.CompletedFrames + worker.DroppedSubmissions == totalSubmitted));

        // Consume latest published frame; it must be the final frame from the burst
        uint[] latestPixels = Array.Empty<uint>();
        int latestAx = -1, latestAy = -1;
        Assert.True(WaitUntil(() =>
        {
            if (worker.TryConsumePacked(ref seq, out uint[] px, out int ax, out int ay, out _, out _))
            {
                latestPixels = px;
                latestAx = ax;
                latestAy = ay;
            }
            return latestAx == burstCount - 1;
        }));

        Assert.Equal(burstCount - 1, latestAx);
        Assert.Equal((burstCount - 1) * 2, latestAy);
        Assert.Equal(GpuLightingMath.PackRgb(1f, 1f, 1f, 1f), latestPixels[0]);
        Assert.Equal(totalSubmitted, worker.SubmittedFrames);
        Assert.Equal(totalSubmitted, worker.CompletedFrames + worker.DroppedSubmissions);
        Assert.Equal(0, worker.WorkerErrors);
    }

    [Fact]
    public void SpecialVisionOverlay_RunsOnWorkerThread_RespectsMask_AndSurvivesExceptions()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 64);

        int mainThreadId = Environment.CurrentManagedThreadId;
        int overlayThreadId = -1;
        string? overlayThreadName = null;
        int overlayMaskSeen = 0;
        int overlayCalls = 0;

        var darkRgb = new float[4 * 4 * 3]; // all zeros -> 0xFF000000

        // 1. Mask == 0 must skip overlay completely
        Assert.True(worker.SubmitRawRgb(
            darkRgb, 0, 0, 4, 4, 1f,
            visionMask: 0,
            visionOverlay: (px, ax, ay, w, h, mask) => Interlocked.Increment(ref overlayCalls)));

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] darkPixels, out _, out _, out _, out _));
        Assert.Equal(0, Volatile.Read(ref overlayCalls));
        Assert.Equal(0xFF000000u, darkPixels[0]);

        // 2. Non-zero mask runs overlay on the dedicated worker thread and mutates pixels before publish
        Assert.True(worker.SubmitRawRgb(
            darkRgb, 100, 200, 4, 4, 1f,
            visionMask: GpuLightingMath.VisionSpelunker | GpuLightingMath.VisionDangerSense,
            visionOverlay: (px, ax, ay, w, h, mask) =>
            {
                overlayThreadId = Environment.CurrentManagedThreadId;
                overlayThreadName = Thread.CurrentThread.Name;
                overlayMaskSeen = mask;
                Interlocked.Increment(ref overlayCalls);
                px[0] = GpuLightingMath.MergeMinRgb(px[0], 200u, 170u, 50u);
            }));

        Assert.True(WaitForConsume(worker, ref seq, out uint[] boostedPixels, out _, out _, out _, out _));
        Assert.Equal(1, Volatile.Read(ref overlayCalls));
        Assert.NotEqual(mainThreadId, overlayThreadId);
        Assert.Equal("TerrariaFpsStub.LightPack", overlayThreadName);
        Assert.Equal(GpuLightingMath.VisionSpelunker | GpuLightingMath.VisionDangerSense, overlayMaskSeen);
        Assert.Equal(GpuLightingMath.MergeMinRgb(0xFF000000u, 200u, 170u, 50u), boostedPixels[0]);

        // 3. Throwing overlay must not kill the worker thread; packed pixels still publish and later frames succeed
        Assert.True(worker.SubmitRawRgb(
            darkRgb, 1, 1, 4, 4, 1f,
            visionMask: GpuLightingMath.VisionBiomeSight,
            visionOverlay: (px, ax, ay, w, h, mask) => throw new InvalidOperationException("simulated overlay failure")));

        Assert.True(WaitForConsume(worker, ref seq, out _, out _, out _, out _, out _));
        Assert.Equal(1, worker.OverlayErrors);
        Assert.True(worker.IsRunning);

        var whiteRgb = new float[4 * 4 * 3];
        for (int i = 0; i < whiteRgb.Length; i++) whiteRgb[i] = 1f;
        Assert.True(worker.SubmitRawRgb(whiteRgb, 2, 2, 4, 4, 1f));
        Assert.True(WaitForConsume(worker, ref seq, out uint[] recoveredPixels, out _, out _, out _, out _));
        Assert.Equal(0xFFFFFFFFu, recoveredPixels[0]);
    }

    [Fact]
    public void Reset_InvalidatesPublishedAndInFlightFrames_AndKeepsWorkerAlive()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 64);

        var rgb = new float[4 * 4 * 3];
        rgb[0] = 1f;
        Assert.True(worker.SubmitRawRgb(rgb, 1, 1, 4, 4, 1f));

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out _, out _, out _, out _, out _));

        // Pause worker in-flight on frame 2, call Reset(), then release worker
        using var inFlight = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        Assert.True(worker.SubmitRawRgb(
            rgb, 2, 2, 4, 4, 1f,
            visionMask: GpuLightingMath.VisionSpelunker,
            visionOverlay: (px, ax, ay, w, h, mask) =>
            {
                inFlight.Set();
                release.Wait(2000);
            }));

        Assert.True(inFlight.Wait(2000));
        worker.Reset();
        release.Set();

        // Give worker a moment to finish discarding the stale in-flight frame
        Thread.Sleep(25);

        // Neither the pre-reset frame nor the stale in-flight frame may be consumed
        int zeroSeq = 0;
        Assert.False(worker.TryConsumePacked(ref zeroSeq, out _, out _, out _, out _, out _));

        // Subsequent frames after Reset() must still process cleanly with a higher sequence
        rgb[0] = 0f;
        rgb[1] = 1f;
        Assert.True(worker.SubmitRawRgb(rgb, 33, 44, 4, 4, 1f));
        Assert.True(WaitForConsume(worker, ref seq, out uint[] postResetPixels, out int ax, out int ay, out _, out _));
        Assert.Equal(33, ax);
        Assert.Equal(44, ay);
        Assert.Equal(GpuLightingMath.PackRgb(0f, 1f, 0f, 1f), postResetPixels[0]);
    }

    [Fact]
    public void Shutdown_IsIdempotent_AndSafelyRejectsSubsequentCalls()
    {
        var worker = new AsyncLightPackWorker(initialCapacityCells: 32);
        Assert.True(worker.IsRunning);
        Assert.False(worker.IsShutdown);

        worker.Shutdown(500);
        worker.Shutdown(500); // idempotent

        Assert.True(worker.IsShutdown);
        Assert.False(worker.IsRunning);

        Assert.False(worker.TryBeginSubmit(4, 4, out _, out _, out _));
        Assert.False(worker.SubmitRawRgb(new float[4 * 4 * 3], 0, 0, 4, 4, 1f));
        int seq = 0;
        Assert.False(worker.TryConsumePacked(ref seq, out _, out _, out _, out _, out _));
        worker.Reset();
        worker.AbortSubmit();
        worker.Dispose();
    }

    [Fact]
    public void OversizedAndInvalidDimensions_AreClampedOrRejectedSafely()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 64);

        // Invalid dimensions rejected cleanly
        Assert.False(worker.TryBeginSubmit(0, 10, out _, out _, out _));
        Assert.False(worker.TryBeginSubmit(10, -3, out _, out _, out _));
        Assert.False(worker.SubmitRawRgb(null, 0, 0, 4, 4, 1f));
        Assert.False(worker.SubmitRawRgb(new float[3], 0, 0, 4, 4, 1f)); // buffer too short

        // TryBeginSubmit clamps both dimensions to MaxWidth x MaxHeight
        Assert.True(worker.TryBeginSubmit(900, 700, out float[] oversizedBuf, out int cw, out int ch));
        Assert.Equal(AsyncLightPackWorker.MaxWidth, cw);
        Assert.Equal(AsyncLightPackWorker.MaxHeight, ch);
        Assert.True(oversizedBuf.Length >= cw * ch * 3);
        worker.AbortSubmit();

        // Oversized width (> MaxWidth) with normal height via SubmitRawRgb
        const int wideW = AsyncLightPackWorker.MaxWidth + 20;
        const int shortH = 3;
        var wideRgb = new float[wideW * shortH * 3];
        for (int x = 0; x < wideW; x++)
        {
            for (int y = 0; y < shortH; y++)
            {
                int idx = (x * shortH + y) * 3;
                wideRgb[idx] = (x & 0xFF) / 255f;
                wideRgb[idx + 1] = y / 3f;
                wideRgb[idx + 2] = 0.5f;
            }
        }

        Assert.True(worker.SubmitRawRgb(wideRgb, 7, 8, wideW, shortH, 1f));
        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] widePixels, out _, out _, out int pw, out int ph));
        Assert.Equal(AsyncLightPackWorker.MaxWidth, pw);
        Assert.Equal(shortH, ph);
        Assert.Equal(GpuLightingMath.PackRgb((511 & 0xFF) / 255f, 2f / 3f, 0.5f, 1f), widePixels[2 * pw + 511]);

        // Oversized height (> MaxHeight) with small width tests per-column strided clamping
        const int narrowW = 4;
        const int tallH = AsyncLightPackWorker.MaxHeight + 15;
        var tallRgb = new float[narrowW * tallH * 3];
        for (int x = 0; x < narrowW; x++)
        {
            for (int y = 0; y < tallH; y++)
            {
                int idx = (x * tallH + y) * 3;
                tallRgb[idx] = x / 4f;
                tallRgb[idx + 1] = (y & 0xFF) / 255f;
                tallRgb[idx + 2] = 0.25f;
            }
        }

        Assert.True(worker.SubmitRawRgb(tallRgb, 9, 10, narrowW, tallH, 1f));
        Assert.True(WaitForConsume(worker, ref seq, out uint[] tallPixels, out _, out _, out pw, out ph));
        Assert.Equal(narrowW, pw);
        Assert.Equal(AsyncLightPackWorker.MaxHeight, ph);

        for (int x = 0; x < narrowW; x++)
        {
            // Verify first and last clamped row in every column match source (x, y)
            int lastY = AsyncLightPackWorker.MaxHeight - 1;
            Assert.Equal(GpuLightingMath.PackRgb(x / 4f, 0f, 0.25f, 1f), tallPixels[0 * pw + x]);
            Assert.Equal(GpuLightingMath.PackRgb(x / 4f, (lastY & 0xFF) / 255f, 0.25f, 1f), tallPixels[lastY * pw + x]);
        }
    }

    [Fact]
    public void AbortSubmit_ReleasesStagingSlotWithoutSubmittingWork()
    {
        using var worker = new AsyncLightPackWorker(initialCapacityCells: 32);

        Assert.True(worker.TryBeginSubmit(4, 4, out _, out _, out _));
        // Re-entrant TryBeginSubmit while a slot is open must fail safely
        Assert.False(worker.TryBeginSubmit(4, 4, out _, out _, out _));
        worker.AbortSubmit();

        // After aborting, reserving again succeeds cleanly
        Assert.True(worker.TryBeginSubmit(4, 4, out float[] rgb, out int cw, out int ch));
        rgb[0] = 1f;
        worker.CommitSubmit(0, 0, cw, ch, 1f);

        int seq = 0;
        Assert.True(WaitForConsume(worker, ref seq, out uint[] pixels, out _, out _, out _, out _));
        Assert.Equal(GpuLightingMath.PackRgb(1f, 0f, 0f, 1f), pixels[0]);
        Assert.Equal(1, worker.SubmittedFrames);
    }
}
