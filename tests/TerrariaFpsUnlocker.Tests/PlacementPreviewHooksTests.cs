using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class PlacementPreviewHooksTests : IDisposable
{
    private readonly Harmony _harmony = new("test.placement-preview." + Guid.NewGuid().ToString("N"));

    public PlacementPreviewHooksTests()
    {
        PlacementPreviewHooks.ResetForTests();
        FakeMain.Reset();
        FakeTileObject.Reset();
        FakeCaptureManager.Instance = new FakeCaptureManager { Active = false };
    }

    public void Dispose()
    {
        _harmony.UnpatchAll(_harmony.Id);
        PlacementPreviewHooks.ResetForTests();
    }

    [Fact]
    public void SuppressesBakedRenderTargetPreview_AndDrawsLiveInDoDrawTilesSolid()
    {
        PlacementPreviewHooks.Install(_harmony, typeof(FakeMain), typeof(FakeTileObject), typeof(FakeCaptureManager));
        Assert.True(PlacementPreviewHooks.Installed);
        Assert.False(PlacementPreviewHooks.Faulted);

        // Simulate baked tileTarget/tile2Target draws (Main.drawToScreen == false) across multiple scroll strips / slices
        FakeMain.drawToScreen = false;
        FakeTileObject.objectPreview.Active = true;
        FakeTileObject.objectPreview.Type = 4; // Torch
        FakeMain.Camera.UnscaledPosition = new FakeVec2(128f, 256f);

        FakeTileObject.DrawPreview(FakeMain.spriteBatch, FakeTileObject.objectPreview, new FakeVec2(0f, 0f), 0.85f);
        FakeTileObject.DrawPreview(FakeMain.spriteBatch, FakeTileObject.objectPreview, new FakeVec2(16f, 0f), 0.85f);

        Assert.Equal(0, FakeTileObject.DrawCalls);
        Assert.Equal(2, PlacementPreviewHooks.SuppressedBakedDraws);

        // Now simulate live frame composite: DoDraw_Tiles_Solid should draw the preview once live
        FakeMain.instance.DoDraw_Tiles_Solid();

        Assert.Equal(1, FakeTileObject.DrawCalls);
        Assert.Equal(1, PlacementPreviewHooks.LiveDraws);
        Assert.Equal(4, FakeMain.instance.LastLoadedTileType);
        Assert.Equal(128f, FakeTileObject.LastPos.X);
        Assert.Equal(256f, FakeTileObject.LastPos.Y);
        Assert.Equal(0.85f, FakeTileObject.LastOpacity, precision: 4);
        Assert.Equal(1, FakeMain.spriteBatch.BeginCalls);
        Assert.Equal(1, FakeMain.spriteBatch.EndCalls);
        Assert.False(FakeMain.spriteBatch.IsOpen);
    }

    [Fact]
    public void DrawToScreenMode_AllowsDirectPreviewAndDoesNotDoubleDraw()
    {
        PlacementPreviewHooks.Install(_harmony, typeof(FakeMain), typeof(FakeTileObject), typeof(FakeCaptureManager));
        Assert.True(PlacementPreviewHooks.Installed);

        FakeMain.drawToScreen = true;
        FakeTileObject.objectPreview.Active = true;

        // Direct DrawTiles call during drawToScreen=true should run DrawPreview normally
        FakeTileObject.DrawPreview(FakeMain.spriteBatch, FakeTileObject.objectPreview, new FakeVec2(32f, 64f), 1.0f);
        Assert.Equal(1, FakeTileObject.DrawCalls);
        Assert.Equal(0, PlacementPreviewHooks.SuppressedBakedDraws);

        // DoDraw_Tiles_Solid postfix should NOT draw a second time when drawToScreen=true
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.Equal(1, FakeTileObject.DrawCalls);
        Assert.Equal(0, PlacementPreviewHooks.LiveDraws);
    }

    [Fact]
    public void SkipsLiveDrawWhenInactiveOrHiddenOrCapturing_WithZeroSpriteBatchWork()
    {
        PlacementPreviewHooks.Install(_harmony, typeof(FakeMain), typeof(FakeTileObject), typeof(FakeCaptureManager));
        Assert.True(PlacementPreviewHooks.Installed);

        FakeMain.drawToScreen = false;

        // Inactive preview
        FakeTileObject.objectPreview.Active = false;
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.Equal(0, FakeMain.spriteBatch.BeginCalls);

        // Disabled setting
        FakeTileObject.objectPreview.Active = true;
        FakeMain.placementPreview = false;
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.Equal(0, FakeMain.spriteBatch.BeginCalls);
        FakeMain.placementPreview = true;

        // Cursor icon disabled
        FakeMain.LocalPlayer.cursorItemIconEnabled = false;
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.Equal(0, FakeMain.spriteBatch.BeginCalls);
        FakeMain.LocalPlayer.cursorItemIconEnabled = true;

        // Capture mode active
        FakeCaptureManager.Instance.Active = true;
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.Equal(0, FakeMain.spriteBatch.BeginCalls);
        FakeCaptureManager.Instance.Active = false;

        // Zero opacity
        FakeMain.LocalPlayer.Opacity = 0f;
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.Equal(0, FakeMain.spriteBatch.BeginCalls);
    }

    [Fact]
    public void RuntimeExceptionInLiveDraw_ClosesSpriteBatchAndFallsBackToVanilla()
    {
        PlacementPreviewHooks.Install(_harmony, typeof(FakeMain), typeof(FakeTileObject), typeof(FakeCaptureManager));
        Assert.True(PlacementPreviewHooks.Installed);

        FakeMain.drawToScreen = false;
        FakeTileObject.objectPreview.Active = true;
        FakeTileObject.ThrowOnDraw = true;

        // Live draw catches exception, closes SpriteBatch cleanly via finally, and marks faulted
        FakeMain.instance.DoDraw_Tiles_Solid();
        Assert.True(PlacementPreviewHooks.Faulted);
        Assert.Equal(1, FakeMain.spriteBatch.BeginCalls);
        Assert.Equal(1, FakeMain.spriteBatch.EndCalls);
        Assert.False(FakeMain.spriteBatch.IsOpen);

        // After faulting, baked DrawPreview calls are no longer suppressed (clean vanilla fallback)
        FakeTileObject.ThrowOnDraw = false;
        FakeTileObject.DrawPreview(FakeMain.spriteBatch, FakeTileObject.objectPreview, new FakeVec2(10f, 20f), 0.5f);
        Assert.Equal(1, FakeTileObject.DrawCalls);
    }

    // --- Minimal fixture types mirroring Terraria 1.4.6.2 members ---

    private struct FakeVec2
    {
        public float X;
        public float Y;
        public FakeVec2(float x, float y) { X = x; Y = y; }
    }

    private enum FakeSortMode { Deferred = 0 }
    private sealed class FakeBlendState { public static readonly FakeBlendState AlphaBlend = new(); }
    private sealed class FakeSamplerState { public static readonly FakeSamplerState PointClamp = new(); }
    private sealed class FakeDepthStencilState { public static readonly FakeDepthStencilState None = new(); }
    private sealed class FakeRasterizerState { public static readonly FakeRasterizerState CullCounterClockwise = new(); }
    private sealed class FakeEffect { }
    private struct FakeMatrix { }

    private sealed class FakeSpriteBatch
    {
        public int BeginCalls;
        public int EndCalls;
        public bool IsOpen;

        public void Begin(
            FakeSortMode sortMode,
            FakeBlendState blendState,
            FakeSamplerState samplerState,
            FakeDepthStencilState depthStencilState,
            FakeRasterizerState rasterizerState,
            FakeEffect effect,
            FakeMatrix transform)
        {
            BeginCalls++;
            IsOpen = true;
        }

        public void End()
        {
            EndCalls++;
            IsOpen = false;
        }
    }

    private sealed class FakePreviewData
    {
        public bool Active { get; set; }
        public short Type { get; set; }
    }

    private sealed class FakeCamera
    {
        public FakeVec2 UnscaledPosition { get; set; }
    }

    private sealed class FakePlayer
    {
        public bool cursorItemIconEnabled = true;
        public float Opacity = 0.85f;
        public float GetPlacementPreviewOpacity() => Opacity;
    }

    private sealed class FakeCaptureManager
    {
        public static FakeCaptureManager Instance = new();
        public bool Active { get; set; }
    }

    private sealed class FakeMain
    {
        public static FakeMain instance = new();
        public static bool drawToScreen;
        public static bool placementPreview = true;
        public static FakeSpriteBatch spriteBatch = new();
        public static FakeCamera Camera = new();
        public static FakeRasterizerState Rasterizer = FakeRasterizerState.CullCounterClockwise;
        public static FakePlayer LocalPlayer { get; set; } = new();
        public static FakeSamplerState DefaultSamplerState => FakeSamplerState.PointClamp;
        public static FakeMatrix Transform => default;

        public int LastLoadedTileType = -1;

        public void LoadTiles(int type) => LastLoadedTileType = type;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void DoDraw_Tiles_Solid()
        {
        }

        public static void Reset()
        {
            instance = new FakeMain();
            drawToScreen = false;
            placementPreview = true;
            spriteBatch = new FakeSpriteBatch();
            Camera = new FakeCamera();
            LocalPlayer = new FakePlayer();
        }
    }

    private static class FakeTileObject
    {
        public static FakePreviewData objectPreview = new();
        public static int DrawCalls;
        public static FakeVec2 LastPos;
        public static float LastOpacity;
        public static bool ThrowOnDraw;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void DrawPreview(FakeSpriteBatch sb, FakePreviewData op, FakeVec2 position, float opacity)
        {
            if (ThrowOnDraw) throw new InvalidOperationException("Simulated draw error");
            DrawCalls++;
            LastPos = position;
            LastOpacity = opacity;
        }

        public static void Reset()
        {
            objectPreview = new FakePreviewData();
            DrawCalls = 0;
            LastPos = default;
            LastOpacity = 0f;
            ThrowOnDraw = false;
        }
    }
}
