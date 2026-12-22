using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests
{
    [Collection("Runtime hook fixture")]
    public class TileDrawScratchHookTests
    {
        [Fact]
        public void ActualHarmonyPatch_ReusesOnlyColorTargetDrawsAndRecoversAfterExceptions()
        {
            var settings = new RuntimeSettings { EnableTileScratch = true };
            var harmony = new Harmony("tests.tile-scratch");
            var game = new Terraria.Main();
            TileDrawScratchHooks.Refresh(harmony, typeof(Terraria.Main).Assembly, settings, true, 3, false);
            Assert.True(TileDrawScratchHooks.Active);
            game.DrawTiles(true, true, -1);
            var first = game.Drawing.Items.ToArray();
            Assert.Equal(3, first.Distinct().Count());
            game.DrawTiles(true, true, -1);
            Assert.Equal(first, game.Drawing.Items.ToArray());
            Assert.True(game.Drawing.AllClean);
            Assert.True(game.Flushed);

            game.Throw = true;
            Assert.Throws<InvalidOperationException>(() => game.DrawTiles(true, true, -1));
            Assert.True(game.Flushed);
            game.Throw = false;
            game.DrawTiles(true, true, -1);
            Assert.Equal(first, game.Drawing.Items.ToArray());

            game.DrawTiles(true, false, -1); // Non-target drawing stays vanilla.
            Assert.NotSame(first[0], game.Drawing.Items[0]);
            game.Nested = new Terraria.Main();
            game.DrawTiles(true, true, -1);
            var nestedFirst = game.Nested.Drawing.Items[0];
            game.DrawTiles(true, true, -1);
            Assert.NotSame(nestedFirst, game.Nested.Drawing.Items[0]);
            Assert.Same(first[0], game.Drawing.Items[0]);
            game.Nested = null;
            TileDrawScratchHooks.Refresh(harmony, typeof(Terraria.Main).Assembly, settings, true, 2, false);
            Assert.False(TileDrawScratchHooks.Active);

            var profiler = new FrameProfiler { Enabled = true };
            profiler.ObserveContext(true, false, false, 3, 0);
            profiler.BeginFrame(0);
            Assert.True(SolidTileSampler.Install(harmony, typeof(Terraria.Main).Assembly, profiler));
            SolidTileSampler.EnterSolid();
            try { for (int i = 0; i < 1024; i++) game.DrawTiles(true, true, -1); }
            finally { SolidTileSampler.LeaveSolid(); }
            profiler.RecordFrameDraw(1_000_000);
            var report = profiler.BuildReportAndReset(180, 60, false, "Color");
            var fields = FrameProfiler.CsvHeader.Split(',').Zip(report.CsvRow.Split(',')).ToDictionary(x => x.First, x => x.Second);
            Assert.Equal("3072", fields["solid_tiles_visited"]);
            int sampled = int.Parse(fields["solid_tiles_sampled"]);
            Assert.True(sampled > 0);
            Assert.Equal((2 * sampled).ToString(), fields["sampleBaseLight_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleDrawData_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleBasicGeometry_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleSlicedGeometry_n"]);
            Assert.Equal((2 * sampled).ToString(), fields["sampleNeighborLight_n"]);
            Assert.Equal(sampled.ToString(), fields["solid_sample_9slice_calls"]);
            Assert.Equal(sampled.ToString(), fields["solid_sample_4slice_calls"]);
            Assert.Equal(sampled.ToString(), fields["sampleSingleTile_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleScratch_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleLayer_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleSpecialCache_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleEffects_n"]);
            Assert.Equal(sampled.ToString(), fields["sampleExtraQueue_n"]);
            game.Drawing.ReturnEarly = true;
            SolidTileSampler.EnterSolid();
            try { for (int i = 0; i < 1024; i++) game.DrawTiles(true, true, -1); }
            finally { SolidTileSampler.LeaveSolid(); }
            Assert.False(profiler.IsPassActive(ProfilePass.SolidSingleTile));
            game.Drawing.ReturnEarly = false;
            game.Drawing.ThrowInTile = true;
            SolidTileSampler.EnterSolid();
            try
            {
                for (int i = 0; i < 512; i++)
                {
                    Assert.Throws<InvalidOperationException>(() => game.DrawTiles(true, true, -1));
                    Assert.False(profiler.IsPassActive(ProfilePass.SolidSingleTile));
                    Assert.False(profiler.IsPassActive(ProfilePass.SolidScratch));
                }
            }
            finally { SolidTileSampler.LeaveSolid(); game.Drawing.ThrowInTile = false; }
            TileDrawScratchHooks.Refresh(harmony, typeof(Terraria.Main).Assembly, settings, true, 3, false);
            SolidTileSampler.EnterSolid();
            try
            {
                for (int i = 0; i < 128; i++) game.DrawTiles(true, true, -1);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 4096; i++) game.DrawTiles(true, true, -1);
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            finally { SolidTileSampler.LeaveSolid(); }
            TileDrawScratchHooks.Refresh(harmony, typeof(Terraria.Main).Assembly, settings, true, 2, false);
            game.DrawTiles(true, true, -1);
            var trippy = game.Drawing.Items[0];
            game.DrawTiles(true, true, -1);
            Assert.NotSame(trippy, game.Drawing.Items[0]);

            settings.EnableTileScratch = false;
            TileDrawScratchHooks.Refresh(harmony, typeof(Terraria.Main).Assembly, settings, true, 3, false);
            Assert.False(TileDrawScratchHooks.Active);
        }
    }
}

// Deliberately small game-shaped fixture: exercise the real transpiler, constructor
// guard and draw finalizer without requiring Terraria/XNA or starting a game.
namespace Terraria.DataStructures
{
    public class TileDrawInfo
    {
        public object? tileCache;
        public int tileWidth;
        public float[] colorSlices = new float[9];
    }
}

namespace Terraria.GameContent.Drawing
{
    public class TileDrawing
    {
        public readonly List<Terraria.DataStructures.TileDrawInfo> Items = new();
        public bool AllClean = true;
        public bool ReturnEarly, ThrowInTile;
        private readonly Terraria.Graphics.TileBatch _batch = new();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Draw(float x, float y, int tileX, int tileY) => DrawSingleTile(x, y, tileX, tileY);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void DrawSingleTile(float x, float y, int tileX, int tileY)
        {
            var info = new Terraria.DataStructures.TileDrawInfo();
            if (ThrowInTile) throw new InvalidOperationException("original tile failure");
            if (ReturnEarly) return;
            AllClean &= info.tileCache == null && info.tileWidth == 0 && info.colorSlices[8] == 0;
            int light = Terraria.Lighting.GetColor(tileX, tileY);
            GetTileDrawData(tileX, tileY, ref info.tileWidth);
            GC.KeepAlive(GetTileDrawTexture());
            _batch.SetLayer(1, 0);
            CacheSpecialDraws_Part1();
            DrawTiles_GetLightOverride();
            DrawBasicTile(tileX, tileY, info);
            _batch.Draw();
            info.tileCache = this;
            info.tileWidth = 16;
            info.colorSlices[8] = 1;
            Items.Add(info);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GetTileDrawData(int x, int y, ref int width) { width = 16 + (Terraria.Lighting.GetColor(x, y) & 0); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private object GetTileDrawTexture() => this;
        [MethodImpl(MethodImplOptions.NoInlining)] private void CacheSpecialDraws_Part1() { }
        [MethodImpl(MethodImplOptions.NoInlining)] private void DrawTiles_GetLightOverride() { }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DrawBasicTile(int x, int y, Terraria.DataStructures.TileDrawInfo info) => DrawSingleTile_SlicedBlock(x, y, info);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DrawSingleTile_SlicedBlock(int x, int y, Terraria.DataStructures.TileDrawInfo info)
        {
            Terraria.Lighting.GetColor9Slice(x, y, ref info.colorSlices);
            Terraria.Lighting.GetColor4Slice(x, y, ref info.colorSlices);
        }
    }
}

namespace Terraria
{
    public static class Lighting
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int GetColor(int x, int y) => x + y;
        [MethodImpl(MethodImplOptions.NoInlining)] public static void GetColor9Slice(int x, int y, ref float[] values) { values[8] = x; }
        [MethodImpl(MethodImplOptions.NoInlining)] public static void GetColor4Slice(int x, int y, ref float[] values) { values[0] = y; }
    }

    public class Main
    {
        public readonly GameContent.Drawing.TileDrawing Drawing = new();
        public bool Throw, Flushed;
        public Main? Nested;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void DrawTiles(bool solid, bool forTargets, int layer)
        {
            Flushed = false;
            Drawing.Items.Clear();
            try
            {
                for (int i = 0; i < 3; i++) Drawing.Draw(0, 0, i, 0);
                Nested?.DrawTiles(solid, false, layer);
                if (Throw) throw new InvalidOperationException("draw failed");
            }
            finally { Flushed = true; }
        }
    }
}

namespace Terraria.Graphics
{
    public class TileBatch
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public void SetLayer(uint layer, byte pass) { }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Draw() { }
    }
}
