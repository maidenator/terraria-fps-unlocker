using System;
using System.Runtime.InteropServices;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compact 4-byte per-tile liquid and geometry snapshot copied from Main.tile[x, y]
    /// on the main thread for off-thread liquid draw preparation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct LiquidTileCell
    {
        public const byte LiquidWater = 0;
        public const byte LiquidLava = 1;
        public const byte LiquidHoney = 2;
        public const byte LiquidShimmer = 3;

        public const byte FlagActive = 1 << 0;
        public const byte FlagSolid = 1 << 1;
        public const byte FlagHalfBrick = 1 << 2;
        public const byte FlagSlope = 1 << 3;
        public const byte FlagHasWall = 1 << 4;

        public byte Liquid;
        public byte LiquidType;
        public byte Flags;
        public byte Reserved;

        public bool IsActive => (Flags & FlagActive) != 0;
        public bool IsSolid => (Flags & FlagSolid) != 0;
        public bool IsHalfBrick => (Flags & FlagHalfBrick) != 0;
        public bool HasSlope => (Flags & FlagSlope) != 0;
        public bool HasWall => (Flags & FlagHasWall) != 0;
        public bool IsFullSolid => (Flags & (FlagActive | FlagSolid | FlagHalfBrick | FlagSlope)) == (FlagActive | FlagSolid);
    }

    /// <summary>
    /// Pure-CPU prepared liquid draw cell produced by <see cref="AsyncLiquidPrepWorker"/>
    /// off-thread and consumed strictly on the main thread.
    /// </summary>
    internal struct PreparedLiquidCell
    {
        public const byte SideLeft = 1 << 0;
        public const byte SideRight = 1 << 1;
        public const byte SideTop = 1 << 2;
        public const byte SideBottom = 1 << 3;

        public float Opacity;
        public byte Type;
        public byte VisibleSidesMask;
        public bool IsVisible;
        public bool HasWall;
        public bool IsSurfaceLiquid;
        public float VisibleLeftWall;
        public float VisibleRightWall;
        public float VisibleTopWall;
        public float VisibleBottomWall;
    }

    /// <summary>
    /// Key uniquely identifying the tile rectangle, animation frame, and simulation tick
    /// associated with a prepared liquid buffer.
    /// </summary>
    internal struct LiquidPrepKey
    {
        public int RectX;
        public int RectY;
        public int RectW;
        public int RectH;
        public int AnimFrame;
        public uint Tick;
        public int Generation;

        public LiquidPrepKey(int rectX, int rectY, int rectW, int rectH, int animFrame, uint tick, int generation)
        {
            RectX = rectX;
            RectY = rectY;
            RectW = rectW;
            RectH = rectH;
            AnimFrame = animFrame;
            Tick = tick;
            Generation = generation;
        }

        public bool Matches(int rectX, int rectY, int rectW, int rectH, int animFrame, uint tick, uint maxTickDrift)
        {
            if (RectX != rectX || RectY != rectY || RectW != rectW || RectH != rectH || AnimFrame != animFrame)
            {
                return false;
            }
            if (maxTickDrift == 0u)
            {
                return Tick == tick;
            }
            return unchecked(tick - Tick) <= maxTickDrift;
        }
    }

    /// <summary>
    /// Snapshot of a completed off-thread liquid preparation buffer returned to the main thread.
    /// </summary>
    internal struct PreparedLiquidResult
    {
        public PreparedLiquidCell[] Cells;
        public LiquidPrepKey Key;
        public int VisibleCount;
        public bool HasShimmer;

        public int CellCount => Key.RectW * Key.RectH;
    }

    /// <summary>
    /// Persistent background worker that computes Terraria liquid visibility, surface smoothing,
    /// solid-neighbor clipping, and opacity off-thread across pre-allocated double buffers.
    /// Pure CPU, zero per-frame allocations, and strictly .NET Framework 4.8 compatible.
    /// </summary>
    internal sealed class AsyncLiquidPrepWorker : IDisposable
    {
        public const int MaxWidth = 256;
        public const int MaxHeight = 256;
        public const int MaxCells = MaxWidth * MaxHeight;
        public const int CachePadding = 2;
        public const float MinLiquidSize = 0.25f;

        public const float DefaultWaterOpacity = 0.6f;
        public const float DefaultLavaOpacity = 0.95f;
        public const float DefaultHoneyOpacity = 0.95f;
        public const float DefaultShimmerOpacity = 0.75f;

        internal struct LiquidWorkCell
        {
            public float LiquidLevel;
            public float TopWall;
            public float BottomWall;
            public float LeftWall;
            public float RightWall;
            public byte Type;
            public bool HasLiquid;
            public bool IsFullSolid;
            public bool IsHalfBrick;
            public bool HasWall;
            public bool IsSurface;
        }

        private struct OutputMeta
        {
            public LiquidPrepKey Key;
            public int VisibleCount;
            public bool HasShimmer;
            public bool Valid;
        }

        private readonly object _sync = new object();
        private readonly AutoResetEvent _workSignal = new AutoResetEvent(false);
        private readonly ManualResetEvent _idleEvent = new ManualResetEvent(true);
        private readonly int _maxWidth;
        private readonly int _maxHeight;
        private readonly int _maxCells;
        private readonly float[] _defaultOpacities;

        // Triple-buffered input snapshots (main-write, pending-latest, worker-read) so neither
        // thread ever blocks or races on input tile data.
        private readonly LiquidTileCell[][] _inputBuffers;
        private int _mainWriteInputIdx = 0;
        private int _pendingInputIdx = 1;
        private int _workerReadInputIdx = 2;
        private bool _hasPendingInput;
        private LiquidPrepKey _pendingKey;

        // Scratch pass array owned exclusively by the worker thread.
        private readonly LiquidWorkCell[] _scratch;

        // Double-buffered output arrays: worker writes back buffer while main reads front buffer.
        private readonly PreparedLiquidCell[][] _outputBuffers;
        private readonly OutputMeta[] _outputMeta = new OutputMeta[2];
        private int _frontOutputIdx = -1;
        private int _pinnedOutputIdx = -1;

        private Thread _workerThread;
        private int _generation;
        private bool _workerBusy;
        private volatile bool _shutdownRequested;
        private volatile bool _isShutdown;
        private volatile bool _isRunning;

        private long _snapshotsSubmitted;
        private long _computationsCompleted;
        private long _cacheHits;
        private long _syncFallbacks;

        public int MaxWidthLimit => _maxWidth;
        public int MaxHeightLimit => _maxHeight;
        public int MaxCellsLimit => _maxCells;
        public bool IsRunning => _isRunning;
        public bool IsShutdown => _isShutdown;
        public long SnapshotsSubmitted => Interlocked.Read(ref _snapshotsSubmitted);
        public long ComputationsCompleted => Interlocked.Read(ref _computationsCompleted);
        public long CacheHits => Interlocked.Read(ref _cacheHits);
        public long SyncFallbacks => Interlocked.Read(ref _syncFallbacks);

        public bool HasReadyResult
        {
            get
            {
                lock (_sync)
                {
                    return _frontOutputIdx >= 0 && _outputMeta[_frontOutputIdx].Valid;
                }
            }
        }

        public AsyncLiquidPrepWorker(
            int maxWidth = MaxWidth,
            int maxHeight = MaxHeight,
            int maxCells = MaxCells,
            float[] defaultOpacities = null,
            bool startImmediately = true)
        {
            if (maxWidth <= 0) throw new ArgumentOutOfRangeException(nameof(maxWidth));
            if (maxHeight <= 0) throw new ArgumentOutOfRangeException(nameof(maxHeight));
            if (maxCells <= 0) throw new ArgumentOutOfRangeException(nameof(maxCells));

            _maxWidth = maxWidth;
            _maxHeight = maxHeight;
            long maxArea = (long)maxWidth * maxHeight;
            _maxCells = maxCells < maxArea ? maxCells : (int)maxArea;
            _defaultOpacities = NormalizeOpacities(defaultOpacities);

            _inputBuffers = new LiquidTileCell[3][];
            for (int i = 0; i < 3; i++)
            {
                _inputBuffers[i] = new LiquidTileCell[_maxCells];
            }

            _scratch = new LiquidWorkCell[_maxCells];

            _outputBuffers = new PreparedLiquidCell[2][];
            _outputBuffers[0] = new PreparedLiquidCell[_maxCells];
            _outputBuffers[1] = new PreparedLiquidCell[_maxCells];

            if (startImmediately)
            {
                StartWorkerThread();
            }
        }

        /// <summary>
        /// Column-major flat index matching Terraria's Main.tile[x, y] and LiquidRenderer._drawCache layout.
        /// </summary>
        public static int CellIndex(int localX, int localY, int height)
        {
            return localX * height + localY;
        }

        /// <summary>
        /// Clamps a requested tile rectangle to the worker's x86-safe dimensions and cell budget.
        /// </summary>
        public static bool ClampRectToBudget(
            int rectW, int rectH,
            int maxWidth, int maxHeight, int maxCells,
            out int clampedW, out int clampedH)
        {
            if (rectW <= 0 || rectH <= 0 || maxWidth <= 0 || maxHeight <= 0 || maxCells <= 0)
            {
                clampedW = 0;
                clampedH = 0;
                return false;
            }

            int w = rectW > maxWidth ? maxWidth : rectW;
            int h = rectH > maxHeight ? maxHeight : rectH;

            if ((long)w * h > maxCells)
            {
                if (w >= h)
                {
                    w = maxCells / h;
                    if (w <= 0)
                    {
                        w = 1;
                        h = maxCells;
                    }
                }
                else
                {
                    h = maxCells / w;
                    if (h <= 0)
                    {
                        h = 1;
                        w = maxCells;
                    }
                }
            }

            clampedW = w;
            clampedH = h;
            return clampedW > 0 && clampedH > 0;
        }

        /// <summary>
        /// Returns true if the requested rectangle fits inside the pre-allocated buffers without clamping.
        /// </summary>
        public bool CanFitExact(int rectW, int rectH)
        {
            return rectW > 0
                && rectH > 0
                && rectW <= _maxWidth
                && rectH <= _maxHeight
                && (long)rectW * rectH <= _maxCells;
        }

        /// <summary>
        /// Returns the default opacity for a given Terraria liquid type (0=water, 1=lava, 2=honey, 3=shimmer).
        /// </summary>
        public static float GetDefaultOpacity(byte liquidType, float[] opacities = null)
        {
            if (opacities != null && liquidType < opacities.Length)
            {
                return opacities[liquidType];
            }

            switch (liquidType)
            {
                case LiquidTileCell.LiquidWater: return DefaultWaterOpacity;
                case LiquidTileCell.LiquidLava: return DefaultLavaOpacity;
                case LiquidTileCell.LiquidHoney: return DefaultHoneyOpacity;
                case LiquidTileCell.LiquidShimmer: return DefaultShimmerOpacity;
                default: return DefaultWaterOpacity;
            }
        }

        /// <summary>
        /// Acquires the main-thread-owned pre-allocated input buffer for a zero-allocation snapshot fill.
        /// Must be followed by <see cref="CommitInputBuffer"/> if the fill succeeds.
        /// </summary>
        public bool TryAcquireInputBuffer(
            int rectW, int rectH,
            out LiquidTileCell[] buffer,
            out int clampedW, out int clampedH)
        {
            if (_shutdownRequested || _isShutdown)
            {
                buffer = null;
                clampedW = 0;
                clampedH = 0;
                return false;
            }

            if (!ClampRectToBudget(rectW, rectH, _maxWidth, _maxHeight, _maxCells, out clampedW, out clampedH))
            {
                buffer = null;
                return false;
            }

            buffer = _inputBuffers[_mainWriteInputIdx];
            return true;
        }

        /// <summary>
        /// Publishes the main-thread-owned input buffer to the background worker without blocking.
        /// </summary>
        public bool CommitInputBuffer(int rectX, int rectY, int clampedW, int clampedH, int animFrame, uint tick)
        {
            if (_shutdownRequested || _isShutdown || clampedW <= 0 || clampedH <= 0 || (long)clampedW * clampedH > _maxCells)
            {
                return false;
            }

            EnsureStarted();

            lock (_sync)
            {
                if (_shutdownRequested || _isShutdown)
                {
                    return false;
                }

                // Swap main-write slot with pending slot; the worker never touches either while swapping.
                int temp = _mainWriteInputIdx;
                _mainWriteInputIdx = _pendingInputIdx;
                _pendingInputIdx = temp;

                _pendingKey = new LiquidPrepKey(rectX, rectY, clampedW, clampedH, animFrame, tick, _generation);
                _hasPendingInput = true;
                _idleEvent.Reset();
            }

            Interlocked.Increment(ref _snapshotsSubmitted);
            try
            {
                _workSignal.Set();
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Copies a column-major <see cref="LiquidTileCell"/> snapshot (clamped to worker bounds)
        /// into the pre-allocated input slot and wakes the background worker.
        /// </summary>
        public bool SubmitSnapshot(
            LiquidTileCell[] sourceCells,
            int sourceWidth, int sourceHeight,
            int rectX, int rectY, int rectW, int rectH,
            int animFrame, uint tick)
        {
            if (sourceCells == null || sourceWidth <= 0 || sourceHeight <= 0)
            {
                return false;
            }

            if (!TryAcquireInputBuffer(rectW, rectH, out LiquidTileCell[] dest, out int cw, out int ch))
            {
                return false;
            }

            int copyW = cw < sourceWidth ? cw : sourceWidth;
            int copyH = ch < sourceHeight ? ch : sourceHeight;
            int totalCells = cw * ch;

            if (copyW == cw && copyH == ch && sourceHeight == ch && totalCells <= sourceCells.Length)
            {
                Array.Copy(sourceCells, 0, dest, 0, totalCells);
            }
            else
            {
                Array.Clear(dest, 0, totalCells);
                for (int lx = 0; lx < copyW; lx++)
                {
                    int srcCol = lx * sourceHeight;
                    int dstCol = lx * ch;
                    int avail = sourceCells.Length - srcCol;
                    if (avail <= 0) break;
                    int rowCount = copyH < avail ? copyH : avail;
                    Array.Copy(sourceCells, srcCol, dest, dstCol, rowCount);
                }
            }

            return CommitInputBuffer(rectX, rectY, cw, ch, animFrame, tick);
        }

        /// <summary>
        /// Checks whether the latest completed double-buffered result matches the requested
        /// rectangle, animation frame, and simulation tick without blocking the main thread.
        /// Increments <see cref="CacheHits"/> on match or <see cref="SyncFallbacks"/> on miss.
        /// </summary>
        public bool TryConsumeMatching(
            int rectX, int rectY, int rectW, int rectH,
            int animFrame, uint tick,
            out PreparedLiquidResult result,
            uint maxTickDrift = 0u)
        {
            return TryMatchInternal(rectX, rectY, rectW, rectH, animFrame, tick, maxTickDrift, pinForRead: false, out result);
        }

        /// <summary>
        /// Acquires and pins the matching front output buffer so the main thread can copy from it
        /// into Terraria's _drawCache while guaranteeing the background worker will not overwrite it
        /// until <see cref="EndConsume"/> is called.
        /// </summary>
        public bool TryBeginConsumeMatching(
            int rectX, int rectY, int rectW, int rectH,
            int animFrame, uint tick,
            out PreparedLiquidResult result,
            uint maxTickDrift = 0u)
        {
            return TryMatchInternal(rectX, rectY, rectW, rectH, animFrame, tick, maxTickDrift, pinForRead: true, out result);
        }

        /// <summary>
        /// Releases the front output buffer pinned by <see cref="TryBeginConsumeMatching"/>.
        /// </summary>
        public void EndConsume()
        {
            lock (_sync)
            {
                if (_pinnedOutputIdx >= 0)
                {
                    _pinnedOutputIdx = -1;
                    Monitor.PulseAll(_sync);
                }
            }
        }

        private bool TryMatchInternal(
            int rectX, int rectY, int rectW, int rectH,
            int animFrame, uint tick,
            uint maxTickDrift,
            bool pinForRead,
            out PreparedLiquidResult result)
        {
            lock (_sync)
            {
                int front = _frontOutputIdx;
                if (front >= 0 && _outputMeta[front].Valid)
                {
                    OutputMeta meta = _outputMeta[front];
                    if (meta.Key.Generation == _generation
                        && meta.Key.Matches(rectX, rectY, rectW, rectH, animFrame, tick, maxTickDrift))
                    {
                        if (pinForRead)
                        {
                            _pinnedOutputIdx = front;
                        }

                        result = new PreparedLiquidResult
                        {
                            Cells = _outputBuffers[front],
                            Key = meta.Key,
                            VisibleCount = meta.VisibleCount,
                            HasShimmer = meta.HasShimmer
                        };
                        Interlocked.Increment(ref _cacheHits);
                        return true;
                    }
                }
            }

            result = default(PreparedLiquidResult);
            Interlocked.Increment(ref _syncFallbacks);
            return false;
        }

        /// <summary>
        /// Waits until all currently submitted snapshots have been processed (primarily for tests).
        /// </summary>
        public bool WaitForIdle(int timeoutMs = 1000)
        {
            if (_isShutdown) return true;
            try
            {
                return _idleEvent.WaitOne(timeoutMs);
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        /// <summary>
        /// Invalidates all pending and ready liquid preparation state immediately without blocking.
        /// Any in-flight worker computation from a previous generation is discarded on completion.
        /// </summary>
        public void Reset(bool clearCounters = false)
        {
            lock (_sync)
            {
                _generation++;
                _hasPendingInput = false;
                _frontOutputIdx = -1;
                _pinnedOutputIdx = -1;
                _outputMeta[0] = default(OutputMeta);
                _outputMeta[1] = default(OutputMeta);
                if (!_workerBusy)
                {
                    try { _idleEvent.Set(); } catch { }
                }
                Monitor.PulseAll(_sync);
            }

            if (clearCounters)
            {
                Interlocked.Exchange(ref _snapshotsSubmitted, 0);
                Interlocked.Exchange(ref _computationsCompleted, 0);
                Interlocked.Exchange(ref _cacheHits, 0);
                Interlocked.Exchange(ref _syncFallbacks, 0);
            }
        }

        /// <summary>
        /// Signals the persistent background worker to exit and waits up to <paramref name="timeoutMs"/>.
        /// Safe to call multiple times.
        /// </summary>
        public void Shutdown(int timeoutMs = 200)
        {
            Thread threadToJoin;
            lock (_sync)
            {
                if (_isShutdown) return;
                _shutdownRequested = true;
                _generation++;
                _hasPendingInput = false;
                _frontOutputIdx = -1;
                _pinnedOutputIdx = -1;
                _outputMeta[0] = default(OutputMeta);
                _outputMeta[1] = default(OutputMeta);
                threadToJoin = _workerThread;
                Monitor.PulseAll(_sync);
            }

            try
            {
                _workSignal.Set();
            }
            catch (ObjectDisposedException)
            {
            }

            bool exited = true;
            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                int waitMs = timeoutMs < 0 ? 0 : timeoutMs;
                try
                {
                    exited = threadToJoin.Join(waitMs);
                }
                catch (ThreadStateException)
                {
                    exited = true;
                }
            }

            _isRunning = false;
            _isShutdown = true;

            if (exited)
            {
                try { _workSignal.Dispose(); } catch { }
                try { _idleEvent.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            Shutdown(200);
        }

        private void EnsureStarted()
        {
            if (_workerThread != null || _shutdownRequested || _isShutdown) return;
            lock (_sync)
            {
                if (_workerThread == null && !_shutdownRequested && !_isShutdown)
                {
                    StartWorkerThreadLocked();
                }
            }
        }

        private void StartWorkerThread()
        {
            lock (_sync)
            {
                if (_workerThread == null && !_shutdownRequested && !_isShutdown)
                {
                    StartWorkerThreadLocked();
                }
            }
        }

        private void StartWorkerThreadLocked()
        {
            _isRunning = true;
            var thread = new Thread(WorkerLoop)
            {
                Name = "TerrariaFpsStub.LiquidPrep",
                IsBackground = true
            };
            try
            {
                thread.Priority = ThreadPriority.BelowNormal;
            }
            catch
            {
            }
            _workerThread = thread;
            thread.Start();
        }

        private void WorkerLoop()
        {
            try
            {
                while (!_shutdownRequested)
                {
                    LiquidPrepKey jobKey = default(LiquidPrepKey);
                    LiquidTileCell[] inputBuf = null;
                    int outputIdx = -1;

                    lock (_sync)
                    {
                        if (_shutdownRequested) break;

                        if (_hasPendingInput)
                        {
                            // Swap pending input slot into worker-owned slot.
                            int temp = _workerReadInputIdx;
                            _workerReadInputIdx = _pendingInputIdx;
                            _pendingInputIdx = temp;

                            jobKey = _pendingKey;
                            inputBuf = _inputBuffers[_workerReadInputIdx];
                            _hasPendingInput = false;
                            _workerBusy = true;

                            // Pick the back output buffer (the one not currently published as front).
                            outputIdx = _frontOutputIdx == 0 ? 1 : 0;

                            // If main thread is actively copying from this output buffer, wait briefly until EndConsume.
                            while (outputIdx == _pinnedOutputIdx && !_shutdownRequested)
                            {
                                Monitor.Wait(_sync, 1);
                            }

                            if (_shutdownRequested)
                            {
                                _workerBusy = false;
                                break;
                            }
                        }
                        else
                        {
                            _idleEvent.Set();
                        }
                    }

                    if (inputBuf == null)
                    {
                        try
                        {
                            _workSignal.WaitOne(50);
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                        continue;
                    }

                    PreparedLiquidCell[] outputBuf = _outputBuffers[outputIdx];
                    ComputePreparedCells(
                        inputBuf,
                        jobKey.RectW,
                        jobKey.RectH,
                        outputBuf,
                        _scratch,
                        _defaultOpacities,
                        out int visibleCount,
                        out bool hasShimmer);

                    lock (_sync)
                    {
                        _workerBusy = false;
                        if (!_shutdownRequested && jobKey.Generation == _generation)
                        {
                            _outputMeta[outputIdx] = new OutputMeta
                            {
                                Key = jobKey,
                                VisibleCount = visibleCount,
                                HasShimmer = hasShimmer,
                                Valid = true
                            };
                            _frontOutputIdx = outputIdx;
                            Interlocked.Increment(ref _computationsCompleted);
                        }

                        if (!_hasPendingInput)
                        {
                            _idleEvent.Set();
                        }
                    }
                }
            }
            catch
            {
                // Keep background worker exceptions contained; main thread falls back to vanilla PrepareDraw.
            }
            finally
            {
                _isRunning = false;
                try { _idleEvent.Set(); } catch { }
            }
        }

        /// <summary>
        /// Pure-CPU multi-pass liquid visibility, surface smoothing, solid-neighbor clipping,
        /// and opacity computation matching Terraria's LiquidRenderer rules.
        /// Operates exclusively on pre-allocated caller-supplied arrays (zero allocations).
        /// </summary>
        internal static void ComputePreparedCells(
            LiquidTileCell[] input,
            int width, int height,
            PreparedLiquidCell[] output,
            LiquidWorkCell[] scratch,
            float[] defaultOpacities,
            out int visibleCount,
            out bool hasShimmer)
        {
            visibleCount = 0;
            hasShimmer = false;

            if (input == null || output == null || scratch == null || width <= 0 || height <= 0)
            {
                return;
            }

            int total = width * height;
            if (total > input.Length || total > output.Length || total > scratch.Length)
            {
                return;
            }

            // Pass 1: Decode compact 4-byte tile snapshots into per-cell working state.
            for (int idx = 0; idx < total; idx++)
            {
                LiquidTileCell cell = input[idx];
                bool isActive = (cell.Flags & LiquidTileCell.FlagActive) != 0;
                bool isSolidFlag = (cell.Flags & LiquidTileCell.FlagSolid) != 0;
                bool isHalfBrick = isActive && (cell.Flags & LiquidTileCell.FlagHalfBrick) != 0;
                bool hasSlope = isActive && (cell.Flags & LiquidTileCell.FlagSlope) != 0;
                bool isFullSolid = isActive && isSolidFlag && !isHalfBrick && !hasSlope;
                bool hasWall = (cell.Flags & LiquidTileCell.FlagHasWall) != 0;

                // Full opaque solid blocks completely occlude liquid inside them.
                bool hasLiquid = cell.Liquid > 0 && !isFullSolid;
                byte type = cell.LiquidType <= LiquidTileCell.LiquidShimmer
                    ? cell.LiquidType
                    : LiquidTileCell.LiquidWater;
                float level = hasLiquid ? (cell.Liquid * (1f / 255f)) : 0f;

                LiquidWorkCell work;
                work.LiquidLevel = level;
                work.Type = type;
                work.HasLiquid = hasLiquid;
                work.IsFullSolid = isFullSolid;
                work.IsHalfBrick = isHalfBrick;
                work.HasWall = hasWall;
                work.IsSurface = false;
                work.LeftWall = 0f;
                work.RightWall = 1f;
                work.BottomWall = isHalfBrick ? 0.5f : 1f;
                work.TopWall = hasLiquid ? (1f - level) : 1f;
                scratch[idx] = work;
            }

            // Pass 2: Half-brick clipping and surface vs submerged classification.
            for (int lx = 0; lx < width; lx++)
            {
                int colBase = lx * height;
                for (int ly = 0; ly < height; ly++)
                {
                    int idx = colBase + ly;
                    LiquidWorkCell w = scratch[idx];

                    bool hasUp = ly > 0;
                    LiquidWorkCell up = hasUp ? scratch[idx - 1] : default(LiquidWorkCell);

                    if (w.IsHalfBrick)
                    {
                        bool upHasNativeLiquid = hasUp && input[idx - 1].Liquid > 0 && !up.IsFullSolid && !up.IsHalfBrick;
                        if (w.HasLiquid)
                        {
                            w.BottomWall = 0.5f;
                            if (upHasNativeLiquid)
                            {
                                w.TopWall = 0f;
                                w.IsSurface = false;
                            }
                            else
                            {
                                float halfLevel = w.LiquidLevel < MinLiquidSize ? MinLiquidSize : w.LiquidLevel;
                                w.TopWall = 0.5f * (1f - halfLevel);
                                w.IsSurface = !(hasUp && up.IsFullSolid);
                            }
                        }
                        else if (upHasNativeLiquid)
                        {
                            // Liquid from above fills the open top half above a half-brick.
                            w.HasLiquid = true;
                            w.Type = up.Type;
                            w.LiquidLevel = 0.5f;
                            w.TopWall = 0f;
                            w.BottomWall = 0.5f;
                            w.IsSurface = false;
                        }
                    }
                    else if (w.HasLiquid)
                    {
                        if (hasUp && up.HasLiquid)
                        {
                            w.IsSurface = false;
                            w.TopWall = 0f;
                        }
                        else if (hasUp && up.IsFullSolid)
                        {
                            // Solid ceiling suppresses free surface waves and clips top edge.
                            w.IsSurface = false;
                            w.TopWall = w.LiquidLevel >= 0.99f ? 0f : (1f - w.LiquidLevel);
                        }
                        else
                        {
                            w.IsSurface = true;
                            float visLevel = w.LiquidLevel < MinLiquidSize ? MinLiquidSize : w.LiquidLevel;
                            w.TopWall = 1f - visLevel;
                        }
                    }

                    scratch[idx] = w;
                }
            }

            // Pass 3: Neighbor surface smoothing, visible side masks, and opacity assignment.
            for (int lx = 0; lx < width; lx++)
            {
                int colBase = lx * height;
                bool hasLeft = lx > 0;
                bool hasRight = lx + 1 < width;

                for (int ly = 0; ly < height; ly++)
                {
                    int idx = colBase + ly;
                    LiquidWorkCell w = scratch[idx];

                    if (!w.HasLiquid)
                    {
                        output[idx] = default(PreparedLiquidCell);
                        continue;
                    }

                    bool hasUp = ly > 0;
                    bool hasDown = ly + 1 < height;

                    LiquidWorkCell left = hasLeft ? scratch[idx - height] : default(LiquidWorkCell);
                    LiquidWorkCell right = hasRight ? scratch[idx + height] : default(LiquidWorkCell);
                    LiquidWorkCell up = hasUp ? scratch[idx - 1] : default(LiquidWorkCell);
                    LiquidWorkCell down = hasDown ? scratch[idx + 1] : default(LiquidWorkCell);

                    float visibleTop = w.TopWall;
                    float visibleBottom = w.BottomWall;
                    float visibleLeft = w.LeftWall;
                    float visibleRight = w.RightWall;

                    if (w.IsSurface && !w.IsHalfBrick)
                    {
                        bool leftSame = hasLeft && left.HasLiquid && left.Type == w.Type;
                        bool rightSame = hasRight && right.HasLiquid && right.Type == w.Type;

                        if (leftSame && rightSame)
                        {
                            visibleTop = w.TopWall * 0.5f + left.TopWall * 0.25f + right.TopWall * 0.25f;
                        }
                        else if (leftSame)
                        {
                            visibleTop = w.TopWall * 0.75f + left.TopWall * 0.25f;
                        }
                        else if (rightSame)
                        {
                            visibleTop = w.TopWall * 0.75f + right.TopWall * 0.25f;
                        }

                        if (visibleTop < 0f) visibleTop = 0f;
                        float maxTop = visibleBottom - 0.0625f;
                        if (visibleTop > maxTop) visibleTop = maxTop;
                    }

                    byte sides = 0;
                    if (!(hasUp && (up.HasLiquid || up.IsFullSolid)))
                    {
                        sides |= PreparedLiquidCell.SideTop;
                    }
                    if (!w.IsHalfBrick && !(hasDown && (down.HasLiquid || down.IsFullSolid)))
                    {
                        sides |= PreparedLiquidCell.SideBottom;
                    }
                    if (!(hasLeft && (left.HasLiquid || left.IsFullSolid)))
                    {
                        sides |= PreparedLiquidCell.SideLeft;
                    }
                    if (!(hasRight && (right.HasLiquid || right.IsFullSolid)))
                    {
                        sides |= PreparedLiquidCell.SideRight;
                    }

                    float opacity = GetDefaultOpacity(w.Type, defaultOpacities);

                    PreparedLiquidCell dst;
                    dst.Opacity = opacity;
                    dst.Type = w.Type;
                    dst.VisibleSidesMask = sides;
                    dst.IsVisible = true;
                    dst.HasWall = w.HasWall;
                    dst.IsSurfaceLiquid = w.IsSurface;
                    dst.VisibleLeftWall = visibleLeft;
                    dst.VisibleRightWall = visibleRight;
                    dst.VisibleTopWall = visibleTop;
                    dst.VisibleBottomWall = visibleBottom;
                    output[idx] = dst;

                    visibleCount++;
                    if (w.Type == LiquidTileCell.LiquidShimmer)
                    {
                        hasShimmer = true;
                    }
                }
            }
        }

        private static float[] NormalizeOpacities(float[] source)
        {
            var result = new float[4]
            {
                DefaultWaterOpacity,
                DefaultLavaOpacity,
                DefaultHoneyOpacity,
                DefaultShimmerOpacity
            };

            if (source != null)
            {
                int count = source.Length < result.Length ? source.Length : result.Length;
                for (int i = 0; i < count; i++)
                {
                    if (source[i] > 0f && source[i] <= 1f)
                    {
                        result[i] = source[i];
                    }
                }
            }

            return result;
        }
    }
}
