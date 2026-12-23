using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class GraphicsRecoveryTests
{
    [Fact]
    public void ReplacementAtSameSizeInvalidatesOnceAndRequiresTwoCompletedFrames()
    {
        var r = new GraphicsRecoveryController();
        var layer = new object();
        r.ObserveLayer(layer);
        r.ObserveLayer(layer);
        Assert.False(r.BeginRecovery());
        r.ObserveLayer(new object());
        Assert.True(r.Stale);
        Assert.True(r.BeginRecovery());
        Assert.False(r.BeginRecovery());
        Assert.True(r.Rebuilding);
        Assert.False(r.CompleteFrame());
        r.Rebuilt();
        Assert.False(r.CompleteFrame());
        Assert.True(r.CompleteFrame());
        Assert.False(r.Validating);
    }

    [Fact]
    public void ResetDuringValidationCancelsOldWorkAndCoalescesSignals()
    {
        var r = new GraphicsRecoveryController();
        r.Invalidate();
        Assert.True(r.BeginRecovery());
        r.Rebuilt();
        Assert.False(r.CompleteFrame());
        r.DeviceChanged(true);
        Assert.False(r.CompleteFrame());
        Assert.False(r.BeginRecovery());
        r.DeviceChanged(false);
        r.Invalidate();
        Assert.True(r.BeginRecovery());
        Assert.False(r.BeginRecovery());
        r.Rebuilt();
        Assert.False(r.CompleteFrame());
        Assert.True(r.CompleteFrame());
    }

    [Fact]
    public void RepeatedFaultDoesNotLoopOnFailedRebuild()
    {
        var r = new GraphicsRecoveryController();
        r.Failed();
        Assert.False(r.Disabled);
        Assert.True(r.BeginRecovery());
        r.Failed();
        Assert.True(r.Disabled);
        Assert.False(r.BeginRecovery());
        Assert.False(r.Rebuilding);
    }

    [Fact]
    public void IsolatedFaultAfterSuccessfulRecoveryDoesNotDisableScheduling()
    {
        var r = new GraphicsRecoveryController();
        r.Failed();
        Assert.True(r.BeginRecovery());
        r.Rebuilt();
        Assert.False(r.CompleteFrame());
        Assert.True(r.CompleteFrame());
        r.Failed();
        Assert.False(r.Disabled);
    }

    [Fact]
    public void StableFramesAllocateNothing()
    {
        var r = new GraphicsRecoveryController();
        var layer = new object();
        RunFrames(r, layer); // Warm the same loop before measuring (including tiered JIT).
        long before = GC.GetAllocatedBytesForCurrentThread();
        RunFrames(r, layer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunFrames(GraphicsRecoveryController r, object layer)
    {
        for (int i = 0; i < 10000; ++i)
        {
            r.ObserveLayer(layer);
            r.BeginRecovery();
            r.CompleteFrame();
        }
    }

    private enum Status { Normal, Lost }
    private sealed class Device
    {
        public Status GraphicsDeviceStatus { get; set; }
        public bool IsDisposed => false;
        public event EventHandler<EventArgs>? DeviceResetting, DeviceReset, DeviceLost, Disposing;
        public void StartReset() => DeviceResetting?.Invoke(this, EventArgs.Empty);
        public void FinishReset() => DeviceReset?.Invoke(this, EventArgs.Empty);
        public void Lose() => DeviceLost?.Invoke(this, EventArgs.Empty);
        public void Dispose() => Disposing?.Invoke(this, EventArgs.Empty);
    }
    private sealed class Batch { public bool inBeginEndPair; }
    private sealed class Game
    {
        public static Game instance = new();
        public static Batch spriteBatch = new();
        public Device GraphicsDevice { get; } = new();
        public int Drawn;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RenderToTargets() { if (GraphicsDeviceHooks.BatchOpen) GraphicsDeviceHooks.Abort(); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void DoDraw() { RenderToTargets(); Drawn++; }
    }

    [Fact]
    public void PatchedDrawExitsBeforeNextBeginAndDoesNotEndForeignBatch()
    {
        var game = Game.instance;
        Assert.True(GraphicsDeviceHooks.Install(new Harmony("test.graphics.recovery"), typeof(Game)));
        GraphicsDeviceHooks.BeginFrame();
        game.GraphicsDevice.StartReset();
        Assert.False(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.FinishReset();
        Assert.True(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.GraphicsDeviceStatus = Status.Lost;
        game.GraphicsDevice.Lose();
        Assert.False(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.GraphicsDeviceStatus = Status.Normal;
        Game.spriteBatch.inBeginEndPair = true;
        game.DoDraw();
        Assert.True(Game.spriteBatch.inBeginEndPair);
        Assert.Equal(0, game.Drawn);
        Game.spriteBatch.inBeginEndPair = false;
        GraphicsDeviceHooks.BeginFrame();
        game.DoDraw();
        Assert.Equal(1, game.Drawn);
        game.GraphicsDevice.Dispose();
        Assert.False(GraphicsDeviceHooks.Ready);
        Game.instance = new Game();
        GraphicsDeviceHooks.BeginFrame();
        Assert.True(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.StartReset();
        Assert.True(GraphicsDeviceHooks.Ready);
    }
}
