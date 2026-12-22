using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    public static void Main(string[] args)
    {
        try { Run(args); }
        catch (Exception ex) { Console.WriteLine("FAIL: " + ex); Environment.ExitCode = 1; }
    }

    private static void Run(string[] args)
    {
        var profiler = new FrameProfiler { Enabled = true };
        profiler.ObserveContext(true, false, false, 3, 0);
        profiler.BeginFrame(0);
        var harmony = new Harmony("smoke.tile-setup");
        if (!SolidTileSampler.Install(harmony, Assembly.GetExecutingAssembly(), profiler))
            throw new Exception("Fixture sampling did not install.");
        var drawing = new Terraria.GameContent.Drawing.TileDrawing();
        SolidTileSampler.EnterSolid();
        for (int i = 0; i < 4096; i++) drawing.Draw(i, i);
        SolidTileSampler.LeaveSolid();
        profiler.RecordFrameDraw(1000000);
        var fields = Fields(profiler);
        int samples = int.Parse(fields["solid_tiles_sampled"]);
        if (IntPtr.Size != 4 || fields["solid_tiles_visited"] != "4096" || samples == 0 ||
            fields["sampleSingleTile_n"] != samples.ToString() || fields["sampleScratch_n"] != samples.ToString() ||
            int.Parse(fields["sampleBaseLight_n"]) != 2 * samples)
            throw new Exception("Incorrect x86 sample counts.");

        // Install scratch AFTER sampling: sampler priority must leave the original
        // constructor visible to scratch's transpiler when Harmony rebuilds it.
        var settings = new RuntimeSettings { EnableTileScratch = true };
        TileDrawScratchHooks.Refresh(harmony, Assembly.GetExecutingAssembly(), settings, true, 3, false);
        if (!TileDrawScratchHooks.Active) throw new Exception("Late scratch substitution failed.");
        var host = new Terraria.Main();
        host.DrawTiles(true, true, -1);
        object first = host.Drawing.Last;
        host.DrawTiles(true, true, -1);
        if (!ReferenceEquals(first, host.Drawing.Last)) throw new Exception("Scratch identity changed.");
        SolidTileSampler.EnterSolid();
        for (int i = 0; i < 4096; i++) host.DrawTiles(true, true, -1);
        SolidTileSampler.LeaveSolid();
        fields = Fields(profiler);
        if (fields["sampleSingleTile_n"] != fields["solid_tiles_sampled"] ||
            fields["sampleScratch_n"] != fields["solid_tiles_sampled"])
            throw new Exception("Late scratch samples missing.");

        Console.WriteLine("PASS: net48 x86 fixture; 4096 tiles / " + samples + " samples; late scratch install/reuse and sampled counts retained.");

        if (args.Length != 1) throw new ArgumentException("Supply the installed Terraria.exe path for read-only signature verification.");
        var game = Assembly.LoadFrom(args[0]);
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
        {
            string dll = new AssemblyName(e.Name).Name + ".dll";
            foreach (string name in game.GetManifestResourceNames())
                if (name.EndsWith(dll, StringComparison.OrdinalIgnoreCase))
                    using (var source = game.GetManifestResourceStream(name))
                    using (var bytes = new MemoryStream())
                    { source.CopyTo(bytes); return Assembly.Load(bytes.ToArray()); }
            return null;
        };
        var type = game.GetType("Terraria.GameContent.Drawing.TileDrawing", true);
        var info = game.GetType("Terraria.DataStructures.TileDrawInfo", true);
        Console.WriteLine("Reviewed TileDrawInfo: " + info.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length + " instance fields; colorSlices=" + info.GetField("colorSlices").FieldType + ".");
        var rewrite = typeof(SolidTileSampler).GetMethod("Rewrite", All);
        int compiled = 0;
        foreach (string name in new[] { "GetTileDrawData", "DrawSingleTile_SlicedBlock", "DrawBasicTile", "DrawSingleTile", "Draw" })
        {
            var original = type.GetMethods(All).Single(m => m.Name == name);
            var input = PatchProcessor.GetOriginalInstructions(original).ToList();
            var result = (List<CodeInstruction>)rewrite.Invoke(null, new object[] { input, original });
            if (input.Count != result.Count) throw new Exception("Unexpected instruction count change.");
            int changed = 0;
            for (int i = 0; i < result.Count; i++)
            {
                var a = input[i]; var b = result[i];
                if (!a.labels.SequenceEqual(b.labels) || !a.blocks.SequenceEqual(b.blocks))
                    throw new Exception("Control-flow metadata changed.");
                if (b.operand is DynamicMethod wrapper)
                {
                    if (b.opcode != OpCodes.Call || (a.opcode != OpCodes.Call && a.opcode != OpCodes.Callvirt && a.opcode != OpCodes.Newobj))
                        throw new Exception("Unexpected replacement.");
                    var signature = wrapper.GetParameters().Select(p => p.ParameterType).Concat(new[] { wrapper.ReturnType }).ToArray();
                    var del = wrapper.CreateDelegate(Expression.GetDelegateType(signature));
                    RuntimeHelpers.PrepareDelegate(del);
                    changed++; compiled++;
                }
                else if (a.opcode != b.opcode || !Equals(a.operand, b.operand)) throw new Exception("Non-call instruction changed.");
            }
            Console.WriteLine("PASS: reviewed " + name + ": " + changed + " typed call-site wrappers; labels/exception boundaries retained.");
        }
        Console.WriteLine("PASS: compiled " + compiled + " wrappers for installed Terraria " + game.GetName().Version + ". Native game methods not invoked; no game launched.");
    }

    private static Dictionary<string,string> Fields(FrameProfiler profiler)
    {
        var report = profiler.BuildReportAndReset(180, 60, false, "Color");
        return FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(','), (k,v) => new { k,v }).ToDictionary(x=>x.k,x=>x.v);
    }
}

namespace Terraria.DataStructures
{
    public class TileDrawInfo { public float[] colorSlices = new float[9]; }
}
namespace Terraria
{
    public static class Lighting
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int GetColor(int x,int y) => x+y;
        [MethodImpl(MethodImplOptions.NoInlining)] public static void GetColor9Slice(int x,int y,ref float[] values) { values[8]=x; }
    }
    public class Main
    {
        public readonly GameContent.Drawing.TileDrawing Drawing = new GameContent.Drawing.TileDrawing();
        [MethodImpl(MethodImplOptions.NoInlining)] public void DrawTiles(bool solid,bool target,int layer) { Drawing.Draw(1,2); }
    }
}
namespace Terraria.GameContent.Drawing
{
    public class TileDrawing
    {
        public DataStructures.TileDrawInfo Last;
        private int _width;
        [MethodImpl(MethodImplOptions.NoInlining)] public void Draw(int x,int y) => DrawSingleTile(x,y,0,0);
        [MethodImpl(MethodImplOptions.NoInlining)] public void DrawSingleTile(int x,int y,int tileX,int tileY)
        {
            Last = new DataStructures.TileDrawInfo();
            _width = Terraria.Lighting.GetColor(x,y);
            GetTileDrawData(x,y,ref _width);
            GC.KeepAlive(GetTileDrawTexture());
            DrawBasicTile(x,y);
        }
        [MethodImpl(MethodImplOptions.NoInlining)] private void GetTileDrawData(int x,int y,ref int width) { width=Terraria.Lighting.GetColor(x,y); }
        [MethodImpl(MethodImplOptions.NoInlining)] private object GetTileDrawTexture() => this;
        [MethodImpl(MethodImplOptions.NoInlining)] private void DrawBasicTile(int x,int y) => DrawSingleTile_SlicedBlock(x,y);
        [MethodImpl(MethodImplOptions.NoInlining)] private void DrawSingleTile_SlicedBlock(int x,int y) => Terraria.Lighting.GetColor9Slice(x,y,ref Last.colorSlices);
    }
}
