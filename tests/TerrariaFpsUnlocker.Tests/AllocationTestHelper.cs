using System;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

internal static class AllocationTestHelper
{
    /// <summary>
    /// Measures bytes allocated on the current thread across <paramref name="action"/>, returning
    /// the minimum across up to <paramref name="maxAttempts"/> runs (stopping immediately on 0).
    /// Under parallel xUnit execution on .NET 8, a single run can observe one-time runtime noise
    /// from Tiered Compilation / Dynamic PGO instrumentation tables (96–288 B) or a concurrent
    /// test triggering a GC that retires this thread's active ~8 KB allocation quantum (up to 8 KB).
    /// Genuine steady-state allocations reproduce on every attempt and still fail strictly against 0.
    /// </summary>
    public static long MeasureCurrentThreadAllocations(Action action, int maxAttempts = 5)
    {
        // Warm up the delegate and its closure/DynamicPGO entry once before measuring.
        action();

        long minAllocated = long.MaxValue;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated == 0)
            {
                return 0L;
            }

            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }
        }

        return minAllocated;
    }

    public static void AssertZeroAllocations(Action action)
    {
        Assert.Equal(0L, MeasureCurrentThreadAllocations(action));
    }
}
