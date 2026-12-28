using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class WorkerThreadBudgetTests
{
    [Theory]
    [InlineData(0, false, 1)]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 1)]
    [InlineData(3, false, 2)]
    [InlineData(4, false, 2)]
    [InlineData(5, false, 3)]
    [InlineData(6, false, 3)]
    [InlineData(7, false, 4)]
    [InlineData(8, false, 4)]
    [InlineData(12, false, 4)]
    [InlineData(16, false, 4)]
    [InlineData(32, false, 4)]
    [InlineData(0, true, 1)]
    [InlineData(1, true, 1)]
    [InlineData(2, true, 1)]
    [InlineData(3, true, 1)]
    [InlineData(4, true, 1)]
    [InlineData(5, true, 2)]
    [InlineData(6, true, 2)]
    [InlineData(7, true, 4)]
    [InlineData(8, true, 4)]
    [InlineData(12, true, 4)]
    [InlineData(16, true, 4)]
    [InlineData(32, true, 4)]
    public void ComputeFastParallelMaxThreads_MatchesExpectedBudget(int processorCount, bool dxvkActive, int expected)
    {
        Assert.Equal(expected, WorkerThreadBudget.ComputeFastParallelMaxThreads(processorCount, dxvkActive));
    }

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 1)]
    [InlineData(4, false, 1)]
    [InlineData(6, false, 1)]
    [InlineData(7, false, 1)]
    [InlineData(8, false, 2)]
    [InlineData(12, false, 2)]
    [InlineData(16, false, 2)]
    [InlineData(32, false, 2)]
    [InlineData(1, true, 1)]
    [InlineData(2, true, 1)]
    [InlineData(4, true, 1)]
    [InlineData(6, true, 1)]
    [InlineData(8, true, 1)]
    [InlineData(9, true, 1)]
    [InlineData(10, true, 2)]
    [InlineData(12, true, 2)]
    [InlineData(16, true, 2)]
    [InlineData(32, true, 2)]
    public void ComputeBackgroundWorkerCount_MatchesExpectedBudget(int processorCount, bool dxvkActive, int expected)
    {
        Assert.Equal(expected, WorkerThreadBudget.ComputeBackgroundWorkerCount(processorCount, dxvkActive));
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(4, false, false)]
    [InlineData(6, false, false)]
    [InlineData(8, false, false)]
    [InlineData(12, false, false)]
    [InlineData(16, false, false)]
    [InlineData(32, false, false)]
    [InlineData(1, true, true)]
    [InlineData(2, true, true)]
    [InlineData(4, true, true)]
    [InlineData(6, true, false)]
    [InlineData(8, true, false)]
    [InlineData(12, true, false)]
    [InlineData(16, true, false)]
    [InlineData(32, true, false)]
    public void ShouldForceFastParallelOnCallingThread_MatchesMaxThreadsThreshold(
        int processorCount,
        bool dxvkActive,
        bool expected)
    {
        Assert.Equal(expected, WorkerThreadBudget.ShouldForceFastParallelOnCallingThread(processorCount, dxvkActive));
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(3, false, true)]
    [InlineData(4, false, true)]
    [InlineData(6, false, true)]
    [InlineData(7, false, true)]
    [InlineData(8, false, false)]
    [InlineData(12, false, false)]
    [InlineData(16, false, false)]
    [InlineData(1, true, false)]
    [InlineData(4, true, false)]
    [InlineData(5, true, true)]
    [InlineData(6, true, true)]
    [InlineData(8, true, true)]
    [InlineData(9, true, true)]
    [InlineData(10, true, false)]
    [InlineData(12, true, false)]
    public void ShouldCapFastParallel_OnlyCapsMidCoreOversubscriptionRisk(
        int processorCount,
        bool dxvkActive,
        bool expected)
    {
        Assert.Equal(expected, WorkerThreadBudget.ShouldCapFastParallel(processorCount, dxvkActive));
    }

    [Fact]
    public void BudgetMath_IsMonotonicAndDxvkNeverExceedsNonDxvk()
    {
        int prevFastNoDxvk = 0;
        int prevFastDxvk = 0;
        int prevBgNoDxvk = 0;
        int prevBgDxvk = 0;

        for (int cores = 1; cores <= 64; cores++)
        {
            int fastNoDxvk = WorkerThreadBudget.ComputeFastParallelMaxThreads(cores, dxvkActive: false);
            int fastDxvk = WorkerThreadBudget.ComputeFastParallelMaxThreads(cores, dxvkActive: true);
            int bgNoDxvk = WorkerThreadBudget.ComputeBackgroundWorkerCount(cores, dxvkActive: false);
            int bgDxvk = WorkerThreadBudget.ComputeBackgroundWorkerCount(cores, dxvkActive: true);

            Assert.InRange(fastNoDxvk, 1, 4);
            Assert.InRange(fastDxvk, 1, 4);
            Assert.InRange(bgNoDxvk, 1, 2);
            Assert.InRange(bgDxvk, 1, 2);

            Assert.True(fastNoDxvk >= prevFastNoDxvk);
            Assert.True(fastDxvk >= prevFastDxvk);
            Assert.True(bgNoDxvk >= prevBgNoDxvk);
            Assert.True(bgDxvk >= prevBgDxvk);

            Assert.True(fastDxvk <= fastNoDxvk);
            Assert.True(bgDxvk <= bgNoDxvk);

            prevFastNoDxvk = fastNoDxvk;
            prevFastDxvk = fastDxvk;
            prevBgNoDxvk = bgNoDxvk;
            prevBgDxvk = bgDxvk;
        }
    }

    [Fact]
    public void RenderThreadPriorityController_TransitionsBetweenAboveNormalAndNormal()
    {
        var applied = new List<ThreadPriority>();
        var ctrl = new RenderThreadPriorityController(p => applied.Add(p));

        Assert.False(ctrl.IsElevated);
        Assert.False(ctrl.IsDisabled);
        Assert.Equal(ThreadPriority.Normal, ctrl.CurrentTargetPriority);

        // In menu while focused -> stays Normal, no redundant setter call
        ctrl.Update(isFocused: true, inMenu: true, isRecovering: false);
        Assert.False(ctrl.IsElevated);
        Assert.Empty(applied);

        // Enter world while focused and not recovering -> elevates to AboveNormal
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.True(ctrl.IsElevated);
        Assert.Equal(ThreadPriority.AboveNormal, ctrl.CurrentTargetPriority);
        Assert.Equal(new[] { ThreadPriority.AboveNormal }, applied);

        // Redundant steady-state calls do not re-invoke setter
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.Single(applied);

        // Unfocus (Alt+Tab) -> restores Normal
        ctrl.Update(isFocused: false, inMenu: false, isRecovering: false);
        Assert.False(ctrl.IsElevated);
        Assert.Equal(ThreadPriority.Normal, ctrl.CurrentTargetPriority);
        Assert.Equal(new[] { ThreadPriority.AboveNormal, ThreadPriority.Normal }, applied);

        // Redundant unfocused calls remain no-ops
        ctrl.Update(isFocused: false, inMenu: false, isRecovering: false);
        Assert.Equal(2, applied.Count);

        // Refocus -> elevates again
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.True(ctrl.IsElevated);
        Assert.Equal(3, applied.Count);
        Assert.Equal(ThreadPriority.AboveNormal, applied[2]);

        // Device recovery -> restores Normal
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: true);
        Assert.False(ctrl.IsElevated);
        Assert.Equal(4, applied.Count);
        Assert.Equal(ThreadPriority.Normal, applied[3]);

        // Recovery ends -> elevates again
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.True(ctrl.IsElevated);
        Assert.Equal(5, applied.Count);
        Assert.Equal(ThreadPriority.AboveNormal, applied[4]);

        // Return to menu -> restores Normal
        ctrl.Update(isFocused: true, inMenu: true, isRecovering: false);
        Assert.False(ctrl.IsElevated);
        Assert.Equal(6, applied.Count);
        Assert.Equal(ThreadPriority.Normal, applied[5]);

        // Re-elevate and call Restore() (shutdown)
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.True(ctrl.IsElevated);
        ctrl.Restore();
        Assert.False(ctrl.IsElevated);
        Assert.Equal(ThreadPriority.Normal, applied[applied.Count - 1]);

        // Redundant Restore() is a no-op
        int countAfterRestore = applied.Count;
        ctrl.Restore();
        Assert.Equal(countAfterRestore, applied.Count);
    }

    [Fact]
    public void RenderThreadPriorityController_DisablesCleanlyWhenSetterThrows()
    {
        int calls = 0;
        var ctrl = new RenderThreadPriorityController(_ =>
        {
            calls++;
            throw new PlatformNotSupportedException("priority denied");
        });

        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.False(ctrl.IsElevated);
        Assert.True(ctrl.IsDisabled);
        Assert.Equal(1, calls);

        // Subsequent updates and Restore() are no-ops
        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        ctrl.Update(isFocused: false, inMenu: true, isRecovering: true);
        ctrl.Restore();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RenderThreadPriorityController_DisablesCleanlyWhenDemotionThrows()
    {
        int calls = 0;
        var ctrl = new RenderThreadPriorityController(p =>
        {
            calls++;
            if (p == ThreadPriority.Normal)
            {
                throw new InvalidOperationException("demotion failed");
            }
        });

        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.True(ctrl.IsElevated);
        Assert.Equal(1, calls);

        ctrl.Update(isFocused: false, inMenu: false, isRecovering: false);
        Assert.False(ctrl.IsElevated);
        Assert.True(ctrl.IsDisabled);
        Assert.Equal(2, calls);

        ctrl.Update(isFocused: true, inMenu: false, isRecovering: false);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void RenderThreadPriorityController_NullSetterThrows()
    {
        Assert.Throws<ArgumentNullException>(() => new RenderThreadPriorityController(null!));
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(4, 0, 0)]
    [InlineData(4, 5, 5)]
    [InlineData(4, 10, 5)]
    [InlineData(1, 0, 1)]
    [InlineData(4, 0, 1)]
    [InlineData(4, 0, 7)]
    [InlineData(4, 0, 8)]
    [InlineData(2, 0, 17)]
    [InlineData(3, 0, 100)]
    [InlineData(4, 0, 257)]
    [InlineData(4, -50, 50)]
    public void BoundedParallelDispatcher_CoversEveryIndexExactlyOnceWithNoGapsOrOverlaps(
        int maxThreads,
        int fromInclusive,
        int toExclusive)
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads);
        int length = Math.Max(0, toExclusive - fromInclusive);
        int[] hits = new int[length];
        object expectedContext = new object();
        int contextMismatches = 0;
        int emptySlices = 0;

        dispatcher.For(fromInclusive, toExclusive, (start, end, ctx) =>
        {
            if (start >= end)
            {
                Interlocked.Increment(ref emptySlices);
            }

            if (!ReferenceEquals(ctx, expectedContext))
            {
                Interlocked.Increment(ref contextMismatches);
            }

            for (int i = start; i < end; i++)
            {
                Interlocked.Increment(ref hits[i - fromInclusive]);
            }
        }, expectedContext);

        Assert.Equal(0, emptySlices);
        Assert.Equal(0, contextMismatches);
        for (int i = 0; i < length; i++)
        {
            Assert.Equal(1, hits[i]);
        }

        Assert.Equal(1, dispatcher.TotalCalls);
        Assert.Equal(dispatcher.TotalCalls, dispatcher.InlineCalls + dispatcher.CappedParallelCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_SmallRangesAndSingleThreadRunInline()
    {
        int callerThreadId = Environment.CurrentManagedThreadId;

        using var single = new BoundedParallelDispatcher(maxThreads: 1);
        int executedThreadId = -1;
        single.For(0, 100, (start, end, _) =>
        {
            executedThreadId = Environment.CurrentManagedThreadId;
            Assert.Equal(0, start);
            Assert.Equal(100, end);
        }, null);
        Assert.Equal(callerThreadId, executedThreadId);
        Assert.Equal(1, single.InlineCalls);
        Assert.Equal(0, single.CappedParallelCalls);

        using var multi = new BoundedParallelDispatcher(maxThreads: 4);
        int smallThreadId = -1;
        multi.For(0, 7, (start, end, _) =>
        {
            smallThreadId = Environment.CurrentManagedThreadId;
            Assert.Equal(0, start);
            Assert.Equal(7, end);
        }, null);
        Assert.Equal(callerThreadId, smallThreadId);
        Assert.Equal(1, multi.InlineCalls);
        Assert.Equal(0, multi.CappedParallelCalls);

        // Range >= 8 dispatches across workers
        int sliceCount = 0;
        multi.For(0, 64, (_, _, _) => Interlocked.Increment(ref sliceCount), null);
        Assert.Equal(4, sliceCount);
        Assert.Equal(1, multi.CappedParallelCalls);
        Assert.Equal(2, multi.TotalCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_RespectsMaxThreadConcurrencyCap()
    {
        const int cap = 3;
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: cap);

        int active = 0;
        int peak = 0;
        int slices = 0;

        for (int iter = 0; iter < 10; iter++)
        {
            dispatcher.For(0, 120, (_, _, _) =>
            {
                Interlocked.Increment(ref slices);
                int now = Interlocked.Increment(ref active);
                int prevPeak;
                do
                {
                    prevPeak = Volatile.Read(ref peak);
                    if (now <= prevPeak) break;
                }
                while (Interlocked.CompareExchange(ref peak, now, prevPeak) != prevPeak);

                Thread.SpinWait(500);
                Interlocked.Decrement(ref active);
            }, null);
        }

        Assert.Equal(0, active);
        Assert.InRange(peak, 1, cap);
        Assert.Equal(10 * cap, slices);
    }

    [Fact]
    public void BoundedParallelDispatcher_NestedReentrancyRunsInlineWithoutDeadlock()
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);
        const int outerCount = 16;
        const int innerCount = 16;
        int[] matrix = new int[outerCount * innerCount];

        dispatcher.For(0, outerCount, (outerStart, outerEnd, _) =>
        {
            for (int row = outerStart; row < outerEnd; row++)
            {
                int capturedRow = row;
                dispatcher.For(0, innerCount, (innerStart, innerEnd, __) =>
                {
                    for (int col = innerStart; col < innerEnd; col++)
                    {
                        Interlocked.Increment(ref matrix[capturedRow * innerCount + col]);
                    }
                }, null);
            }
        }, null);

        for (int i = 0; i < matrix.Length; i++)
        {
            Assert.Equal(1, matrix[i]);
        }

        // 1 outer capped parallel call + 16 nested inline calls
        Assert.Equal(1, dispatcher.CappedParallelCalls);
        Assert.Equal(outerCount, dispatcher.InlineCalls);
        Assert.Equal(1 + outerCount, dispatcher.TotalCalls);
    }

    [Fact]
    public async Task BoundedParallelDispatcher_ConcurrentCallersDoNotDeadlock()
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);
        const int range = 64;
        const int iterations = 25;

        Task RunCaller(int seed) => Task.Run(() =>
        {
            for (int iter = 0; iter < iterations; iter++)
            {
                int[] hits = new int[range];
                dispatcher.For(0, range, (s, e, _) =>
                {
                    for (int i = s; i < e; i++)
                    {
                        Interlocked.Increment(ref hits[i]);
                    }
                }, seed);

                for (int i = 0; i < range; i++)
                {
                    Assert.Equal(1, hits[i]);
                }
            }
        });

        await Task.WhenAll(RunCaller(1), RunCaller(2), RunCaller(3));
        Assert.Equal(3 * iterations, dispatcher.TotalCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_CallerSliceExceptionPropagatesAndLeavesStateClean()
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);
        int workerSlicesCompleted = 0;

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            dispatcher.For(0, 64, (start, end, _) =>
            {
                if (start == 0)
                {
                    throw new InvalidOperationException("caller slice boom");
                }
                Thread.SpinWait(200);
                Interlocked.Increment(ref workerSlicesCompleted);
            }, null);
        });

        Assert.Equal("caller slice boom", ex.Message);
        Assert.Equal(3, workerSlicesCompleted);

        // Subsequent call must still dispatch cleanly in parallel (no leaked _state or _inParallel)
        int[] hits = new int[32];
        dispatcher.For(0, 32, (s, e, _) =>
        {
            for (int i = s; i < e; i++) Interlocked.Increment(ref hits[i]);
        }, null);

        Assert.All(hits, h => Assert.Equal(1, h));
        Assert.Equal(2, dispatcher.CappedParallelCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_WorkerSliceExceptionPropagatesAndLeavesStateClean()
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);

        var ex = Assert.Throws<ApplicationException>(() =>
        {
            dispatcher.For(0, 64, (start, end, _) =>
            {
                if (start == 16)
                {
                    throw new ApplicationException("worker slice boom");
                }
            }, null);
        });

        Assert.Equal("worker slice boom", ex.Message);

        // Subsequent call must still dispatch cleanly in parallel
        int[] hits = new int[32];
        dispatcher.For(0, 32, (s, e, _) =>
        {
            for (int i = s; i < e; i++) Interlocked.Increment(ref hits[i]);
        }, null);

        Assert.All(hits, h => Assert.Equal(1, h));
        Assert.Equal(2, dispatcher.CappedParallelCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_MultipleSliceExceptionsAggregateAndLeaveStateClean()
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);

        var agg = Assert.Throws<AggregateException>(() =>
        {
            dispatcher.For(0, 64, (start, end, _) =>
            {
                if (start == 0 || start == 32)
                {
                    throw new InvalidOperationException("boom@" + start);
                }
            }, null);
        });

        Assert.Equal(2, agg.InnerExceptions.Count);

        // Subsequent call must still work
        int sum = 0;
        dispatcher.For(0, 16, (s, e, _) =>
        {
            for (int i = s; i < e; i++) Interlocked.Add(ref sum, i);
        }, null);

        Assert.Equal(120, sum);
        Assert.Equal(2, dispatcher.CappedParallelCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_InlineExceptionDoesNotLeakReentrancyState()
    {
        using var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            dispatcher.For(0, 4, (_, _, _) => throw new InvalidOperationException("inline boom"), null);
        });

        Assert.Equal("inline boom", ex.Message);
        Assert.Equal(1, dispatcher.InlineCalls);

        // Next parallelizable call must still dispatch in parallel (proves _inParallel was restored)
        int slices = 0;
        dispatcher.For(0, 32, (_, _, _) => Interlocked.Increment(ref slices), null);
        Assert.Equal(4, slices);
        Assert.Equal(1, dispatcher.CappedParallelCalls);
    }

    [Fact]
    public void BoundedParallelDispatcher_ShutdownIsIdempotentAndPostShutdownCallsRunInline()
    {
        var dispatcher = new BoundedParallelDispatcher(maxThreads: 4);

        int[] first = new int[32];
        dispatcher.For(0, 32, (s, e, _) =>
        {
            for (int i = s; i < e; i++) Interlocked.Increment(ref first[i]);
        }, null);
        Assert.All(first, h => Assert.Equal(1, h));
        Assert.Equal(1, dispatcher.CappedParallelCalls);

        dispatcher.Shutdown();
        dispatcher.Shutdown();

        int callerThreadId = Environment.CurrentManagedThreadId;
        int executedThreadId = -1;
        int[] second = new int[32];
        dispatcher.For(0, 32, (s, e, _) =>
        {
            executedThreadId = Environment.CurrentManagedThreadId;
            for (int i = s; i < e; i++) second[i]++;
        }, null);

        Assert.Equal(callerThreadId, executedThreadId);
        Assert.All(second, h => Assert.Equal(1, h));
        Assert.Equal(1, dispatcher.CappedParallelCalls);
        Assert.Equal(1, dispatcher.InlineCalls);
    }
}
