using System.Reflection;
using System.Reflection.Emit;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

[Collection("Runtime hook fixture")]
public class SolidTileSamplerTests
{
    public readonly record struct Value(int R, int G, int B);
    private delegate Value ReadValue(int x, ref int y, out int z);
    private delegate int InstanceCall(Worker worker, ref int value);
    private delegate int StructCall(ref MutableWorker worker, int delta);

    public struct MutableWorker
    {
        public int Value;
        public int Change(int delta) { Value += delta; return Value; }
    }

    [Fact]
    public void StructReceiver_RemainsByReferenceWithoutBoxing()
    {
        var profiler = Start();
        var wrapper = (StructCall)SolidTileSampler.BuildWrapper(typeof(MutableWorker).GetMethod(nameof(MutableWorker.Change))!,
            OpCodes.Call, ProfilePass.SolidSpecialDraw).CreateDelegate(typeof(StructCall));
        var worker = new MutableWorker();
        SolidTileSampler.EnterSolid();
        try
        {
            for (int i = 0; i < 1024; i++) { SolidTileSampler.BeginTile(); Assert.Equal(i + 1, wrapper(ref worker, 1)); }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; i++) { SolidTileSampler.BeginTile(); wrapper(ref worker, 1); }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(2048, worker.Value);
        }
        finally { SolidTileSampler.LeaveSolid(); }
        var fields = Report(profiler);
        Assert.Equal(fields["solid_tiles_sampled"], fields["sampleSpecialDraw_n"]);
    }

    private static Value Read(int x, ref int y, out int z)
    { y += 3; z = x + y; return new Value(x, y, z); }

    public sealed class Worker
    {
        public bool Throw;
        private int Change(ref int value)
        {
            value++;
            if (Throw) throw new InvalidOperationException("original failure");
            return value * 2;
        }
    }

    private static FrameProfiler Start()
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.ObserveContext(true, false, false, 3, 0);
        profiler.BeginFrame(0);
        SolidTileSampler.Attach(profiler);
        return profiler;
    }

    private static Dictionary<string, string> Report(FrameProfiler profiler)
    {
        profiler.RecordFrameDraw(1_000_000);
        var report = profiler.BuildReportAndReset(180, 60, false, "Color");
        return FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(',')).ToDictionary(x => x.First, x => x.Second);
    }

    [Fact]
    public void TypedWrapper_PreservesStructReturnAndRefOutOnSampledAndUnsampledTiles()
    {
        var profiler = Start();
        var wrapper = (ReadValue)SolidTileSampler.BuildWrapper(
            typeof(SolidTileSamplerTests).GetMethod(nameof(Read), BindingFlags.Static | BindingFlags.NonPublic)!,
            OpCodes.Call, ProfilePass.SolidBaseLight).CreateDelegate(typeof(ReadValue));
        SolidTileSampler.EnterSolid();
        try
        {
            for (int i = 0; i < 8192; i++)
            {
                SolidTileSampler.BeginTile();
                int y = i;
                var result = wrapper(2, ref y, out int z);
                Assert.Equal(i + 3, y);
                Assert.Equal(i + 5, z);
                Assert.Equal(new Value(2, i + 3, i + 5), result);
            }
        }
        finally { SolidTileSampler.LeaveSolid(); }
        var fields = Report(profiler);
        Assert.Equal("8192", fields["solid_tiles_visited"]);
        int sampled = int.Parse(fields["solid_tiles_sampled"]);
        Assert.InRange(sampled, 50, 220);
        Assert.Equal(sampled.ToString(), fields["sampleBaseLight_n"]);
        Assert.Equal(sampled.ToString(), fields["sampleProbe_n"]);
        Assert.Equal("0", Report(profiler)["solid_tiles_visited"]);
    }

    [Fact]
    public void InstanceWrapper_PreservesExceptionsAndAlwaysClosesTimingScope()
    {
        var profiler = Start();
        var wrapper = (InstanceCall)SolidTileSampler.BuildWrapper(
            typeof(Worker).GetMethod("Change", BindingFlags.Instance | BindingFlags.NonPublic)!,
            OpCodes.Callvirt, ProfilePass.SolidDrawData).CreateDelegate(typeof(InstanceCall));
        var worker = new Worker { Throw = true };
        SolidTileSampler.EnterSolid();
        try
        {
            for (int i = 0; i < 256; i++)
            {
                SolidTileSampler.BeginTile();
                int value = 0;
                Assert.Throws<InvalidOperationException>(() => wrapper(worker, ref value));
                Assert.Equal(1, value);
                Assert.False(profiler.IsPassActive(ProfilePass.SolidDrawData));
            }
            worker.Throw = false;
            int next = 4;
            Assert.Equal(10, wrapper(worker, ref next));
        }
        finally { SolidTileSampler.LeaveSolid(); }
    }

    [Fact]
    public void Sampling_IsLimitedToEnabledColorSolidScopeAndDoesNotAllocate()
    {
        var profiler = Start();
        for (int i = 0; i < 100; i++) SolidTileSampler.BeginTile();
        Assert.Equal("0", Report(profiler)["solid_tiles_visited"]);
        profiler.ObserveContext(true, false, false, 2, 0);
        SolidTileSampler.EnterSolid();
        for (int i = 0; i < 100; i++) SolidTileSampler.BeginTile();
        Assert.Equal("0", Report(profiler)["solid_tiles_visited"]);
        profiler.Enabled = false;
        for (int i = 0; i < 100; i++) SolidTileSampler.BeginTile();
        Assert.Equal("0", Report(profiler)["solid_tiles_visited"]);
        profiler.Enabled = true;
        profiler.ObserveContext(true, false, false, 3, 0);
        var wrapper = (ReadValue)SolidTileSampler.BuildWrapper(
            typeof(SolidTileSamplerTests).GetMethod(nameof(Read), BindingFlags.Static | BindingFlags.NonPublic)!,
            OpCodes.Call, ProfilePass.SolidBaseLight).CreateDelegate(typeof(ReadValue));
        try
        {
            for (int i = 0; i < 1024; i++) Capture();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8192; i++) Capture();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
        }
        finally { SolidTileSampler.LeaveSolid(); }

        void Capture()
        {
            SolidTileSampler.BeginTile();
            int value = 0;
            wrapper(1, ref value, out _);
        }
    }
}
