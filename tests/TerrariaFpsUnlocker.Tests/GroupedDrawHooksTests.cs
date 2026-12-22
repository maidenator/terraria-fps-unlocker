using System.Globalization;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

[Collection("Runtime hook fixture")]
public class GroupedDrawHooksTests
{
    public class Fixture
    {
        public bool Throw;
        public int Calls;
        [MethodImpl(MethodImplOptions.NoInlining)] public void Cached(int depth) { Calls++; if(depth>0) Cached(depth-1); Particles(); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Particles() { Calls++; WorldFx(); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void WorldFx() { Calls++; }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Capture() { Calls++; Map(); if(Throw) throw new InvalidOperationException("original failure"); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Map() { Calls++; }
        public void Ambiguous(int value) { }
        public void Ambiguous(float value) { }
    }

    [Fact]
    public void Resolver_RejectsMissingAndAmbiguousMethods()
    {
        string type=typeof(Fixture).FullName!; var game=typeof(Fixture).Assembly;
        Assert.Null(GroupedDrawHooks.Resolve(game,new(type,"Missing",0,ProfilePass.Map)));
        Assert.Null(GroupedDrawHooks.Resolve(game,new(type,"Ambiguous",1,ProfilePass.Map)));
        Assert.NotNull(GroupedDrawHooks.Resolve(game,new(type,"Map",0,ProfilePass.Map)));
    }

    [Fact]
    public void ActualHarmonyHooks_IgnoreUpdateScopeHandleNestingAndExceptionsWithoutAllocations()
    {
        var profiler=new FrameProfiler { Enabled=true };
        string type=typeof(Fixture).FullName!;
        var targets=new[]
        {
            new GroupedDrawHooks.Target(type,"Cached",1,ProfilePass.CachedEntities),
            new GroupedDrawHooks.Target(type,"Particles",0,ProfilePass.Particles),
            new GroupedDrawHooks.Target(type,"WorldFx",0,ProfilePass.WorldFx),
            new GroupedDrawHooks.Target(type,"Capture",0,ProfilePass.Capture),
            new GroupedDrawHooks.Target(type,"Map",0,ProfilePass.Map)
        };
        var settings=new RuntimeSettings();
        GroupedDrawHooks.Install(new Harmony("tests.grouped-draw"),typeof(Fixture).Assembly,profiler,settings,targets);
        var fixture=new Fixture();
        fixture.Map(); // The global map target may execute in Update.
        var outside=profiler.BuildReportAndReset(180,60,false,"Color");
        Assert.DoesNotContain("Map=",outside.PassesLine);

        profiler.BeginFrame(0);
        for(int i=0;i<128;i++) { fixture.Cached(1); fixture.Capture(); }
        long before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<4096;i++) { fixture.Cached(1); fixture.Capture(); }
        Assert.Equal(0,GC.GetAllocatedBytesForCurrentThread()-before);
        fixture.Throw=true;
        Assert.Throws<InvalidOperationException>(fixture.Capture);
        foreach(var target in targets) Assert.False(profiler.IsPassActive(target.Pass));
        profiler.RecordFrameDraw(System.Diagnostics.Stopwatch.Frequency);
        var report=profiler.BuildReportAndReset(180,60,false,"Color");
        foreach(var target in targets) Assert.Contains(FrameProfiler.GetPassName(target.Pass)+"=",report.PassesLine);
        var fields=FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(',')).ToDictionary(x=>x.First,x=>x.Second);
        foreach(string key in new[]{"cached_entities_ms","particles_ms","world_fx_ms","capture_ms","map_ms"})
            Assert.True(double.Parse(fields[key],CultureInfo.InvariantCulture)>0);
        Assert.Equal(FrameProfiler.CsvSchemaVersion.ToString(),fields["profiler_schema"]);
        Assert.Equal(FrameProfiler.RuntimeBuildId,fields["runtime_build"]);
        fixture.Throw=false; fixture.Map();
        Assert.DoesNotContain("Map=",profiler.BuildReportAndReset(180,60,false,"Color").PassesLine);
    }
}
