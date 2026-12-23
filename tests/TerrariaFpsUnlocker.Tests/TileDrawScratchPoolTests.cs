using TerrariaFpsStub;
using Xunit;
using Xunit.Abstractions;

namespace TerrariaFpsUnlocker.Tests;

public class TileDrawScratchPoolTests(ITestOutputHelper output)
{
    public sealed class Scratch
    {
        public object? Tile;
        public int Width;
        public (int X, int Y) Color;
        public float[] colorSlices = new float[9];
    }

    private static TileDrawScratchPool CreatePool(int capacity = 32)
    {
        TileDrawScratchPool.BuildAccessors(typeof(Scratch), typeof(Scratch).GetField("colorSlices"), out var create, out var reset);
        return new TileDrawScratchPool(create, reset, capacity);
    }

    [Fact]
    public void Reuse_ResetsAllFieldsAndArrayWithoutSharingWithinAnActiveDraw()
    {
        var pool = CreatePool();
        pool.Begin();
        var first = (Scratch)pool.Rent();
        first.Tile = new object(); first.Width = 16; first.Color = (3, 4); first.colorSlices[8] = 9;
        var array = first.colorSlices;
        pool.Begin(); // Nested drawing must not rewind the outer draw's objects.
        var nested = pool.Rent();
        Assert.NotSame(first, nested);
        pool.End();
        Assert.NotSame(nested, pool.Rent());
        pool.End();

        pool.Begin();
        var reused = (Scratch)pool.Rent();
        Assert.Same(first, reused);
        Assert.Same(array, reused.colorSlices);
        Assert.Null(reused.Tile);
        Assert.Equal(0, reused.Width);
        Assert.Equal(default, reused.Color);
        Assert.All(reused.colorSlices, x => Assert.Equal(0, x));
        pool.End();
    }

    [Fact]
    public void CapacityAndScope_FallBackToNewObjectsAndClearReleasesCachedItems()
    {
        var pool = CreatePool(1);
        var outside = pool.Rent();
        pool.Begin();
        var cached = pool.Rent();
        var overflow = pool.Rent();
        Assert.NotSame(cached, overflow);
        Assert.NotSame(outside, cached);
        pool.Clear(); // Clearing an active draw is ignored.
        pool.End();
        pool.Begin();
        Assert.Same(cached, pool.Rent());
        pool.End();
        pool.Clear();
        pool.Begin();
        Assert.NotSame(cached, pool.Rent());
        pool.End();
        Assert.Equal(2, pool.Fallback);
    }

    [Fact]
    public void ResetFailure_FallsBackWithoutPropagatingIntoTheDraw()
    {
        var pool = new TileDrawScratchPool(() => new Scratch(), _ => throw new InvalidOperationException(), 1);
        pool.Begin(); var first = pool.Rent(); pool.End();
        pool.Begin(); var next = pool.Rent(); pool.End();
        Assert.NotSame(first, next);
        Assert.True(pool.ResetFailed);
        Assert.Equal(1, pool.Fallback);
    }

    [Fact]
    public void WarmedPool_RemovesScratchObjectAndArrayAllocations()
    {
        var pool = CreatePool();
        // Warm both initial allocation (_create) and reuse/reset (_reset DynamicMethod) before measuring.
        for (int warm = 0; warm < 4; warm++) DrawWithPool();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int draw = 0; draw < 100; draw++) DrawWithPool();
        long pooledBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int tile = 0; tile < 3200; tile++) GC.KeepAlive(new Scratch());
        long vanillaBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"3200 scratch requests: fresh={vanillaBytes} bytes, warmed pool={pooledBytes} bytes (synthetic fixture, not game FPS).");
        Assert.True(vanillaBytes > 0);
        Assert.Equal(0, pooledBytes);

        void DrawWithPool()
        {
            pool.Begin();
            for (int tile = 0; tile < 32; tile++)
            {
                var item = (Scratch)pool.Rent();
                item.Width = tile;
                item.colorSlices[8] = tile;
            }
            pool.End();
        }
    }
}
