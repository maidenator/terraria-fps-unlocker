using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;

internal static class Program
{
    private static void Main(string[] args)
    {
        try { Run(args); }
        catch(Exception ex) { Console.WriteLine("FAIL: "+ex); Environment.ExitCode=1; }
    }
    private static void Run(string[] args)
    {
        if(IntPtr.Size!=4) throw new Exception("Expected x86.");
        var counter=new TickRateCounter(); counter.ObserveContext(false,false);
        if(counter.Sample(true,100,.25)!=0 || counter.Sample(true,115,.25)!=60 || counter.Sample(true,0,.25)!=0 || counter.Sample(true,15,.25)!=60)
            throw new Exception("TPS reset regression.");
        counter.Sample(false,0,.25);
        if(counter.Sample(true,1000,.25)!=0) throw new Exception("Failed read poisoned baseline.");
        var profiler=new FrameProfiler { Enabled=true };
        string type=typeof(Fixture).FullName;
        var targets=new[]
        {
            new GroupedDrawHooks.Target(type,"Cached",1,ProfilePass.CachedEntities),
            new GroupedDrawHooks.Target(type,"Particles",0,ProfilePass.Particles),
            new GroupedDrawHooks.Target(type,"WorldFx",0,ProfilePass.WorldFx),
            new GroupedDrawHooks.Target(type,"Capture",0,ProfilePass.Capture),
            new GroupedDrawHooks.Target(type,"Map",0,ProfilePass.Map)
        };
        var settings=new RuntimeSettings();
        GroupedDrawHooks.Install(new Harmony("smoke.hardmode-groups"),Assembly.GetExecutingAssembly(),profiler,settings,targets);
        var fixture=new Fixture(); fixture.Map();
        if(profiler.BuildReportAndReset(180,60,false,"Color").PassesLine.Contains("Map=")) throw new Exception("Update polluted draw timing.");
        profiler.BeginFrame(0);
        for(int i=0;i<1024;i++) { fixture.Cached(1); fixture.Capture(); }
        fixture.Throw=true;
        try { fixture.Capture(); throw new Exception("Original exception lost."); }
        catch(InvalidOperationException) { }
        foreach(var target in targets) if(profiler.IsPassActive(target.Pass)) throw new Exception("Timing scope leaked.");
        profiler.RecordFrameDraw(System.Diagnostics.Stopwatch.Frequency);
        var report=profiler.BuildReportAndReset(180,60,false,"Color");
        foreach(var target in targets) if(!report.PassesLine.Contains(FrameProfiler.GetPassName(target.Pass)+"=")) throw new Exception("Bucket missing.");
        if(report.CsvRow.Split(',').Length!=FrameProfiler.CsvHeader.Split(',').Length) throw new Exception("CSV schema mismatch.");
        Console.WriteLine("PASS: net48 x86 TPS resets/read recovery; real Harmony grouped hooks, nesting, exception cleanup, and draw-only scope.");
        var game=Assembly.LoadFrom(args[0]);
        AppDomain.CurrentDomain.AssemblyResolve+=(sender,e)=>
        {
            string dll=new AssemblyName(e.Name).Name+".dll";
            foreach(string name in game.GetManifestResourceNames()) if(name.EndsWith(dll,StringComparison.OrdinalIgnoreCase))
                using(var input=game.GetManifestResourceStream(name)) using(var buffer=new MemoryStream())
                { input.CopyTo(buffer); return Assembly.Load(buffer.ToArray()); }
            return null;
        };
        foreach(var target in GroupedDrawHooks.Targets)
            if(GroupedDrawHooks.Resolve(game,target)==null) throw new Exception("Missing native target "+target.Type+"."+target.Method);
        Console.WriteLine("PASS: "+GroupedDrawHooks.Targets.Length+"/"+GroupedDrawHooks.Targets.Length+" installed Terraria "+game.GetName().Version+" grouped target signatures resolved; no game methods invoked.");
        Console.WriteLine("Schema="+FrameProfiler.CsvSchemaVersion+" columns="+FrameProfiler.CsvHeader.Split(',').Length+"; Terraria not launched.");
    }
    private class Fixture
    {
        public bool Throw;
        public int Calls;
        [MethodImpl(MethodImplOptions.NoInlining)] public void Cached(int depth) { Calls++; if(depth>0) Cached(depth-1); Particles(); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Particles() { Calls++; WorldFx(); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void WorldFx() { Calls++; }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Capture() { Calls++; Map(); if(Throw) throw new InvalidOperationException("Original failure"); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Map() { Calls++; }
    }
}
