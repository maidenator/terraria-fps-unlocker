using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Computes CPU-aware worker thread concurrency budgets so Terraria's internal
    /// FastParallel workers (and optional background workers / DXVK submission threads)
    /// do not oversubscribe cores and preempt the main game/render thread.
    /// </summary>
    internal static class WorkerThreadBudget
    {
        /// <summary>
        /// Maximum concurrent threads (including the calling thread) allowed for
        /// ReLogic.Threading.FastParallel.For work.
        /// Reserves 1 core for Terraria's main game/render thread, plus additional
        /// headroom for OS/GPU driver threads and DXVK Vulkan submission threads.
        /// Terraria's lighting blur saturates by ~4 threads; higher counts increase
        /// barrier and contention overhead.
        /// </summary>
        public static int ComputeFastParallelMaxThreads(int processorCount, bool dxvkActive)
        {
            if (processorCount <= 2)
            {
                return 1;
            }

            if (processorCount <= 4)
            {
                return dxvkActive ? 1 : 2;
            }

            if (processorCount <= 6)
            {
                return dxvkActive ? 2 : 3;
            }

            int reserved = dxvkActive ? 3 : 2;
            int available = processorCount - reserved;
            if (available < 2) available = 2;
            if (available > 4) available = 4;
            return available;
        }

        /// <summary>
        /// Recommended number of persistent off-thread background workers
        /// (e.g. async lighting/chunk prep): 1 on low/mid core counts, 2 on high-core CPUs.
        /// </summary>
        public static int ComputeBackgroundWorkerCount(int processorCount, bool dxvkActive)
        {
            int twoWorkerThreshold = dxvkActive ? 10 : 8;
            return processorCount >= twoWorkerThreshold ? 2 : 1;
        }

        /// <summary>
        /// Returns true when FastParallel work should execute synchronously on the
        /// calling thread rather than waking worker threads.
        /// </summary>
        public static bool ShouldForceFastParallelOnCallingThread(int processorCount, bool dxvkActive)
        {
            return ComputeFastParallelMaxThreads(processorCount, dxvkActive) <= 1;
        }

        /// <summary>
        /// Returns true when ReLogic's native FastParallel.For risks oversubscribing cores
        /// and should be capped via BoundedParallelDispatcher. High-core CPUs (8+ logical
        /// processors, or 10+ with DXVK) already have ample headroom, so leaving native
        /// FastParallel unpatched avoids extra barrier/wakeup latency on fast lighting passes.
        /// </summary>
        public static bool ShouldCapFastParallel(int processorCount, bool dxvkActive)
        {
            if (ShouldForceFastParallelOnCallingThread(processorCount, dxvkActive))
            {
                return false;
            }

            int nativeHeadroomThreshold = dxvkActive ? 10 : 8;
            return processorCount < nativeHeadroomThreshold;
        }
    }

    /// <summary>
    /// Stateful, zero-allocation controller that elevates the main game/render thread
    /// priority to AboveNormal during active, focused in-world gameplay and restores
    /// Normal on menus, unfocus, device recovery, or shutdown.
    /// </summary>
    internal sealed class RenderThreadPriorityController
    {
        private readonly Action<ThreadPriority> _setPriority;
        private bool _isElevated;
        private bool _disabled;

        public bool IsElevated => _isElevated;
        public bool IsDisabled => _disabled;
        public ThreadPriority CurrentTargetPriority => _isElevated ? ThreadPriority.AboveNormal : ThreadPriority.Normal;

        public RenderThreadPriorityController()
        {
            Thread elevatedThread = null;
            _setPriority = priority =>
            {
                if (priority == ThreadPriority.AboveNormal)
                {
                    Thread current = Thread.CurrentThread;
                    Volatile.Write(ref elevatedThread, current);
                    current.Priority = priority;
                }
                else
                {
                    Thread target = Interlocked.Exchange(ref elevatedThread, null) ?? Thread.CurrentThread;
                    if (target != null && target.IsAlive)
                    {
                        target.Priority = priority;
                    }
                }
            };
        }

        internal RenderThreadPriorityController(Action<ThreadPriority> setPriority)
        {
            _setPriority = setPriority ?? throw new ArgumentNullException(nameof(setPriority));
        }

        public void Update(bool isFocused, bool inMenu, bool isRecovering)
        {
            if (_disabled) return;

            bool wantElevated = isFocused && !inMenu && !isRecovering;
            if (wantElevated == _isElevated) return;

            try
            {
                _setPriority(wantElevated ? ThreadPriority.AboveNormal : ThreadPriority.Normal);
                _isElevated = wantElevated;
            }
            catch
            {
                _isElevated = false;
                _disabled = true;
            }
        }

        public void Restore()
        {
            if (!_isElevated || _disabled) return;

            try
            {
                _setPriority(ThreadPriority.Normal);
            }
            catch
            {
                _disabled = true;
            }

            _isElevated = false;
        }
    }

    /// <summary>
    /// Reusable, zero-steady-state-allocation bounded parallel-for dispatcher.
    /// Caps concurrent execution to at most <see cref="MaxThreads"/> threads
    /// (the calling thread plus <c>MaxThreads - 1</c> persistent Normal-priority workers).
    /// Nested/re-entrant or concurrent calls execute inline on the calling thread and never deadlock.
    /// </summary>
    internal sealed class BoundedParallelDispatcher : IDisposable
    {
        public const int DefaultMinParallelRange = 8;

        private const int StateIdle = 0;
        private const int StateBusy = 1;
        private const int StateBusyDisposing = 2;
        private const int StateDisposed = 3;

        private static readonly Action<object, int, int, object> TypedActionInvoker = InvokeTypedAction;

        [ThreadStatic]
        private static bool _inParallel;

        private readonly int _maxThreads;
        private readonly int _minParallelRange;
        private readonly ManualResetEventSlim _allDone;

        private WorkerSlot[] _workers;
        private int _state;
        private int _remainingWorkers;
        private int _exitRequested;

        private long _totalCalls;
        private long _inlineCalls;
        private long _cappedParallelCalls;

        public int MaxThreads => _maxThreads;
        public int MinParallelRange => _minParallelRange;
        public long TotalCalls => Volatile.Read(ref _totalCalls);
        public long InlineCalls => Volatile.Read(ref _inlineCalls);
        public long CappedParallelCalls => Volatile.Read(ref _cappedParallelCalls);

        public BoundedParallelDispatcher(int maxThreads, int minParallelRange = DefaultMinParallelRange)
        {
            _maxThreads = maxThreads < 1 ? 1 : maxThreads;
            _minParallelRange = minParallelRange < 2 ? 2 : minParallelRange;
            _allDone = _maxThreads > 1 ? new ManualResetEventSlim(false) : null;
        }

        public void For(int fromInclusive, int toExclusive, Action<int, int, object> callback, object context)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            For(fromInclusive, toExclusive, TypedActionInvoker, callback, context);
        }

        public void For(
            int fromInclusive,
            int toExclusive,
            Action<object, int, int, object> invoker,
            object callbackTarget,
            object context)
        {
            if (invoker == null) throw new ArgumentNullException(nameof(invoker));
            if (callbackTarget == null) throw new ArgumentNullException(nameof(callbackTarget));

            Interlocked.Increment(ref _totalCalls);

            long totalLong = (long)toExclusive - fromInclusive;
            if (totalLong <= 0)
            {
                Interlocked.Increment(ref _inlineCalls);
                return;
            }

            if (_maxThreads <= 1 || totalLong < _minParallelRange || _inParallel)
            {
                ExecuteInline(fromInclusive, toExclusive, invoker, callbackTarget, context);
                return;
            }

            if (Interlocked.CompareExchange(ref _state, StateBusy, StateIdle) != StateIdle)
            {
                ExecuteInline(fromInclusive, toExclusive, invoker, callbackTarget, context);
                return;
            }

            try
            {
                WorkerSlot[] workers = EnsureWorkersStarted();
                int sliceCount = _maxThreads;
                if (totalLong < sliceCount)
                {
                    sliceCount = (int)totalLong;
                }

                int activeWorkers = sliceCount - 1;
                if (activeWorkers <= 0 || workers == null || workers.Length < activeWorkers)
                {
                    ExecuteInline(fromInclusive, toExclusive, invoker, callbackTarget, context);
                    return;
                }

                Interlocked.Increment(ref _cappedParallelCalls);

                long baseSize = totalLong / sliceCount;
                long remainder = totalLong % sliceCount;

                // Slice 0 runs on the calling thread; slices 1..activeWorkers run on persistent workers.
                long cursor = fromInclusive;
                int callerStart = (int)cursor;
                cursor += baseSize + (remainder > 0 ? 1 : 0);
                int callerEnd = (int)cursor;

                _allDone.Reset();
                Volatile.Write(ref _remainingWorkers, activeWorkers);

                for (int i = 0; i < activeWorkers; i++)
                {
                    long sliceLen = baseSize + ((i + 1) < remainder ? 1 : 0);
                    int sliceStart = (int)cursor;
                    cursor += sliceLen;
                    int sliceEnd = (int)cursor;

                    WorkerSlot slot = workers[i];
                    slot.Start = sliceStart;
                    slot.End = sliceEnd;
                    slot.CallbackTarget = callbackTarget;
                    slot.Context = context;
                    slot.Error = null;
                    Interlocked.Exchange(ref slot.Invoker, invoker);
                    slot.Wake.Set();
                }

                Exception callerError = null;
                bool prevInParallel = _inParallel;
                _inParallel = true;
                try
                {
                    invoker(callbackTarget, callerStart, callerEnd, context);
                }
                catch (Exception ex)
                {
                    callerError = ex;
                }
                finally
                {
                    _inParallel = prevInParallel;
                }

                _allDone.Wait();

                Exception singleError = callerError;
                List<Exception> multiErrors = null;

                for (int i = 0; i < activeWorkers; i++)
                {
                    WorkerSlot slot = workers[i];
                    Exception workerError = slot.Error;
                    slot.Error = null;
                    if (workerError == null) continue;

                    if (singleError == null)
                    {
                        singleError = workerError;
                    }
                    else
                    {
                        if (multiErrors == null)
                        {
                            multiErrors = new List<Exception>(activeWorkers + 1);
                            multiErrors.Add(singleError);
                        }
                        multiErrors.Add(workerError);
                    }
                }

                if (multiErrors != null)
                {
                    throw new AggregateException(multiErrors);
                }

                if (singleError != null)
                {
                    ExceptionDispatchInfo.Capture(singleError).Throw();
                }
            }
            finally
            {
                int prev = Interlocked.CompareExchange(ref _state, StateIdle, StateBusy);
                if (prev == StateBusyDisposing)
                {
                    Volatile.Write(ref _state, StateDisposed);
                    SignalWorkersToExit(joinWorkers: false);
                }
            }
        }

        public void ForInline(
            int fromInclusive,
            int toExclusive,
            Action<object, int, int, object> invoker,
            object callbackTarget,
            object context)
        {
            if (invoker == null) throw new ArgumentNullException(nameof(invoker));
            if (callbackTarget == null) throw new ArgumentNullException(nameof(callbackTarget));

            Interlocked.Increment(ref _totalCalls);

            long totalLong = (long)toExclusive - fromInclusive;
            if (totalLong <= 0)
            {
                Interlocked.Increment(ref _inlineCalls);
                return;
            }

            ExecuteInline(fromInclusive, toExclusive, invoker, callbackTarget, context);
        }

        public void Shutdown()
        {
            bool acquiredDispose = false;
            while (true)
            {
                int current = Volatile.Read(ref _state);
                if (current == StateDisposed || current == StateBusyDisposing)
                {
                    break;
                }

                if (current == StateIdle)
                {
                    if (Interlocked.CompareExchange(ref _state, StateDisposed, StateIdle) == StateIdle)
                    {
                        acquiredDispose = true;
                        break;
                    }
                }
                else if (current == StateBusy)
                {
                    if (Interlocked.CompareExchange(ref _state, StateBusyDisposing, StateBusy) == StateBusy)
                    {
                        // The active caller will transition StateBusyDisposing -> StateDisposed
                        // and wake workers once the in-flight batch finishes.
                        break;
                    }
                }
            }

            if (acquiredDispose)
            {
                SignalWorkersToExit(joinWorkers: true);
            }
        }

        public void Dispose()
        {
            Shutdown();
        }

        private void ExecuteInline(
            int fromInclusive,
            int toExclusive,
            Action<object, int, int, object> invoker,
            object callbackTarget,
            object context)
        {
            Interlocked.Increment(ref _inlineCalls);
            bool prevInParallel = _inParallel;
            _inParallel = true;
            try
            {
                invoker(callbackTarget, fromInclusive, toExclusive, context);
            }
            finally
            {
                _inParallel = prevInParallel;
            }
        }

        private WorkerSlot[] EnsureWorkersStarted()
        {
            WorkerSlot[] existing = Volatile.Read(ref _workers);
            if (existing != null) return existing;

            int workerCount = _maxThreads - 1;
            if (workerCount <= 0) return null;

            var created = new WorkerSlot[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                var slot = new WorkerSlot();
                var thread = new Thread(WorkerLoopEntry)
                {
                    Name = "TerrariaFpsStub.FastParallel." + i,
                    IsBackground = true,
                    Priority = ThreadPriority.Normal
                };
                slot.Thread = thread;
                created[i] = slot;
                thread.Start(slot);
            }

            Volatile.Write(ref _workers, created);
            return created;
        }

        private void WorkerLoopEntry(object state)
        {
            WorkerLoop((WorkerSlot)state);
        }

        private void WorkerLoop(WorkerSlot slot)
        {
            while (true)
            {
                if (Volatile.Read(ref _exitRequested) != 0)
                {
                    return;
                }

                slot.Wake.Wait();
                slot.Wake.Reset();

                Action<object, int, int, object> invoker = Interlocked.Exchange(ref slot.Invoker, null);
                if (invoker == null)
                {
                    continue;
                }

                int start = slot.Start;
                int end = slot.End;
                object target = slot.CallbackTarget;
                object ctx = slot.Context;
                slot.CallbackTarget = null;
                slot.Context = null;

                bool prevInParallel = _inParallel;
                _inParallel = true;
                try
                {
                    invoker(target, start, end, ctx);
                }
                catch (Exception ex)
                {
                    slot.Error = ex;
                }
                finally
                {
                    _inParallel = prevInParallel;
                    if (Interlocked.Decrement(ref _remainingWorkers) == 0)
                    {
                        _allDone.Set();
                    }
                }
            }
        }

        private void SignalWorkersToExit(bool joinWorkers)
        {
            Interlocked.Exchange(ref _exitRequested, 1);

            WorkerSlot[] workers = Volatile.Read(ref _workers);
            if (workers == null)
            {
                if (joinWorkers && _allDone != null)
                {
                    try { _allDone.Dispose(); } catch { }
                }
                return;
            }

            for (int i = 0; i < workers.Length; i++)
            {
                try { workers[i].Wake.Set(); } catch { }
            }

            if (!joinWorkers) return;

            bool allJoined = true;
            for (int i = 0; i < workers.Length; i++)
            {
                WorkerSlot slot = workers[i];
                try
                {
                    if (slot.Thread != null && slot.Thread.IsAlive)
                    {
                        if (!slot.Thread.Join(1000))
                        {
                            allJoined = false;
                            continue;
                        }
                    }
                    slot.Wake.Dispose();
                }
                catch
                {
                    allJoined = false;
                }
            }

            if (allJoined && _allDone != null)
            {
                try { _allDone.Dispose(); } catch { }
            }
        }

        private static void InvokeTypedAction(object callbackTarget, int start, int end, object context)
        {
            ((Action<int, int, object>)callbackTarget)(start, end, context);
        }

        private sealed class WorkerSlot
        {
            public readonly ManualResetEventSlim Wake = new ManualResetEventSlim(false);
            public Thread Thread;
            public Action<object, int, int, object> Invoker;
            public object CallbackTarget;
            public object Context;
            public int Start;
            public int End;
            public Exception Error;
        }
    }
}
