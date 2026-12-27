using System;
using System.Runtime.InteropServices;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compact 8-byte dirty minimap tile update enqueued from WorldMap hooks on the main thread
    /// and consumed by the background minimap preparation worker.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct MinimapTileEntry
    {
        public short X;
        public short Y;
        public ushort Type;
        public byte Light;
        public byte ColorPaint;

        public MinimapTileEntry(short x, short y, ushort type, byte light, byte colorPaint)
        {
            X = x;
            Y = y;
            Type = type;
            Light = light;
            ColorPaint = colorPaint;
        }
    }

    /// <summary>
    /// Compact 8-byte prepared minimap pixel ready for main-thread Texture2D upload.
    /// PackedColor uses XNA SurfaceFormat.Color (ABGR: R | G&lt;&lt;8 | B&lt;&lt;16 | A&lt;&lt;24).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct PreparedMinimapPixel
    {
        public short X;
        public short Y;
        public uint PackedColor;

        public PreparedMinimapPixel(short x, short y, uint packedColor)
        {
            X = x;
            Y = y;
            PackedColor = packedColor;
        }
    }

    /// <summary>
    /// Tight bounding rectangle for a prepared minimap micro-batch.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MinimapDirtyRect
    {
        public short MinX;
        public short MinY;
        public short MaxX;
        public short MaxY;
        public int PixelCount;

        public MinimapDirtyRect(short minX, short minY, short maxX, short maxY, int pixelCount)
        {
            MinX = minX;
            MinY = minY;
            MaxX = maxX;
            MaxY = maxY;
            PixelCount = pixelCount;
        }
    }

    /// <summary>
    /// Pure .NET Framework 4.8 asynchronous minimap color preparation worker.
    ///
    /// Architecture:
    /// - Lock-free single-producer / single-consumer (SPSC) fixed-capacity input ring
    ///   (QueueCapacity = 8192) so WorldMap updates on the game thread never block or allocate.
    /// - Persistent background worker thread ("TerrariaFpsStub.MinimapPrep") drains tile
    ///   updates, computes packed ABGR colors from a pre-copied uint[] palette + brightness
    ///   scaling, groups updates into spatially bounded dirty micro-batches, and publishes
    ///   them into a pre-allocated double/multi-buffered output ring.
    /// - Main thread calls DrainPrepared(maxPixelsPerFrame, uploadBatch) to apply prepared
    ///   pixels under a strict per-frame budget without ever touching XNA/D3D9 off-thread.
    /// </summary>
    internal sealed class AsyncMinimapWorker : IDisposable
    {
        public const int QueueCapacity = 8192;
        public const int QueueMask = QueueCapacity - 1;

        public const int MaxBatchPixels = 512;
        public const int OutputRingCapacity = 16;
        public const int OutputRingMask = OutputRingCapacity - 1;
        public const int MaxBatchSpatialSpan = 64;

        private sealed class PreparedBatchSlot
        {
            public readonly PreparedMinimapPixel[] Pixels;
            public int Count;
            public int ReadOffset;
            public short MinX;
            public short MinY;
            public short MaxX;
            public short MaxY;
            public int Generation;

            public PreparedBatchSlot(int capacity)
            {
                Pixels = new PreparedMinimapPixel[capacity];
            }
        }

        // SPSC input ring (producer: game thread, consumer: worker thread)
        private readonly MinimapTileEntry[] _inputRing = new MinimapTileEntry[QueueCapacity];
        private readonly int[] _inputGenerations = new int[QueueCapacity];
        private int _inWrite;
        private int _inRead;

        // SPSC output ring of pre-allocated micro-batch slots (producer: worker, consumer: game thread)
        private readonly PreparedBatchSlot[] _outputRing;
        private int _outWrite;
        private int _outRead;

        // Pre-allocated main-thread scratch buffer for partial-budget batch slicing (zero allocations)
        private readonly PreparedMinimapPixel[] _drainScratch = new PreparedMinimapPixel[MaxBatchPixels];
        private readonly object _consumerLock = new object();

        // Pre-copied palette tables (published atomically via Volatile.Write)
        private uint[] _palette;
        private uint[] _paintPalette;

        // Worker lifecycle & wake coordination
        private readonly object _lifecycleLock = new object();
        private readonly AutoResetEvent _workSignal = new AutoResetEvent(false);
        private Thread _workerThread;
        private int _generation;
        private int _workerWaiting;
        private int _workerAlive;
        private int _stopRequested;
        private int _signalDisposed;

        // Diagnostic counters
        private long _enqueuedTiles;
        private long _droppedTiles;
        private long _preparedPixels;
        private long _drainedPixels;
        private long _batchesCompleted;

        public long EnqueuedTiles => Interlocked.Read(ref _enqueuedTiles);
        public long DroppedTiles => Interlocked.Read(ref _droppedTiles);
        public long PreparedPixels => Interlocked.Read(ref _preparedPixels);
        public long DrainedPixels => Interlocked.Read(ref _drainedPixels);
        public long BatchesCompleted => Interlocked.Read(ref _batchesCompleted);

        public bool IsRunning => Volatile.Read(ref _workerAlive) != 0;
        public int Generation => Volatile.Read(ref _generation);
        public bool HasPalette => Volatile.Read(ref _palette) != null;

        public int PendingInputCount
        {
            get
            {
                int count = unchecked(Volatile.Read(ref _inWrite) - Volatile.Read(ref _inRead));
                return count < 0 ? 0 : count;
            }
        }

        public int PendingBatchCount
        {
            get
            {
                int count = unchecked(Volatile.Read(ref _outWrite) - Volatile.Read(ref _outRead));
                return count < 0 ? 0 : count;
            }
        }

        public AsyncMinimapWorker(bool autoStart = true)
        {
            _outputRing = new PreparedBatchSlot[OutputRingCapacity];
            for (int i = 0; i < OutputRingCapacity; i++)
            {
                _outputRing[i] = new PreparedBatchSlot(MaxBatchPixels);
            }

            if (autoStart)
            {
                Start();
            }
        }

        /// <summary>
        /// Starts the persistent background preparation thread if not already running or shut down.
        /// </summary>
        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_workerThread != null || Volatile.Read(ref _stopRequested) != 0)
                {
                    return;
                }

                Volatile.Write(ref _workerAlive, 1);
                var thread = new Thread(WorkerLoop)
                {
                    Name = "TerrariaFpsStub.MinimapPrep",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
                _workerThread = thread;
                thread.Start();
            }
        }

        /// <summary>
        /// Atomically installs a defensive copy of the packed ABGR color palette
        /// (converted from Terraria.Map.MapHelper.colorLookup on the main thread).
        /// </summary>
        public void SetPalette(uint[] packedColors)
        {
            if (packedColors == null || packedColors.Length == 0)
            {
                Volatile.Write(ref _palette, null);
                return;
            }

            var copy = new uint[packedColors.Length];
            Buffer.BlockCopy(packedColors, 0, copy, 0, packedColors.Length * sizeof(uint));
            Volatile.Write(ref _palette, copy);
        }

        /// <summary>
        /// Optionally installs a defensive copy of packed ABGR paint tint colors indexed by MapTile.Color.
        /// </summary>
        public void SetPaintPalette(uint[] packedPaintColors)
        {
            if (packedPaintColors == null || packedPaintColors.Length == 0)
            {
                Volatile.Write(ref _paintPalette, null);
                return;
            }

            var copy = new uint[packedPaintColors.Length];
            Buffer.BlockCopy(packedPaintColors, 0, copy, 0, packedPaintColors.Length * sizeof(uint));
            Volatile.Write(ref _paintPalette, copy);
        }

        /// <summary>
        /// Non-blocking, zero-allocation lock-free enqueue into the SPSC ring buffer.
        /// Returns false and increments DroppedTiles if the ring is full or the worker is stopped.
        /// </summary>
        public bool Enqueue(short x, short y, ushort type, byte light, byte colorPaint)
        {
            return Enqueue(new MinimapTileEntry(x, y, type, light, colorPaint));
        }

        /// <summary>
        /// Non-blocking, zero-allocation lock-free enqueue into the SPSC ring buffer.
        /// Returns false and increments DroppedTiles if the ring is full or the worker is stopped.
        /// </summary>
        public bool Enqueue(MinimapTileEntry entry)
        {
            if (Volatile.Read(ref _stopRequested) != 0)
            {
                return false;
            }

            int write = Volatile.Read(ref _inWrite);
            int read = Volatile.Read(ref _inRead);
            if (unchecked(write - read) >= QueueCapacity)
            {
                Interlocked.Increment(ref _droppedTiles);
                return false;
            }

            int slot = write & QueueMask;
            int gen = Volatile.Read(ref _generation);
            _inputRing[slot] = entry;
            _inputGenerations[slot] = gen;
            Volatile.Write(ref _inWrite, unchecked(write + 1));
            Interlocked.Increment(ref _enqueuedTiles);

            // Dekker store-load fence paired with worker's wait check: wake only when worker is waiting.
            Thread.MemoryBarrier();
            if (Volatile.Read(ref _workerWaiting) != 0 &&
                Interlocked.Exchange(ref _workerWaiting, 0) == 1)
            {
                SignalWorkerSafe();
            }

            return true;
        }

        /// <summary>
        /// Drains prepared minimap pixels on the main thread up to maxPixelsPerFrame.
        /// Invokes uploadBatch(buffer, count) with zero allocations.
        /// Returns the total number of pixels drained during this call.
        /// </summary>
        public int DrainPrepared(int maxPixelsPerFrame, Action<PreparedMinimapPixel[], int> uploadBatch)
        {
            return DrainPreparedInternal(maxPixelsPerFrame, uploadBatch, null);
        }

        /// <summary>
        /// Drains prepared minimap pixels on the main thread up to maxPixelsPerFrame,
        /// providing both the packed pixel slice and its tight dirty bounding rectangle.
        /// </summary>
        public int DrainPrepared(
            int maxPixelsPerFrame,
            Action<PreparedMinimapPixel[], int, MinimapDirtyRect> uploadBatchWithRect)
        {
            return DrainPreparedInternal(maxPixelsPerFrame, null, uploadBatchWithRect);
        }

        private int DrainPreparedInternal(
            int maxPixelsPerFrame,
            Action<PreparedMinimapPixel[], int> uploadBatch,
            Action<PreparedMinimapPixel[], int, MinimapDirtyRect> uploadBatchWithRect)
        {
            if (maxPixelsPerFrame <= 0)
            {
                return 0;
            }

            int totalDrained = 0;
            bool freedSlot = false;

            lock (_consumerLock)
            {
                int budget = maxPixelsPerFrame;
                int outRead = Volatile.Read(ref _outRead);
                int outWrite = Volatile.Read(ref _outWrite);
                int currentGen = Volatile.Read(ref _generation);

                while (budget > 0 && outRead != outWrite)
                {
                    PreparedBatchSlot slot = _outputRing[outRead & OutputRingMask];

                    // Discard stale batches from before the latest Reset().
                    if (slot.Generation != currentGen || slot.Count <= 0 || slot.ReadOffset >= slot.Count)
                    {
                        slot.ReadOffset = 0;
                        outRead = unchecked(outRead + 1);
                        Volatile.Write(ref _outRead, outRead);
                        freedSlot = true;
                        continue;
                    }

                    int remaining = slot.Count - slot.ReadOffset;
                    if (slot.ReadOffset == 0 && remaining <= budget)
                    {
                        // Fast path: whole batch fits within remaining budget -> zero copy.
                        int count = remaining;
                        MinimapDirtyRect rect = new MinimapDirtyRect(
                            slot.MinX, slot.MinY, slot.MaxX, slot.MaxY, count);
                        try
                        {
                            if (uploadBatch != null)
                            {
                                uploadBatch(slot.Pixels, count);
                            }
                            else if (uploadBatchWithRect != null)
                            {
                                uploadBatchWithRect(slot.Pixels, count, rect);
                            }
                        }
                        finally
                        {
                            slot.ReadOffset = 0;
                            outRead = unchecked(outRead + 1);
                            Volatile.Write(ref _outRead, outRead);
                            freedSlot = true;
                        }

                        totalDrained += count;
                        budget -= count;
                        Interlocked.Add(ref _drainedPixels, count);
                    }
                    else
                    {
                        // Partial-budget slice: copy only up to remaining budget into scratch buffer.
                        int take = remaining < budget ? remaining : budget;
                        int offset = slot.ReadOffset;
                        Array.Copy(slot.Pixels, offset, _drainScratch, 0, take);

                        MinimapDirtyRect rect = default(MinimapDirtyRect);
                        if (uploadBatchWithRect != null)
                        {
                            rect = ComputeDirtyRect(_drainScratch, take);
                        }

                        bool finishedBatch = (offset + take) >= slot.Count;
                        try
                        {
                            if (uploadBatch != null)
                            {
                                uploadBatch(_drainScratch, take);
                            }
                            else if (uploadBatchWithRect != null)
                            {
                                uploadBatchWithRect(_drainScratch, take, rect);
                            }
                        }
                        finally
                        {
                            if (finishedBatch)
                            {
                                slot.ReadOffset = 0;
                                outRead = unchecked(outRead + 1);
                                Volatile.Write(ref _outRead, outRead);
                                freedSlot = true;
                            }
                            else
                            {
                                slot.ReadOffset = offset + take;
                            }
                        }

                        totalDrained += take;
                        budget -= take;
                        Interlocked.Add(ref _drainedPixels, take);
                    }

                    outWrite = Volatile.Read(ref _outWrite);
                    currentGen = Volatile.Read(ref _generation);
                }
            }

            if (freedSlot)
            {
                Thread.MemoryBarrier();
                if (Volatile.Read(ref _workerWaiting) != 0 &&
                    Interlocked.Exchange(ref _workerWaiting, 0) == 1)
                {
                    SignalWorkerSafe();
                }
            }

            return totalDrained;
        }

        /// <summary>
        /// Discards all queued, in-flight, and prepared minimap entries (e.g. on WorldMap.Clear() or world switch).
        /// </summary>
        public void Reset()
        {
            Interlocked.Increment(ref _generation);

            lock (_consumerLock)
            {
                int outRead = Volatile.Read(ref _outRead);
                int outWrite = Volatile.Read(ref _outWrite);
                while (outRead != outWrite)
                {
                    _outputRing[outRead & OutputRingMask].ReadOffset = 0;
                    outRead = unchecked(outRead + 1);
                }
                Volatile.Write(ref _outRead, outWrite);
            }

            SignalWorkerSafe();
        }

        /// <summary>
        /// Resets diagnostic counters without disturbing active queues or the worker thread.
        /// </summary>
        public void ResetStats()
        {
            Interlocked.Exchange(ref _enqueuedTiles, 0);
            Interlocked.Exchange(ref _droppedTiles, 0);
            Interlocked.Exchange(ref _preparedPixels, 0);
            Interlocked.Exchange(ref _drainedPixels, 0);
            Interlocked.Exchange(ref _batchesCompleted, 0);
        }

        /// <summary>
        /// Signals the background worker to stop and waits up to timeoutMs for clean exit.
        /// Returns true if the worker is stopped (or was never started).
        /// </summary>
        public bool Shutdown(int timeoutMs = 200)
        {
            if (timeoutMs < 0)
            {
                timeoutMs = 0;
            }

            Volatile.Write(ref _stopRequested, 1);
            SignalWorkerSafe();

            Thread threadToJoin;
            lock (_lifecycleLock)
            {
                threadToJoin = _workerThread;
            }

            bool exited = true;
            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                exited = threadToJoin.Join(timeoutMs);
            }

            if (exited)
            {
                lock (_lifecycleLock)
                {
                    _workerThread = null;
                }

                if (Interlocked.Exchange(ref _signalDisposed, 1) == 0)
                {
                    try
                    {
                        _workSignal.Dispose();
                    }
                    catch
                    {
                    }
                }
            }

            return exited;
        }

        public void Dispose()
        {
            Shutdown();
        }

        /// <summary>
        /// Pure CPU packed ABGR color calculation matching XNA Color.PackedValue layout
        /// (R | G&lt;&lt;8 | B&lt;&lt;16 | A&lt;&lt;24) with Terraria light brightness scaling and optional paint tint.
        /// </summary>
        public static uint ComputePackedColor(
            uint basePackedColor,
            byte light,
            byte colorPaint = 0,
            uint[] paintLookup = null)
        {
            if (light == 0)
            {
                return 0u;
            }

            uint a = (basePackedColor >> 24) & 0xFFu;
            if (a == 0u)
            {
                return 0u;
            }

            uint r = basePackedColor & 0xFFu;
            uint g = (basePackedColor >> 8) & 0xFFu;
            uint b = (basePackedColor >> 16) & 0xFFu;

            if (colorPaint != 0 && paintLookup != null && colorPaint < paintLookup.Length)
            {
                uint paint = paintLookup[colorPaint];
                if ((paint & 0xFF000000u) != 0u)
                {
                    uint pr = paint & 0xFFu;
                    uint pg = (paint >> 8) & 0xFFu;
                    uint pb = (paint >> 16) & 0xFFu;
                    r = (r * pr) / 255u;
                    g = (g * pg) / 255u;
                    b = (b * pb) / 255u;
                }
            }

            if (light < 255)
            {
                uint l = light;
                r = (r * l) / 255u;
                g = (g * l) / 255u;
                b = (b * l) / 255u;
            }

            return r | (g << 8) | (b << 16) | (a << 24);
        }

        public string FormatDiagnostics()
        {
            return $"MinimapPrep: running={IsRunning} palette={HasPalette} enqueued={EnqueuedTiles} " +
                   $"dropped={DroppedTiles} prepared={PreparedPixels} drained={DrainedPixels} " +
                   $"batches={BatchesCompleted} pendingIn={PendingInputCount} pendingOut={PendingBatchCount}";
        }

        private void SignalWorkerSafe()
        {
            if (Volatile.Read(ref _signalDisposed) != 0)
            {
                return;
            }

            try
            {
                _workSignal.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void WorkerLoop()
        {
            try
            {
                while (Volatile.Read(ref _stopRequested) == 0)
                {
                    if (!ProcessAvailableEntries())
                    {
                        Volatile.Write(ref _workerWaiting, 1);
                        Thread.MemoryBarrier();

                        if (Volatile.Read(ref _stopRequested) != 0)
                        {
                            Volatile.Write(ref _workerWaiting, 0);
                            break;
                        }

                        if (Volatile.Read(ref _inWrite) != Volatile.Read(ref _inRead) &&
                            HasOutputCapacity())
                        {
                            Volatile.Write(ref _workerWaiting, 0);
                            continue;
                        }

                        WaitForSignalSafe(25);
                        Volatile.Write(ref _workerWaiting, 0);
                    }
                }
            }
            catch
            {
                // Background worker must never crash the host process.
            }
            finally
            {
                Volatile.Write(ref _workerWaiting, 0);
                Volatile.Write(ref _workerAlive, 0);
            }
        }

        private bool HasOutputCapacity()
        {
            int outWrite = Volatile.Read(ref _outWrite);
            int outRead = Volatile.Read(ref _outRead);
            return unchecked(outWrite - outRead) < OutputRingCapacity;
        }

        private bool ProcessAvailableEntries()
        {
            int inRead = Volatile.Read(ref _inRead);
            int inWrite = Volatile.Read(ref _inWrite);
            if (inRead == inWrite)
            {
                return false;
            }

            int outWrite = Volatile.Read(ref _outWrite);
            int outRead = Volatile.Read(ref _outRead);
            if (unchecked(outWrite - outRead) >= OutputRingCapacity)
            {
                // Still discard stale input entries from an older generation even when output is full.
                int curGen = Volatile.Read(ref _generation);
                bool discardedAny = false;
                while (inRead != inWrite && Volatile.Read(ref _stopRequested) == 0)
                {
                    int idx = inRead & QueueMask;
                    if (_inputGenerations[idx] == curGen)
                    {
                        break;
                    }

                    inRead = unchecked(inRead + 1);
                    Volatile.Write(ref _inRead, inRead);
                    discardedAny = true;
                }

                return discardedAny;
            }

            PreparedBatchSlot slot = _outputRing[outWrite & OutputRingMask];
            PreparedMinimapPixel[] dest = slot.Pixels;
            uint[] palette = Volatile.Read(ref _palette);
            uint[] paintPalette = Volatile.Read(ref _paintPalette);

            int batchCount = 0;
            int batchGen = Volatile.Read(ref _generation);
            short minX = 0;
            short minY = 0;
            short maxX = 0;
            short maxY = 0;
            bool progressed = false;

            while (inRead != inWrite && Volatile.Read(ref _stopRequested) == 0)
            {
                int idx = inRead & QueueMask;
                int entryGen = _inputGenerations[idx];
                int curGen = Volatile.Read(ref _generation);

                if (entryGen != curGen)
                {
                    // Stale pre-reset item: advance past it without emitting.
                    inRead = unchecked(inRead + 1);
                    Volatile.Write(ref _inRead, inRead);
                    progressed = true;

                    if (batchCount > 0 && batchGen != curGen)
                    {
                        batchCount = 0;
                        batchGen = curGen;
                    }
                    continue;
                }

                if (batchCount > 0 && batchGen != curGen)
                {
                    batchCount = 0;
                }
                batchGen = curGen;

                MinimapTileEntry entry = _inputRing[idx];

                // If this tile jumps outside the spatial span of the current micro-batch,
                // publish the current tight micro-batch first (without consuming this entry yet).
                if (batchCount > 0)
                {
                    short candMinX = entry.X < minX ? entry.X : minX;
                    short candMaxX = entry.X > maxX ? entry.X : maxX;
                    short candMinY = entry.Y < minY ? entry.Y : minY;
                    short candMaxY = entry.Y > maxY ? entry.Y : maxY;
                    if ((candMaxX - candMinX) > MaxBatchSpatialSpan ||
                        (candMaxY - candMinY) > MaxBatchSpatialSpan)
                    {
                        break;
                    }
                }

                // Consume entry from input ring.
                inRead = unchecked(inRead + 1);
                Volatile.Write(ref _inRead, inRead);
                progressed = true;

                uint baseColor = 0u;
                if (palette != null && entry.Type < palette.Length)
                {
                    baseColor = palette[entry.Type];
                }

                uint packed = ComputePackedColor(baseColor, entry.Light, entry.ColorPaint, paintPalette);
                dest[batchCount] = new PreparedMinimapPixel(entry.X, entry.Y, packed);

                if (batchCount == 0)
                {
                    minX = entry.X;
                    maxX = entry.X;
                    minY = entry.Y;
                    maxY = entry.Y;
                }
                else
                {
                    if (entry.X < minX) minX = entry.X;
                    if (entry.X > maxX) maxX = entry.X;
                    if (entry.Y < minY) minY = entry.Y;
                    if (entry.Y > maxY) maxY = entry.Y;
                }

                batchCount++;
                if (batchCount >= MaxBatchPixels)
                {
                    break;
                }

                if (inRead == inWrite)
                {
                    inWrite = Volatile.Read(ref _inWrite);
                }
            }

            if (batchCount > 0 && batchGen == Volatile.Read(ref _generation))
            {
                slot.Count = batchCount;
                slot.ReadOffset = 0;
                slot.MinX = minX;
                slot.MinY = minY;
                slot.MaxX = maxX;
                slot.MaxY = maxY;
                slot.Generation = batchGen;

                Volatile.Write(ref _outWrite, unchecked(outWrite + 1));
                Interlocked.Add(ref _preparedPixels, batchCount);
                Interlocked.Increment(ref _batchesCompleted);
            }

            return progressed;
        }

        private void WaitForSignalSafe(int timeoutMs)
        {
            if (Volatile.Read(ref _signalDisposed) != 0)
            {
                return;
            }

            try
            {
                _workSignal.WaitOne(timeoutMs);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static MinimapDirtyRect ComputeDirtyRect(PreparedMinimapPixel[] pixels, int count)
        {
            if (count <= 0)
            {
                return default(MinimapDirtyRect);
            }

            short minX = pixels[0].X;
            short maxX = minX;
            short minY = pixels[0].Y;
            short maxY = minY;

            for (int i = 1; i < count; i++)
            {
                short x = pixels[i].X;
                short y = pixels[i].Y;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }

            return new MinimapDirtyRect(minX, minY, maxX, maxY, count);
        }
    }
}
