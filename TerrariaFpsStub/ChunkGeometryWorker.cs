using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compact 8-byte flat tile snapshot (2 KB per 16x16 chunk) copied on the main thread
    /// so background geometry workers never dereference Terraria.Tile heap objects.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct FlatTileCell
    {
        public const int SizeInBytes = 8;

        public const byte FlagActive = 0x01;
        public const byte FlagSolid = 0x02;
        public const byte FlagHalfBrick = 0x04;
        public const byte FlagInvisible = 0x08;
        public const byte FlagFullbright = 0x10;
        public const int SlopeShift = 5;
        public const byte SlopeMask = 0xE0;

        public ushort Type;
        public short FrameX;
        public short FrameY;
        public byte Paint;
        public byte Flags;

        public FlatTileCell(ushort type, short frameX, short frameY, byte paint, byte flags)
        {
            Type = type;
            FrameX = frameX;
            FrameY = frameY;
            Paint = paint;
            Flags = flags;
        }

        public bool IsActive => (Flags & FlagActive) != 0;
        public bool IsSolid => (Flags & FlagSolid) != 0;
        public bool IsHalfBrick => (Flags & FlagHalfBrick) != 0;
        public bool IsInvisible => (Flags & FlagInvisible) != 0;
        public bool IsFullbright => (Flags & FlagFullbright) != 0;
        public byte Slope => (byte)((Flags & SlopeMask) >> SlopeShift);
        public bool IsSloped => (Flags & SlopeMask) != 0;

        public static byte PackFlags(
            bool active,
            bool solid,
            bool halfBrick,
            byte slope,
            bool invisible,
            bool fullbright)
        {
            int f = 0;
            if (active) f |= FlagActive;
            if (solid) f |= FlagSolid;
            if (halfBrick) f |= FlagHalfBrick;
            if (invisible) f |= FlagInvisible;
            if (fullbright) f |= FlagFullbright;
            f |= (slope & 0x07) << SlopeShift;
            return (byte)f;
        }
    }

    /// <summary>
    /// Pure CPU vertex emitted by background chunk builders for main-thread GPU upload.
    /// Four vertices per tile quad (top-left, top-right, bottom-right, bottom-left).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ChunkQuadVertex
    {
        public float X;
        public float Y;
        public float U;
        public float V;
        public uint Color;

        public ChunkQuadVertex(float x, float y, float u, float v, uint color)
        {
            X = x;
            Y = y;
            U = u;
            V = v;
            Color = color;
        }
    }

    /// <summary>
    /// Contiguous range of quads sharing the same (TileType, Paint) material key,
    /// allowing a single D3D9 DrawIndexedPrimitive call per material run.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ChunkTextureRun
    {
        public int TextureKey;
        public int StartQuad;
        public int QuadCount;

        public ChunkTextureRun(int textureKey, int startQuad, int quadCount)
        {
            TextureKey = textureKey;
            StartQuad = startQuad;
            QuadCount = quadCount;
        }

        public ushort TileType => (ushort)((TextureKey >> 8) & 0xFFFF);
        public byte Paint => (byte)(TextureKey & 0xFF);

        public static int MakeTextureKey(ushort tileType, byte paint)
        {
            return ((int)tileType << 8) | paint;
        }
    }

    /// <summary>
    /// Pooled snapshot job handed from the main thread to a chunk geometry worker.
    /// </summary>
    internal sealed class ChunkSnapshotJob
    {
        public int ChunkX;
        public int ChunkY;
        public int Version;
        public int Epoch;
        public readonly FlatTileCell[] Cells = new FlatTileCell[ChunkGeometryWorker.TilesPerChunk];
    }

    /// <summary>
    /// Pooled completed chunk geometry ready for budgeted main-thread GPU upload.
    /// Valid only during the DrainCompleted callback; recycled immediately afterwards.
    /// </summary>
    internal sealed class CompletedChunkMesh
    {
        public int ChunkX { get; internal set; }
        public int ChunkY { get; internal set; }
        public int Version { get; internal set; }
        public int Epoch { get; internal set; }
        public ChunkQuadVertex[] Vertices { get; }
        public int VertexCount { get; internal set; }
        public int QuadCount { get; internal set; }
        public ChunkTextureRun[] Runs { get; }
        public int RunCount { get; internal set; }

        public CompletedChunkMesh()
        {
            Vertices = new ChunkQuadVertex[ChunkGeometryWorker.MaxVerticesPerChunk];
            Runs = new ChunkTextureRun[ChunkGeometryWorker.MaxRunsPerChunk];
        }

        internal void Reset()
        {
            ChunkX = 0;
            ChunkY = 0;
            Version = 0;
            Epoch = 0;
            VertexCount = 0;
            QuadCount = 0;
            RunCount = 0;
        }
    }

    /// <summary>
    /// Fixed-capacity, zero-allocation LRU dirty chunk tracker with per-chunk monotonic
    /// version counters and global invalidation epoch so stale off-thread builds are
    /// automatically discarded.
    /// </summary>
    internal sealed class DirtyChunkTracker
    {
        private struct ChunkSlot
        {
            public long Key;
            public int ChunkX;
            public int ChunkY;
            public int Version;
            public int BuiltVersion;
            public bool Occupied;
            public bool Dirty;
            public int HashNext;
            public int LruPrev;
            public int LruNext;
            public int DirtyPrev;
            public int DirtyNext;
        }

        private readonly object _sync = new object();
        private readonly ChunkSlot[] _slots;
        private readonly int[] _buckets;
        private readonly int _bucketMask;
        private readonly int[] _freeStack;
        private int _freeTop;

        private int _lruHead = -1; // Most recently used
        private int _lruTail = -1; // Least recently used (eviction candidate)
        private int _dirtyHead = -1;
        private int _dirtyTail = -1;

        private int _residentCount;
        private int _dirtyCount;
        private int _nextVersion = 1;
        private int _epoch = 1;
        private long _evictions;

        public int MaxResidentChunks { get; }

        public int ResidentCount
        {
            get { lock (_sync) { return _residentCount; } }
        }

        public int DirtyCount
        {
            get { lock (_sync) { return _dirtyCount; } }
        }

        public int Epoch
        {
            get { lock (_sync) { return _epoch; } }
        }

        public long Evictions
        {
            get { lock (_sync) { return _evictions; } }
        }

        public DirtyChunkTracker(int maxResidentChunks = ChunkGeometryWorker.DefaultMaxResidentChunks)
        {
            int cap = maxResidentChunks;
            if (cap < 1) cap = 1;
            else if (cap > ChunkGeometryWorker.MaxAllowedResidentChunks) cap = ChunkGeometryWorker.MaxAllowedResidentChunks;

            MaxResidentChunks = cap;
            _slots = new ChunkSlot[cap];

            int bucketCount = 1;
            int minBuckets = cap * 2;
            while (bucketCount < minBuckets)
                bucketCount <<= 1;

            _buckets = new int[bucketCount];
            _bucketMask = bucketCount - 1;
            _freeStack = new int[cap];

            ResetInternal(incrementEpoch: false);
        }

        public int MarkDirty(int chunkX, int chunkY)
        {
            lock (_sync)
            {
                return MarkDirtyLocked(chunkX, chunkY);
            }
        }

        /// <summary>
        /// Marks the chunk containing (tileX, tileY) dirty, and optionally marks immediate
        /// border neighbor chunks (including diagonal corner neighbors) for tile framing.
        /// Zero heap allocations.
        /// </summary>
        public void MarkTileDirty(int tileX, int tileY, bool includeBorderNeighbors = true)
        {
            if (tileX < 0 || tileY < 0)
                return;

            int cx = tileX >> ChunkGeometryWorker.ChunkShift;
            int cy = tileY >> ChunkGeometryWorker.ChunkShift;

            lock (_sync)
            {
                MarkDirtyLocked(cx, cy);
                if (!includeBorderNeighbors)
                    return;

                int lx = tileX & (ChunkGeometryWorker.ChunkSize - 1);
                int ly = tileY & (ChunkGeometryWorker.ChunkSize - 1);

                bool left = lx == 0 && cx > 0;
                bool right = lx == ChunkGeometryWorker.ChunkSize - 1;
                bool top = ly == 0 && cy > 0;
                bool bottom = ly == ChunkGeometryWorker.ChunkSize - 1;

                if (left) MarkDirtyLocked(cx - 1, cy);
                if (right) MarkDirtyLocked(cx + 1, cy);
                if (top) MarkDirtyLocked(cx, cy - 1);
                if (bottom) MarkDirtyLocked(cx, cy + 1);

                if (left && top) MarkDirtyLocked(cx - 1, cy - 1);
                if (right && top) MarkDirtyLocked(cx + 1, cy - 1);
                if (left && bottom) MarkDirtyLocked(cx - 1, cy + 1);
                if (right && bottom) MarkDirtyLocked(cx + 1, cy + 1);
            }
        }

        /// <summary>
        /// Dequeues the oldest dirty chunk for main-thread snapshot submission.
        /// </summary>
        public bool TryDequeueDirty(out int chunkX, out int chunkY, out int version, out int epoch)
        {
            lock (_sync)
            {
                int idx = _dirtyHead;
                if (idx < 0)
                {
                    chunkX = 0;
                    chunkY = 0;
                    version = 0;
                    epoch = _epoch;
                    return false;
                }

                RemoveFromDirtyListLocked(idx);
                _slots[idx].Dirty = false;
                MoveToLruHeadLocked(idx);

                chunkX = _slots[idx].ChunkX;
                chunkY = _slots[idx].ChunkY;
                version = _slots[idx].Version;
                epoch = _epoch;
                return true;
            }
        }

        /// <summary>
        /// Ensures (chunkX, chunkY) has a resident slot and returns the version/epoch to
        /// stamp on a submitted snapshot. If already dirty, consumes the dirty flag and
        /// keeps its version; otherwise advances the version so any prior in-flight build
        /// for the same chunk is superseded.
        /// </summary>
        public void PrepareSubmission(int chunkX, int chunkY, out int version, out int epoch)
        {
            lock (_sync)
            {
                long key = ChunkGeometryWorker.PackChunkKey(chunkX, chunkY);
                int idx = FindSlotLocked(key);
                if (idx < 0)
                {
                    idx = AllocateOrEvictSlotLocked(key, chunkX, chunkY);
                    _slots[idx].Version = NextVersionLocked();
                    _slots[idx].Dirty = false;
                }
                else
                {
                    MoveToLruHeadLocked(idx);
                    if (_slots[idx].Dirty)
                    {
                        RemoveFromDirtyListLocked(idx);
                        _slots[idx].Dirty = false;
                    }
                    else
                    {
                        _slots[idx].Version = NextVersionLocked();
                    }
                }

                version = _slots[idx].Version;
                epoch = _epoch;
            }
        }

        /// <summary>
        /// Re-marks a chunk dirty if its current version/epoch still matches (used on queue backpressure).
        /// </summary>
        public void RequeueIfCurrent(int chunkX, int chunkY, int version, int epoch)
        {
            lock (_sync)
            {
                if (epoch != _epoch)
                    return;

                int idx = FindSlotLocked(ChunkGeometryWorker.PackChunkKey(chunkX, chunkY));
                if (idx < 0 || _slots[idx].Version != version)
                    return;

                if (!_slots[idx].Dirty)
                {
                    _slots[idx].Dirty = true;
                    AddToDirtyTailLocked(idx);
                }
            }
        }

        public bool Contains(int chunkX, int chunkY)
        {
            lock (_sync)
            {
                return FindSlotLocked(ChunkGeometryWorker.PackChunkKey(chunkX, chunkY)) >= 0;
            }
        }

        public bool TryGetVersion(int chunkX, int chunkY, out int version, out int epoch)
        {
            lock (_sync)
            {
                epoch = _epoch;
                int idx = FindSlotLocked(ChunkGeometryWorker.PackChunkKey(chunkX, chunkY));
                if (idx < 0)
                {
                    version = 0;
                    return false;
                }

                version = _slots[idx].Version;
                return true;
            }
        }

        public bool IsCurrent(int chunkX, int chunkY, int version, int epoch)
        {
            lock (_sync)
            {
                if (epoch != _epoch)
                    return false;

                int idx = FindSlotLocked(ChunkGeometryWorker.PackChunkKey(chunkX, chunkY));
                return idx >= 0 && _slots[idx].Version == version;
            }
        }

        public bool TryCommitBuilt(int chunkX, int chunkY, int version, int epoch)
        {
            lock (_sync)
            {
                if (epoch != _epoch)
                    return false;

                int idx = FindSlotLocked(ChunkGeometryWorker.PackChunkKey(chunkX, chunkY));
                if (idx < 0 || _slots[idx].Version != version)
                    return false;

                _slots[idx].BuiltVersion = version;
                MoveToLruHeadLocked(idx);
                return true;
            }
        }

        public void InvalidateAll()
        {
            lock (_sync)
            {
                ResetInternal(incrementEpoch: true);
            }
        }

        public void ResetEvictionCounter()
        {
            lock (_sync)
            {
                _evictions = 0;
            }
        }

        private int MarkDirtyLocked(int chunkX, int chunkY)
        {
            long key = ChunkGeometryWorker.PackChunkKey(chunkX, chunkY);
            int idx = FindSlotLocked(key);
            if (idx < 0)
            {
                idx = AllocateOrEvictSlotLocked(key, chunkX, chunkY);
            }
            else
            {
                MoveToLruHeadLocked(idx);
            }

            int ver = NextVersionLocked();
            _slots[idx].Version = ver;
            if (!_slots[idx].Dirty)
            {
                _slots[idx].Dirty = true;
                AddToDirtyTailLocked(idx);
            }
            return ver;
        }

        private int NextVersionLocked()
        {
            int v = _nextVersion++;
            if (_nextVersion <= 0)
            {
                // Wraparound guard: bump epoch so all prior versions become stale
                _nextVersion = 1;
                _epoch++;
            }
            return v;
        }

        private int BucketIndex(long key)
        {
            ulong x = (ulong)key;
            x ^= x >> 33;
            x *= 0xff51afd7ed558ccdUL;
            x ^= x >> 33;
            return (int)(x & (ulong)_bucketMask);
        }

        private int FindSlotLocked(long key)
        {
            int idx = _buckets[BucketIndex(key)];
            while (idx >= 0)
            {
                if (_slots[idx].Key == key)
                    return idx;
                idx = _slots[idx].HashNext;
            }
            return -1;
        }

        private int AllocateOrEvictSlotLocked(long key, int chunkX, int chunkY)
        {
            int idx;
            if (_freeTop > 0)
            {
                idx = _freeStack[--_freeTop];
                _residentCount++;
            }
            else
            {
                // Evict least-recently-used chunk at _lruTail
                idx = _lruTail;
                if (_slots[idx].Dirty)
                {
                    RemoveFromDirtyListLocked(idx);
                    _slots[idx].Dirty = false;
                }
                RemoveFromHashLocked(idx);
                RemoveFromLruLocked(idx);
                _evictions++;
            }

            _slots[idx].Key = key;
            _slots[idx].ChunkX = chunkX;
            _slots[idx].ChunkY = chunkY;
            _slots[idx].Version = 0;
            _slots[idx].BuiltVersion = 0;
            _slots[idx].Occupied = true;
            _slots[idx].Dirty = false;
            _slots[idx].DirtyPrev = -1;
            _slots[idx].DirtyNext = -1;
            _slots[idx].LruPrev = -1;
            _slots[idx].LruNext = -1;

            int bucket = BucketIndex(key);
            _slots[idx].HashNext = _buckets[bucket];
            _buckets[bucket] = idx;

            AddToLruHeadLocked(idx);
            return idx;
        }

        private void RemoveFromHashLocked(int idx)
        {
            int bucket = BucketIndex(_slots[idx].Key);
            int cur = _buckets[bucket];
            int prev = -1;
            while (cur >= 0)
            {
                if (cur == idx)
                {
                    if (prev < 0) _buckets[bucket] = _slots[cur].HashNext;
                    else _slots[prev].HashNext = _slots[cur].HashNext;
                    _slots[cur].HashNext = -1;
                    return;
                }
                prev = cur;
                cur = _slots[cur].HashNext;
            }
        }

        private void AddToLruHeadLocked(int idx)
        {
            _slots[idx].LruPrev = -1;
            _slots[idx].LruNext = _lruHead;
            if (_lruHead >= 0) _slots[_lruHead].LruPrev = idx;
            else _lruTail = idx;
            _lruHead = idx;
        }

        private void RemoveFromLruLocked(int idx)
        {
            int prev = _slots[idx].LruPrev;
            int next = _slots[idx].LruNext;
            if (prev >= 0) _slots[prev].LruNext = next;
            else _lruHead = next;

            if (next >= 0) _slots[next].LruPrev = prev;
            else _lruTail = prev;

            _slots[idx].LruPrev = -1;
            _slots[idx].LruNext = -1;
        }

        private void MoveToLruHeadLocked(int idx)
        {
            if (idx == _lruHead)
                return;
            RemoveFromLruLocked(idx);
            AddToLruHeadLocked(idx);
        }

        private void AddToDirtyTailLocked(int idx)
        {
            _slots[idx].DirtyPrev = _dirtyTail;
            _slots[idx].DirtyNext = -1;
            if (_dirtyTail >= 0) _slots[_dirtyTail].DirtyNext = idx;
            else _dirtyHead = idx;
            _dirtyTail = idx;
            _dirtyCount++;
        }

        private void RemoveFromDirtyListLocked(int idx)
        {
            int prev = _slots[idx].DirtyPrev;
            int next = _slots[idx].DirtyNext;
            if (prev >= 0) _slots[prev].DirtyNext = next;
            else _dirtyHead = next;

            if (next >= 0) _slots[next].DirtyPrev = prev;
            else _dirtyTail = prev;

            _slots[idx].DirtyPrev = -1;
            _slots[idx].DirtyNext = -1;
            _dirtyCount--;
        }

        private void ResetInternal(bool incrementEpoch)
        {
            if (incrementEpoch)
                _epoch++;

            for (int i = 0; i < _buckets.Length; i++)
                _buckets[i] = -1;

            int cap = _slots.Length;
            for (int i = 0; i < cap; i++)
            {
                _slots[i] = default(ChunkSlot);
                _slots[i].HashNext = -1;
                _slots[i].LruPrev = -1;
                _slots[i].LruNext = -1;
                _slots[i].DirtyPrev = -1;
                _slots[i].DirtyNext = -1;
                _freeStack[i] = cap - 1 - i;
            }

            _freeTop = cap;
            _lruHead = -1;
            _lruTail = -1;
            _dirtyHead = -1;
            _dirtyTail = -1;
            _residentCount = 0;
            _dirtyCount = 0;
        }
    }

    /// <summary>
    /// Off-thread dirty-chunk vertex and geometry builder for TerrariaFpsStub.
    ///
    /// - Fixed 16x16 tile chunks with compact 8-byte FlatTileCell snapshots (2 KB/chunk).
    /// - Persistent background worker pool (1-2 threads) sorting emitted tile quads by
    ///   (TileType, Paint) into contiguous ChunkTextureRun spans with zero per-frame allocations.
    /// - Bounded LRU resident tracking and bounded pre-allocated staging pools for x86 memory safety.
    /// - Main-thread budgeted DrainCompleted(maxChunksPerFrame, onUpload) so GPU uploads stay
    ///   strictly on the render thread and never spike frame times.
    /// </summary>
    internal sealed class ChunkGeometryWorker : IDisposable
    {
        public const int ChunkShift = 4;
        public const int ChunkSize = 16;
        public const int TilesPerChunk = ChunkSize * ChunkSize;
        public const int TilePixelSize = 16;
        public const int MaxVerticesPerChunk = TilesPerChunk * 4;
        public const int MaxRunsPerChunk = TilesPerChunk;
        public const int DefaultMaxResidentChunks = 256;
        public const int MaxAllowedResidentChunks = 1024;
        public const int DefaultQueueCapacity = 64;
        public const int MinWorkers = 1;
        public const int MaxWorkers = 2;
        public const uint AlbedoWhiteColor = 0xFFFFFFFFu;

        public delegate bool ChunkSnapshotFiller(int chunkX, int chunkY, FlatTileCell[] destination);

        /// <summary>
        /// Fixed-size spin-guarded FIFO ring buffer with zero runtime allocations.
        /// </summary>
        private sealed class SpinRingQueue<T> where T : class
        {
            private readonly T[] _items;
            private SpinLock _spinLock = new SpinLock(false);
            private int _head;
            private int _tail;
            private int _count;

            public int Capacity => _items.Length;
            public int Count => Volatile.Read(ref _count);

            public SpinRingQueue(int capacity)
            {
                _items = new T[capacity];
            }

            public bool TryEnqueue(T item)
            {
                bool lockTaken = false;
                try
                {
                    _spinLock.Enter(ref lockTaken);
                    if (_count == _items.Length)
                        return false;

                    _items[_tail] = item;
                    int nextTail = _tail + 1;
                    _tail = nextTail == _items.Length ? 0 : nextTail;
                    Volatile.Write(ref _count, _count + 1);
                    return true;
                }
                finally
                {
                    if (lockTaken) _spinLock.Exit(false);
                }
            }

            public bool TryDequeue(out T item)
            {
                bool lockTaken = false;
                try
                {
                    _spinLock.Enter(ref lockTaken);
                    if (_count == 0)
                    {
                        item = null;
                        return false;
                    }

                    item = _items[_head];
                    _items[_head] = null;
                    int nextHead = _head + 1;
                    _head = nextHead == _items.Length ? 0 : nextHead;
                    Volatile.Write(ref _count, _count - 1);
                    return true;
                }
                finally
                {
                    if (lockTaken) _spinLock.Exit(false);
                }
            }
        }

        /// <summary>
        /// Per-worker pre-allocated scratch arrays for allocation-free stable sorting.
        /// </summary>
        internal sealed class WorkerScratch
        {
            public readonly int[] Indices = new int[TilesPerChunk];
            public readonly int[] Keys = new int[TilesPerChunk];
            public readonly int[] TempIndices = new int[TilesPerChunk];
            public readonly int[] TempKeys = new int[TilesPerChunk];
        }

        private readonly DirtyChunkTracker _tracker;
        private readonly SpinRingQueue<ChunkSnapshotJob> _freeSnapshots;
        private readonly SpinRingQueue<ChunkSnapshotJob> _pendingQueue;
        private readonly SpinRingQueue<CompletedChunkMesh> _freeMeshes;
        private readonly SpinRingQueue<CompletedChunkMesh> _completedQueue;
        private readonly Thread[] _workers;
        private readonly ManualResetEventSlim _workSignal = new ManualResetEventSlim(false);

        private int _shutdownFlag;
        private int _unfinishedJobs;

        private long _chunksSubmitted;
        private long _chunksBuilt;
        private long _chunksDiscardedStale;
        private long _chunksUploaded;
        private long _totalQuadsBuilt;
        private long _totalDrawRuns;

        // Optional internal hook invoked on a worker thread right before building a chunk (for deterministic tests).
        internal Action<int, int, int> BeforeBuildHook { get; set; }

        public DirtyChunkTracker DirtyTracker => _tracker;
        public int WorkerCount => _workers.Length;
        public int MaxResidentChunks => _tracker.MaxResidentChunks;
        public int QueueCapacity => _pendingQueue.Capacity;
        public int PendingCount => _pendingQueue.Count;
        public int CompletedCount => _completedQueue.Count;
        public int UnfinishedCount => Volatile.Read(ref _unfinishedJobs);
        public bool IsShutdown => Volatile.Read(ref _shutdownFlag) != 0;

        public long ChunksSubmitted => Volatile.Read(ref _chunksSubmitted);
        public long ChunksBuilt => Volatile.Read(ref _chunksBuilt);
        public long ChunksDiscardedStale => Volatile.Read(ref _chunksDiscardedStale);
        public long ChunksUploaded => Volatile.Read(ref _chunksUploaded);
        public long TotalQuadsBuilt => Volatile.Read(ref _totalQuadsBuilt);
        public long TotalDrawRuns => Volatile.Read(ref _totalDrawRuns);

        public ChunkGeometryWorker(
            int workerCount = 1,
            int maxResidentChunks = DefaultMaxResidentChunks,
            int queueCapacity = DefaultQueueCapacity)
        {
            int clampedWorkers = workerCount;
            if (clampedWorkers < MinWorkers) clampedWorkers = MinWorkers;
            else if (clampedWorkers > MaxWorkers) clampedWorkers = MaxWorkers;

            int clampedQueue = queueCapacity;
            if (clampedQueue < 4) clampedQueue = 4;
            else if (clampedQueue > 256) clampedQueue = 256;

            _tracker = new DirtyChunkTracker(maxResidentChunks);

            int snapshotPoolSize = clampedQueue + clampedWorkers + 2;
            int meshPoolSize = clampedQueue + clampedWorkers + 2;

            _freeSnapshots = new SpinRingQueue<ChunkSnapshotJob>(snapshotPoolSize);
            _pendingQueue = new SpinRingQueue<ChunkSnapshotJob>(clampedQueue);
            _freeMeshes = new SpinRingQueue<CompletedChunkMesh>(meshPoolSize);
            _completedQueue = new SpinRingQueue<CompletedChunkMesh>(clampedQueue);

            for (int i = 0; i < snapshotPoolSize; i++)
                _freeSnapshots.TryEnqueue(new ChunkSnapshotJob());

            for (int i = 0; i < meshPoolSize; i++)
                _freeMeshes.TryEnqueue(new CompletedChunkMesh());

            _workers = new Thread[clampedWorkers];
            for (int i = 0; i < clampedWorkers; i++)
            {
                var thread = new Thread(WorkerLoop)
                {
                    Name = "TerrariaFpsStub.ChunkGeom-" + i,
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
                _workers[i] = thread;
                thread.Start();
            }
        }

        public static int TileToChunk(int tileCoord)
        {
            return tileCoord >> ChunkShift;
        }

        public static long PackChunkKey(int chunkX, int chunkY)
        {
            return ((long)chunkX << 32) | (uint)chunkY;
        }

        public static void UnpackChunkKey(long key, out int chunkX, out int chunkY)
        {
            chunkX = (int)(key >> 32);
            chunkY = (int)key;
        }

        public int MarkChunkDirty(int chunkX, int chunkY)
        {
            return _tracker.MarkDirty(chunkX, chunkY);
        }

        public void MarkTileDirty(int tileX, int tileY, bool includeBorderNeighbors = true)
        {
            _tracker.MarkTileDirty(tileX, tileY, includeBorderNeighbors);
        }

        /// <summary>
        /// Submits up to maxToSubmit dirty chunks from DirtyTracker by filling pooled
        /// 16x16 FlatTileCell snapshots on the main thread. Zero steady-state allocations.
        /// </summary>
        public int SubmitDirtyChunks(int maxToSubmit, ChunkSnapshotFiller filler)
        {
            if (IsShutdown || filler == null || maxToSubmit <= 0)
                return 0;

            int submitted = 0;
            while (submitted < maxToSubmit)
            {
                ChunkSnapshotJob job;
                if (!_freeSnapshots.TryDequeue(out job))
                    break;

                int cx, cy, ver, epoch;
                if (!_tracker.TryDequeueDirty(out cx, out cy, out ver, out epoch))
                {
                    _freeSnapshots.TryEnqueue(job);
                    break;
                }

                bool ok;
                try
                {
                    ok = filler(cx, cy, job.Cells);
                }
                catch
                {
                    ok = false;
                }

                if (!ok)
                {
                    _freeSnapshots.TryEnqueue(job);
                    continue;
                }

                job.ChunkX = cx;
                job.ChunkY = cy;
                job.Version = ver;
                job.Epoch = epoch;

                Interlocked.Increment(ref _unfinishedJobs);
                if (!_pendingQueue.TryEnqueue(job))
                {
                    Interlocked.Decrement(ref _unfinishedJobs);
                    _freeSnapshots.TryEnqueue(job);
                    _tracker.RequeueIfCurrent(cx, cy, ver, epoch);
                    break;
                }

                Interlocked.Increment(ref _chunksSubmitted);
                submitted++;
            }

            if (submitted > 0)
                _workSignal.Set();

            return submitted;
        }

        /// <summary>
        /// Copies an existing 256-tile FlatTileCell snapshot into a pooled job and submits
        /// it to the background workers. Zero heap allocations.
        /// </summary>
        public bool TrySubmitSnapshot(int chunkX, int chunkY, FlatTileCell[] sourceCells)
        {
            if (IsShutdown || sourceCells == null || sourceCells.Length < TilesPerChunk)
                return false;

            ChunkSnapshotJob job;
            if (!_freeSnapshots.TryDequeue(out job))
                return false;

            int ver, epoch;
            _tracker.PrepareSubmission(chunkX, chunkY, out ver, out epoch);

            Array.Copy(sourceCells, 0, job.Cells, 0, TilesPerChunk);
            job.ChunkX = chunkX;
            job.ChunkY = chunkY;
            job.Version = ver;
            job.Epoch = epoch;

            Interlocked.Increment(ref _unfinishedJobs);
            if (!_pendingQueue.TryEnqueue(job))
            {
                Interlocked.Decrement(ref _unfinishedJobs);
                _freeSnapshots.TryEnqueue(job);
                _tracker.RequeueIfCurrent(chunkX, chunkY, ver, epoch);
                return false;
            }

            Interlocked.Increment(ref _chunksSubmitted);
            _workSignal.Set();
            return true;
        }

        /// <summary>
        /// Main-thread budgeted drain: invokes onUpload for at most maxChunksPerFrame valid
        /// completed meshes, automatically discarding stale results (without spending upload
        /// budget) and returning every mesh buffer to the pool immediately after upload.
        /// </summary>
        public int DrainCompleted(int maxChunksPerFrame, Action<CompletedChunkMesh> onUpload)
        {
            if (IsShutdown || maxChunksPerFrame <= 0)
                return 0;

            int uploaded = 0;
            while (uploaded < maxChunksPerFrame)
            {
                CompletedChunkMesh mesh;
                if (!_completedQueue.TryDequeue(out mesh))
                    break;

                try
                {
                    if (!_tracker.TryCommitBuilt(mesh.ChunkX, mesh.ChunkY, mesh.Version, mesh.Epoch))
                    {
                        Interlocked.Increment(ref _chunksDiscardedStale);
                        continue;
                    }

                    if (onUpload != null)
                        onUpload(mesh);

                    Interlocked.Increment(ref _chunksUploaded);
                    uploaded++;
                }
                finally
                {
                    mesh.Reset();
                    _freeMeshes.TryEnqueue(mesh);
                }
            }

            return uploaded;
        }

        /// <summary>
        /// Invalidates all tracked chunks and discards all queued snapshots and completed meshes.
        /// Any chunk currently mid-build on a worker thread is automatically discarded on completion.
        /// </summary>
        public void InvalidateAll()
        {
            _tracker.InvalidateAll();

            ChunkSnapshotJob job;
            while (_pendingQueue.TryDequeue(out job))
            {
                Interlocked.Increment(ref _chunksDiscardedStale);
                Interlocked.Decrement(ref _unfinishedJobs);
                _freeSnapshots.TryEnqueue(job);
            }

            CompletedChunkMesh mesh;
            while (_completedQueue.TryDequeue(out mesh))
            {
                Interlocked.Increment(ref _chunksDiscardedStale);
                mesh.Reset();
                _freeMeshes.TryEnqueue(mesh);
            }
        }

        /// <summary>
        /// Waits until all currently submitted jobs have finished building (or been discarded).
        /// Primarily intended for diagnostics and deterministic tests.
        /// </summary>
        public bool WaitForIdle(int timeoutMs = 1000)
        {
            if (Volatile.Read(ref _unfinishedJobs) == 0)
                return true;

            long start = Stopwatch.GetTimestamp();
            long limitTicks = (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
            var spin = new SpinWait();
            while (Volatile.Read(ref _unfinishedJobs) > 0)
            {
                if (IsShutdown)
                    return false;
                if (Stopwatch.GetTimestamp() - start >= limitTicks)
                    return false;
                if (spin.Count < 10)
                    spin.SpinOnce();
                else
                    Thread.Sleep(1);
            }
            return true;
        }

        public void ResetStats()
        {
            Interlocked.Exchange(ref _chunksSubmitted, 0);
            Interlocked.Exchange(ref _chunksBuilt, 0);
            Interlocked.Exchange(ref _chunksDiscardedStale, 0);
            Interlocked.Exchange(ref _chunksUploaded, 0);
            Interlocked.Exchange(ref _totalQuadsBuilt, 0);
            Interlocked.Exchange(ref _totalDrawRuns, 0);
            _tracker.ResetEvictionCounter();
        }

        public void Shutdown(int timeoutMs = 200)
        {
            if (Interlocked.Exchange(ref _shutdownFlag, 1) != 0)
                return;

            try { _workSignal.Set(); } catch { }

            long start = Stopwatch.GetTimestamp();
            double ticksPerMs = Stopwatch.Frequency / 1000.0;
            bool allJoined = true;

            for (int i = 0; i < _workers.Length; i++)
            {
                Thread t = _workers[i];
                if (t == null || !t.IsAlive)
                    continue;

                int elapsedMs = (int)((Stopwatch.GetTimestamp() - start) / ticksPerMs);
                int remaining = timeoutMs - elapsedMs;
                if (remaining < 1) remaining = 1;

                if (!t.Join(remaining))
                    allJoined = false;
            }

            ChunkSnapshotJob job;
            while (_pendingQueue.TryDequeue(out job))
            {
                Interlocked.Decrement(ref _unfinishedJobs);
                _freeSnapshots.TryEnqueue(job);
            }

            CompletedChunkMesh mesh;
            while (_completedQueue.TryDequeue(out mesh))
            {
                mesh.Reset();
                _freeMeshes.TryEnqueue(mesh);
            }

            if (allJoined)
            {
                try { _workSignal.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            Shutdown();
        }

        private void WorkerLoop()
        {
            var scratch = new WorkerScratch();

            while (Volatile.Read(ref _shutdownFlag) == 0)
            {
                ChunkSnapshotJob job;
                if (_pendingQueue.TryDequeue(out job))
                {
                    ProcessJob(job, scratch);
                    continue;
                }

                _workSignal.Reset();
                if (Volatile.Read(ref _shutdownFlag) != 0)
                    break;

                if (_pendingQueue.Count > 0)
                {
                    _workSignal.Set();
                    continue;
                }

                try
                {
                    _workSignal.Wait();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private void ProcessJob(ChunkSnapshotJob job, WorkerScratch scratch)
        {
            bool jobReturned = false;
            CompletedChunkMesh mesh = null;

            try
            {
                int cx = job.ChunkX;
                int cy = job.ChunkY;
                int ver = job.Version;
                int epoch = job.Epoch;

                Action<int, int, int> hook = BeforeBuildHook;
                if (hook != null)
                {
                    try { hook(cx, cy, ver); } catch { }
                }

                if (Volatile.Read(ref _shutdownFlag) != 0 || !_tracker.IsCurrent(cx, cy, ver, epoch))
                {
                    Interlocked.Increment(ref _chunksDiscardedStale);
                    return;
                }

                if (!TryAcquireMeshBuffer(out mesh))
                {
                    // Backpressure: re-mark chunk dirty if still current rather than allocating
                    _tracker.RequeueIfCurrent(cx, cy, ver, epoch);
                    Interlocked.Increment(ref _chunksDiscardedStale);
                    return;
                }

                BuildChunkGeometry(cx, cy, ver, epoch, job.Cells, mesh, scratch);

                _freeSnapshots.TryEnqueue(job);
                jobReturned = true;

                if (Volatile.Read(ref _shutdownFlag) != 0 || !_tracker.IsCurrent(cx, cy, ver, epoch))
                {
                    Interlocked.Increment(ref _chunksDiscardedStale);
                    mesh.Reset();
                    _freeMeshes.TryEnqueue(mesh);
                    mesh = null;
                    return;
                }

                Interlocked.Increment(ref _chunksBuilt);
                Interlocked.Add(ref _totalQuadsBuilt, mesh.QuadCount);
                Interlocked.Add(ref _totalDrawRuns, mesh.RunCount);

                if (!_completedQueue.TryEnqueue(mesh))
                {
                    // Completed queue full: recycle oldest completed mesh and retry once
                    CompletedChunkMesh evicted;
                    if (_completedQueue.TryDequeue(out evicted))
                    {
                        _tracker.RequeueIfCurrent(evicted.ChunkX, evicted.ChunkY, evicted.Version, evicted.Epoch);
                        Interlocked.Increment(ref _chunksDiscardedStale);
                        evicted.Reset();
                        _freeMeshes.TryEnqueue(evicted);
                    }

                    if (!_completedQueue.TryEnqueue(mesh))
                    {
                        _tracker.RequeueIfCurrent(cx, cy, ver, epoch);
                        Interlocked.Increment(ref _chunksDiscardedStale);
                        mesh.Reset();
                        _freeMeshes.TryEnqueue(mesh);
                    }
                }

                mesh = null;
            }
            catch
            {
                if (mesh != null)
                {
                    mesh.Reset();
                    _freeMeshes.TryEnqueue(mesh);
                }
            }
            finally
            {
                if (!jobReturned)
                    _freeSnapshots.TryEnqueue(job);

                Interlocked.Decrement(ref _unfinishedJobs);
            }
        }

        private bool TryAcquireMeshBuffer(out CompletedChunkMesh mesh)
        {
            if (_freeMeshes.TryDequeue(out mesh))
                return true;

            // Completed queue is holding all buffers: reclaim the oldest completed entry
            CompletedChunkMesh oldest;
            if (_completedQueue.TryDequeue(out oldest))
            {
                _tracker.RequeueIfCurrent(oldest.ChunkX, oldest.ChunkY, oldest.Version, oldest.Epoch);
                Interlocked.Increment(ref _chunksDiscardedStale);
                oldest.Reset();
                mesh = oldest;
                return true;
            }

            mesh = null;
            return false;
        }

        /// <summary>
        /// Pure CPU material-sorted quad builder. Collects all active visible tiles in the
        /// 16x16 snapshot, stable-sorts them by (TileType, Paint) using pre-allocated scratch
        /// arrays, emits 4 vertices per quad, and groups consecutive identical materials into
        /// contiguous ChunkTextureRun spans. Zero allocations.
        /// </summary>
        internal static void BuildChunkGeometry(
            int chunkX,
            int chunkY,
            int version,
            int epoch,
            FlatTileCell[] cells,
            CompletedChunkMesh target,
            WorkerScratch scratch)
        {
            target.ChunkX = chunkX;
            target.ChunkY = chunkY;
            target.Version = version;
            target.Epoch = epoch;

            int[] indices = scratch.Indices;
            int[] keys = scratch.Keys;

            int quadCount = 0;
            bool sorted = true;
            int prevKey = int.MinValue;

            for (int i = 0; i < TilesPerChunk; i++)
            {
                FlatTileCell cell = cells[i];
                if (!cell.IsActive || cell.IsInvisible)
                    continue;

                int key = ChunkTextureRun.MakeTextureKey(cell.Type, cell.Paint);
                if (key < prevKey)
                    sorted = false;
                prevKey = key;

                indices[quadCount] = i;
                keys[quadCount] = key;
                quadCount++;
            }

            if (quadCount == 0)
            {
                target.QuadCount = 0;
                target.VertexCount = 0;
                target.RunCount = 0;
                return;
            }

            if (!sorted && quadCount > 1)
            {
                StableSortByKey(keys, indices, scratch.TempKeys, scratch.TempIndices, quadCount);
            }

            ChunkQuadVertex[] verts = target.Vertices;
            ChunkTextureRun[] runs = target.Runs;
            int runCount = 0;
            int currentRunKey = -1;

            float baseWorldX = chunkX * (ChunkSize * TilePixelSize);
            float baseWorldY = chunkY * (ChunkSize * TilePixelSize);

            for (int q = 0; q < quadCount; q++)
            {
                int key = keys[q];
                if (runCount == 0 || key != currentRunKey)
                {
                    runs[runCount] = new ChunkTextureRun(key, q, 1);
                    currentRunKey = key;
                    runCount++;
                }
                else
                {
                    runs[runCount - 1].QuadCount++;
                }

                int cellIdx = indices[q];
                FlatTileCell cell = cells[cellIdx];

                int lx = cellIdx & (ChunkSize - 1);
                int ly = cellIdx >> ChunkShift;

                float x0 = baseWorldX + lx * TilePixelSize;
                float y0 = baseWorldY + ly * TilePixelSize;
                float x1 = x0 + TilePixelSize;
                float y1 = y0 + TilePixelSize;

                float u0 = cell.FrameX;
                float v0 = cell.FrameY;
                float u1 = u0 + TilePixelSize;
                float v1 = v0 + TilePixelSize;

                if (cell.IsHalfBrick)
                {
                    y0 += 8f;
                    v0 += 8f;
                }

                uint color = AlbedoWhiteColor;
                int vBase = q << 2;

                // Standard CW quad layout matching static index buffer (0,1,2, 0,2,3):
                // 0: top-left, 1: top-right, 2: bottom-right, 3: bottom-left
                ChunkQuadVertex tl = new ChunkQuadVertex(x0, y0, u0, v0, color);
                ChunkQuadVertex tr = new ChunkQuadVertex(x1, y0, u1, v0, color);
                ChunkQuadVertex br = new ChunkQuadVertex(x1, y1, u1, v1, color);
                ChunkQuadVertex bl = new ChunkQuadVertex(x0, y1, u0, v1, color);

                byte slope = cell.Slope;
                if (slope == 1)
                {
                    // Slope down-right (solid bottom-left triangle: tl, br, bl)
                    tr = br;
                }
                else if (slope == 2)
                {
                    // Slope down-left (solid bottom-right triangle: bl, tr, br)
                    tl = bl;
                }
                else if (slope == 3)
                {
                    // Slope up-right (solid top-left triangle: tl, tr, bl)
                    br = tr;
                }
                else if (slope == 4)
                {
                    // Slope up-left (solid top-right triangle: tl, tr, br)
                    bl = tl;
                }

                verts[vBase + 0] = tl;
                verts[vBase + 1] = tr;
                verts[vBase + 2] = br;
                verts[vBase + 3] = bl;
            }

            target.QuadCount = quadCount;
            target.VertexCount = quadCount << 2;
            target.RunCount = runCount;
        }

        /// <summary>
        /// Zero-allocation stable sort of parallel (keys, indices) arrays of length count <= 256.
        /// Uses insertion sort for small counts and bottom-up merge sort for larger counts.
        /// </summary>
        private static void StableSortByKey(
            int[] keys,
            int[] indices,
            int[] tempKeys,
            int[] tempIndices,
            int count)
        {
            if (count <= 24)
            {
                for (int i = 1; i < count; i++)
                {
                    int k = keys[i];
                    int idx = indices[i];
                    int j = i - 1;
                    while (j >= 0 && keys[j] > k)
                    {
                        keys[j + 1] = keys[j];
                        indices[j + 1] = indices[j];
                        j--;
                    }
                    keys[j + 1] = k;
                    indices[j + 1] = idx;
                }
                return;
            }

            int[] srcK = keys;
            int[] srcI = indices;
            int[] dstK = tempKeys;
            int[] dstI = tempIndices;

            for (int width = 1; width < count; width <<= 1)
            {
                for (int left = 0; left < count; left += width << 1)
                {
                    int mid = left + width;
                    if (mid > count) mid = count;
                    int right = left + (width << 1);
                    if (right > count) right = count;

                    int i = left;
                    int j = mid;
                    int o = left;

                    while (i < mid && j < right)
                    {
                        if (srcK[i] <= srcK[j])
                        {
                            dstK[o] = srcK[i];
                            dstI[o] = srcI[i];
                            i++;
                        }
                        else
                        {
                            dstK[o] = srcK[j];
                            dstI[o] = srcI[j];
                            j++;
                        }
                        o++;
                    }

                    while (i < mid)
                    {
                        dstK[o] = srcK[i];
                        dstI[o] = srcI[i];
                        i++;
                        o++;
                    }

                    while (j < right)
                    {
                        dstK[o] = srcK[j];
                        dstI[o] = srcI[j];
                        j++;
                        o++;
                    }
                }

                int[] swapK = srcK; srcK = dstK; dstK = swapK;
                int[] swapI = srcI; srcI = dstI; dstI = swapI;
            }

            if (!ReferenceEquals(srcK, keys))
            {
                Array.Copy(srcK, 0, keys, 0, count);
                Array.Copy(srcI, 0, indices, 0, count);
            }
        }
    }
}
