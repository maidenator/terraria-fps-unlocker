using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Fixed-size value record stored in <see cref="AsyncIoWriter"/>'s pre-allocated ring buffer.
    /// </summary>
    internal struct IoRecord
    {
        public string Path;
        public string Content;
        public bool Append;
        public bool CreateHeaderIfMissing;
        public string Header;
        public string MutexName;
    }

    /// <summary>
    /// Bounded, non-blocking MPSC ring-buffer file writer that moves log, profiler CSV, and
    /// benchmark disk I/O off the game/render thread onto a single low-priority background thread.
    /// Pure net48 implementation with no Harmony or XNA dependencies so it can be linked directly
    /// into unit tests.
    /// </summary>
    internal sealed class AsyncIoWriter : IDisposable
    {
        public const int DefaultCapacity = 1024;
        private const int MaxDrainBatchSize = 256;
        private const int StreamBufferSize = 4096;
        private const int IdleWaitTimeoutMs = 50;
        private const int ShutdownInFlightWaitMs = 200;

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static readonly Lazy<AsyncIoWriter> SharedInstance =
            new Lazy<AsyncIoWriter>(() => new AsyncIoWriter(DefaultCapacity, true), LazyThreadSafetyMode.ExecutionAndPublication);

        private readonly IoRecord[] _records;
        private readonly long[] _sequences;
        private readonly IoRecord[] _drainBatch;
        private readonly int _capacity;
        private readonly int _mask;

        private readonly AutoResetEvent _workEvent = new AutoResetEvent(false);
        private readonly object _flushMonitor = new object();
        private readonly object _lifecycleLock = new object();

        private long _enqueuePos;
        private long _dequeuePos;
        private long _completedPos;

        private long _enqueuedRecords;
        private long _writtenRecords;
        private long _droppedRecords;
        private long _writeErrors;
        private long _flushBatches;

        private int _started;
        private int _writerSleeping;
        private int _flushWaiters;
        private int _shutdownRequested;
        private int _writerExited;
        private int _workEventDisposed;

        private Thread _writerThread;
        private string _cachedMutexName;
        private Mutex _cachedMutex;

        public static AsyncIoWriter Shared
        {
            get { return SharedInstance.Value; }
        }

        public static bool IsSharedInitialized
        {
            get { return SharedInstance.IsValueCreated; }
        }

        public static bool FlushShared(int timeoutMs = 500)
        {
            if (!SharedInstance.IsValueCreated) return true;
            return SharedInstance.Value.Flush(timeoutMs);
        }

        public static bool ShutdownShared(int timeoutMs = 500)
        {
            if (!SharedInstance.IsValueCreated) return true;
            return SharedInstance.Value.Shutdown(timeoutMs);
        }

        public AsyncIoWriter(int capacity = DefaultCapacity, bool autoStart = true)
        {
            _capacity = NormalizeCapacity(capacity);
            _mask = _capacity - 1;
            _records = new IoRecord[_capacity];
            _sequences = new long[_capacity];
            for (int i = 0; i < _capacity; i++)
            {
                _sequences[i] = i;
            }

            int batchSize = _capacity < MaxDrainBatchSize ? _capacity : MaxDrainBatchSize;
            _drainBatch = new IoRecord[batchSize];

            if (autoStart)
            {
                Start();
            }
        }

        public int Capacity
        {
            get { return _capacity; }
        }

        public int PendingCount
        {
            get
            {
                long pending = Volatile.Read(ref _enqueuePos) - Volatile.Read(ref _dequeuePos);
                return pending > 0 ? (int)pending : 0;
            }
        }

        public bool IsShutdown
        {
            get { return Volatile.Read(ref _shutdownRequested) != 0; }
        }

        public long EnqueuedRecords
        {
            get { return Volatile.Read(ref _enqueuedRecords); }
        }

        public long WrittenRecords
        {
            get { return Volatile.Read(ref _writtenRecords); }
        }

        public long DroppedRecords
        {
            get { return Volatile.Read(ref _droppedRecords); }
        }

        public long WriteErrors
        {
            get { return Volatile.Read(ref _writeErrors); }
        }

        public long FlushBatches
        {
            get { return Volatile.Read(ref _flushBatches); }
        }

        /// <summary>
        /// Starts the background writer thread if the instance was constructed with autoStart=false.
        /// Idempotent and thread-safe.
        /// </summary>
        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _shutdownRequested) != 0 || Volatile.Read(ref _started) != 0)
                {
                    return;
                }

                var thread = new Thread(WriterLoop)
                {
                    Name = "TerrariaFpsStub.AsyncIo",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
                _writerThread = thread;
                Volatile.Write(ref _started, 1);
                thread.Start();
            }
        }

        /// <summary>
        /// Enqueues a non-blocking append write. If <paramref name="headerIfNew"/> is specified,
        /// it is written once when the target file does not yet exist or is empty.
        /// Returns false without blocking if the ring buffer is full or the writer is shut down.
        /// </summary>
        public bool TryEnqueueAppend(string path, string text, string headerIfNew = null, string mutexName = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            bool hasHeader = !string.IsNullOrEmpty(headerIfNew);
            if (string.IsNullOrEmpty(text) && !hasHeader) return false;

            var record = new IoRecord
            {
                Path = path,
                Content = text ?? string.Empty,
                Append = true,
                CreateHeaderIfMissing = hasHeader,
                Header = hasHeader ? headerIfNew : null,
                MutexName = mutexName
            };
            return TryEnqueue(ref record);
        }

        /// <summary>
        /// Enqueues a non-blocking full-file overwrite write (e.g., benchmark summary JSON).
        /// Returns false without blocking if the ring buffer is full or the writer is shut down.
        /// </summary>
        public bool TryEnqueueWriteAll(string path, string content)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            var record = new IoRecord
            {
                Path = path,
                Content = content ?? string.Empty,
                Append = false,
                CreateHeaderIfMissing = false,
                Header = null
            };
            return TryEnqueue(ref record);
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> milliseconds for all records enqueued before
        /// this call to be written and flushed to disk.
        /// </summary>
        public bool Flush(int timeoutMs = 500)
        {
            long targetPos = Volatile.Read(ref _enqueuePos);
            if (Volatile.Read(ref _completedPos) >= targetPos)
            {
                return true;
            }

            if (Volatile.Read(ref _started) == 0 || Volatile.Read(ref _writerExited) != 0)
            {
                return Volatile.Read(ref _completedPos) >= targetPos;
            }

            if (timeoutMs <= 0)
            {
                WakeWriter();
                return Volatile.Read(ref _completedPos) >= targetPos;
            }

            Interlocked.Increment(ref _flushWaiters);
            try
            {
                WakeWriter();
                Stopwatch sw = Stopwatch.StartNew();
                while (Volatile.Read(ref _completedPos) < targetPos)
                {
                    if (Volatile.Read(ref _writerExited) != 0)
                    {
                        return Volatile.Read(ref _completedPos) >= targetPos;
                    }

                    long remainingMs = timeoutMs - sw.ElapsedMilliseconds;
                    if (remainingMs <= 0)
                    {
                        return Volatile.Read(ref _completedPos) >= targetPos;
                    }

                    lock (_flushMonitor)
                    {
                        if (Volatile.Read(ref _completedPos) >= targetPos)
                        {
                            return true;
                        }
                        if (Volatile.Read(ref _writerExited) != 0)
                        {
                            return Volatile.Read(ref _completedPos) >= targetPos;
                        }

                        int waitSlice = remainingMs < IdleWaitTimeoutMs ? (int)remainingMs : IdleWaitTimeoutMs;
                        Monitor.Wait(_flushMonitor, waitSlice);
                    }
                }
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref _flushWaiters);
            }
        }

        /// <summary>
        /// Signals the writer thread to drain queued records and exit, waiting at most
        /// <paramref name="timeoutMs"/> milliseconds so process exit can never hang.
        /// Idempotent.
        /// </summary>
        public bool Shutdown(int timeoutMs = 500)
        {
            Thread thread;
            lock (_lifecycleLock)
            {
                Interlocked.Exchange(ref _shutdownRequested, 1);
                thread = _writerThread;
            }

            WakeWriter();

            if (thread == null)
            {
                Volatile.Write(ref _writerExited, 1);
                DisposeWorkEventOnce();
                return true;
            }

            if (Volatile.Read(ref _writerExited) != 0)
            {
                DisposeWorkEventOnce();
                return true;
            }

            int joinTimeout = timeoutMs < 0 ? 0 : timeoutMs;
            bool exited = thread.Join(joinTimeout);
            if (exited)
            {
                DisposeWorkEventOnce();
            }
            return exited;
        }

        public void Dispose()
        {
            Shutdown(500);
        }

        private bool TryEnqueue(ref IoRecord record)
        {
            while (true)
            {
                if (Volatile.Read(ref _shutdownRequested) != 0)
                {
                    return false;
                }

                long pos = Volatile.Read(ref _enqueuePos);
                int index = (int)(pos & _mask);
                long seq = Volatile.Read(ref _sequences[index]);
                long diff = seq - pos;
                if (diff == 0)
                {
                    if (Interlocked.CompareExchange(ref _enqueuePos, pos + 1, pos) == pos)
                    {
                        _records[index] = record;
                        Volatile.Write(ref _sequences[index], pos + 1);
                        Interlocked.Increment(ref _enqueuedRecords);
                        SignalWorkAvailable();
                        return true;
                    }
                }
                else if (diff < 0)
                {
                    Interlocked.Increment(ref _droppedRecords);
                    return false;
                }
            }
        }

        private void SignalWorkAvailable()
        {
            // Full barrier pairs with Interlocked.Exchange(ref _writerSleeping, 1) in WriterLoop.
            Thread.MemoryBarrier();
            if (Volatile.Read(ref _writerSleeping) != 0)
            {
                if (Interlocked.Exchange(ref _writerSleeping, 0) != 0)
                {
                    WakeWriter();
                }
            }
        }

        private void WakeWriter()
        {
            if (Volatile.Read(ref _workEventDisposed) != 0) return;
            try
            {
                _workEvent.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void WriterLoop()
        {
            try
            {
                while (true)
                {
                    int drained = DrainIntoBatch(out long batchEndPos);
                    if (drained > 0)
                    {
                        ProcessBatch(drained);
                        Volatile.Write(ref _completedPos, batchEndPos);
                        Thread.MemoryBarrier();
                        NotifyFlushWaiters();
                        continue;
                    }

                    if (Volatile.Read(ref _shutdownRequested) != 0)
                    {
                        if (!WaitForInFlightProducer(ShutdownInFlightWaitMs))
                        {
                            break;
                        }
                        continue;
                    }

                    if (Volatile.Read(ref _enqueuePos) > _dequeuePos)
                    {
                        Thread.SpinWait(8);
                        if (Volatile.Read(ref _enqueuePos) > _dequeuePos)
                        {
                            Thread.Yield();
                        }
                        continue;
                    }

                    Interlocked.Exchange(ref _writerSleeping, 1);
                    if (Volatile.Read(ref _enqueuePos) > _dequeuePos ||
                        Volatile.Read(ref _shutdownRequested) != 0)
                    {
                        Interlocked.Exchange(ref _writerSleeping, 0);
                        continue;
                    }

                    try
                    {
                        _workEvent.WaitOne(IdleWaitTimeoutMs);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    Interlocked.Exchange(ref _writerSleeping, 0);
                }
            }
            catch
            {
                // Background writer must never crash the host process.
            }
            finally
            {
                DisposeCachedMutex();
                Volatile.Write(ref _writerExited, 1);
                Thread.MemoryBarrier();
                NotifyFlushWaiters();
            }
        }

        private bool WaitForInFlightProducer(int maxWaitMs)
        {
            long target = Volatile.Read(ref _enqueuePos);
            if (target <= _dequeuePos)
            {
                return false;
            }

            Stopwatch sw = Stopwatch.StartNew();
            int spins = 0;
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                int index = (int)(_dequeuePos & _mask);
                if (Volatile.Read(ref _sequences[index]) == _dequeuePos + 1)
                {
                    return true;
                }

                if (++spins < 16)
                {
                    Thread.SpinWait(4);
                }
                else
                {
                    Thread.Sleep(1);
                }
            }

            return false;
        }

        private int DrainIntoBatch(out long batchEndPos)
        {
            int count = 0;
            int max = _drainBatch.Length;
            long pos = _dequeuePos;

            while (count < max)
            {
                int index = (int)(pos & _mask);
                long seq = Volatile.Read(ref _sequences[index]);
                if (seq != pos + 1)
                {
                    break;
                }

                _drainBatch[count] = _records[index];
                _records[index] = default(IoRecord);
                Volatile.Write(ref _sequences[index], pos + _capacity);
                pos++;
                count++;
            }

            if (count > 0)
            {
                Volatile.Write(ref _dequeuePos, pos);
            }

            batchEndPos = pos;
            return count;
        }

        private void ProcessBatch(int count)
        {
            int i = 0;
            while (i < count)
            {
                IoRecord first = _drainBatch[i];
                if (!first.Append)
                {
                    WriteAllRecord(first);
                    _drainBatch[i] = default(IoRecord);
                    i++;
                    continue;
                }

                // Coalesce consecutive append records targeting the same file path and lock into one StreamWriter.
                int runEnd = i + 1;
                while (runEnd < count &&
                       _drainBatch[runEnd].Append &&
                       string.Equals(_drainBatch[runEnd].Path, first.Path, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(_drainBatch[runEnd].MutexName, first.MutexName, StringComparison.Ordinal))
                {
                    runEnd++;
                }

                WriteAppendRun(first.Path, i, runEnd, first.MutexName);
                for (int k = i; k < runEnd; k++)
                {
                    _drainBatch[k] = default(IoRecord);
                }
                i = runEnd;
            }
        }

        private Mutex GetOrCreateMutex(string mutexName)
        {
            if (string.IsNullOrEmpty(mutexName)) return null;
            if (_cachedMutex != null && string.Equals(_cachedMutexName, mutexName, StringComparison.Ordinal))
                return _cachedMutex;

            DisposeCachedMutex();
            _cachedMutex = new Mutex(false, mutexName);
            _cachedMutexName = mutexName;
            return _cachedMutex;
        }

        private void DisposeCachedMutex()
        {
            if (_cachedMutex != null)
            {
                try { _cachedMutex.Dispose(); } catch { }
                _cachedMutex = null;
                _cachedMutexName = null;
            }
        }

        private void WriteAppendRun(string path, int start, int end, string mutexName)
        {
            int runCount = end - start;
            Mutex mutex = null;
            bool lockHeld = false;
            try
            {
                if (!string.IsNullOrEmpty(mutexName))
                {
                    mutex = GetOrCreateMutex(mutexName);
                    if (mutex != null)
                    {
                        try
                        {
                            lockHeld = mutex.WaitOne(1000);
                        }
                        catch (AbandonedMutexException)
                        {
                            lockHeld = true;
                        }
                        if (!lockHeld)
                        {
                            Interlocked.Add(ref _writeErrors, runCount);
                            return;
                        }
                    }
                }

                EnsureParentDirectory(path);

                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, StreamBufferSize))
                using (var writer = new StreamWriter(stream, Utf8NoBom, StreamBufferSize))
                {
                    bool fileIsEmpty = stream.Length == 0;
                    for (int k = start; k < end; k++)
                    {
                        IoRecord rec = _drainBatch[k];
                        if (fileIsEmpty && rec.CreateHeaderIfMissing && !string.IsNullOrEmpty(rec.Header))
                        {
                            writer.Write(rec.Header);
                            if (!rec.Header.EndsWith("\n", StringComparison.Ordinal))
                            {
                                writer.Write(Environment.NewLine);
                            }
                            fileIsEmpty = false;
                        }

                        if (!string.IsNullOrEmpty(rec.Content))
                        {
                            writer.Write(rec.Content);
                            fileIsEmpty = false;
                        }
                    }
                }

                Interlocked.Add(ref _writtenRecords, runCount);
                Interlocked.Increment(ref _flushBatches);
            }
            catch
            {
                Interlocked.Add(ref _writeErrors, runCount);
            }
            finally
            {
                if (lockHeld && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }

        private void WriteAllRecord(IoRecord rec)
        {
            try
            {
                EnsureParentDirectory(rec.Path);

                using (var stream = new FileStream(rec.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, StreamBufferSize))
                using (var writer = new StreamWriter(stream, Utf8NoBom, StreamBufferSize))
                {
                    if (!string.IsNullOrEmpty(rec.Content))
                    {
                        writer.Write(rec.Content);
                    }
                }

                Interlocked.Increment(ref _writtenRecords);
                Interlocked.Increment(ref _flushBatches);
            }
            catch
            {
                Interlocked.Increment(ref _writeErrors);
            }
        }

        private static void EnsureParentDirectory(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private void NotifyFlushWaiters()
        {
            if (Volatile.Read(ref _flushWaiters) <= 0) return;
            lock (_flushMonitor)
            {
                Monitor.PulseAll(_flushMonitor);
            }
        }

        private void DisposeWorkEventOnce()
        {
            if (Interlocked.Exchange(ref _workEventDisposed, 1) == 0)
            {
                try
                {
                    _workEvent.Dispose();
                }
                catch
                {
                }
            }
        }

        private static int NormalizeCapacity(int capacity)
        {
            if (capacity <= 0) return DefaultCapacity;
            if (capacity < 2) return 2;
            const int maxCapacity = 1 << 20;
            if (capacity >= maxCapacity) return maxCapacity;

            int p = 2;
            while (p < capacity)
            {
                p <<= 1;
            }
            return p;
        }
    }
}
