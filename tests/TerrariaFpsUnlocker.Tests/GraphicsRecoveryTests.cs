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

    [Fact]
    public void LayerFailureAllowsTerrariaToRestoreStateBeforeRethrow()
    {
        var scope = new LayerDraw();
        var error = new NotSupportedException("Reach");
        bool bound = false;
        void Update(object layer, Action draw)
        {
            bound = true;
            draw();
            bound = false;
        }
        Assert.Same(error, Assert.Throws<NotSupportedException>(() =>
            scope.Run(Update, this, () => throw error)));
        Assert.False(bound);
        scope.Run(Update, this, () => Assert.True(bound));
        Assert.False(bound);
    }

    [Fact]
    public void SuccessfulLayerCallbacksAllocateNothing()
    {
        var scope = new LayerDraw();
        Action<object, Action> update = (_, draw) => draw();
        Action pass = () => { };
        scope.Run(update, this, pass);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) scope.Run(update, this, pass);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private sealed class Texture(int width, int height)
    {
        public int Width => width;
        public int Height => height;
    }
    private sealed class Sampler(string address)
    {
        public string AddressU => address;
        public string AddressV => address;
    }
    private sealed class Slots
    {
        public readonly int _maxTextures = 5;
        private readonly object?[] _slots = new object?[5];
        public object? this[int index] { get => _slots[index]; set => _slots[index] = value; }
    }
    private enum Status { Normal, Lost }
    private sealed class Device
    {
        public Status GraphicsDeviceStatus { get; set; }
        public Device Adapter => this;
        public Device[] SupportedDisplayModes => new[] { this };
        public Device PresentationParameters => this;
        public Device Viewport => this;
        public bool IsFullScreen { get; set; }
        public int BackBufferWidth => 1920;
        public int BackBufferHeight => 1080;
        public int Width => BackBufferWidth;
        public int Height => BackBufferHeight;
        public string GraphicsProfile => "Reach";
        public Slots SamplerStates { get; } = new();
        public Slots Textures { get; } = new();
        public object? Target;
        public bool FailRestore;
        public void SetRenderTarget(object? target)
        {
            if (FailRestore) throw new InvalidOperationException();
            Target = target;
        }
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
        public static int screenBorderlessPendingResizes;
        public static (int, int) Resolution;
        public static void SetResolution(int width, int height) => Resolution = (width, height);
        public static Batch spriteBatch = new();
        public Device GraphicsDevice { get; } = new();
        public bool IsActive { get; set; } = true;
        public int Drawn, Presented, Prepared;
        public bool StaleAtPaint;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void EndDraw()
        {
            if (GraphicsDevice.Target != null) throw new InvalidOperationException("Present with target");
            Presented++;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RenderToTargets()
        {
            if (!GraphicsDeviceHooks.CanRedraw()) return;
            GraphicsDeviceHooks.MarkRendered();
            if (GraphicsDeviceHooks.BatchOpen) GraphicsDeviceHooks.Abort();
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void DoDraw()
        {
            Prepared++;
            StaleAtPaint = GraphicsDevice.Textures[0] != null || GraphicsDevice.Textures[1] != null;
            RenderToTargets();
            Drawn++;
        }
    }

    [Theory]
    [InlineData(true, 1920, 1080, true)]
    [InlineData(true, 1920, 1200, false)]
    [InlineData(false, 1550, 900, true)]
    public void LaunchResolutionOverridesSavedModeOnlyWhenSupported(bool fullscreen, int width, int height, bool supported)
    {
        var game = new Game();
        game.GraphicsDevice.IsFullScreen = fullscreen;
        Game.Resolution = (1680, 1050);
        Game.screenBorderlessPendingResizes = 1;
        GraphicsDeviceHooks.ApplyResolution(game, width, height);
        Assert.Equal(supported ? (width, height) : (1680, 1050), Game.Resolution);
        Assert.Equal(fullscreen ? 1 : 0, Game.screenBorderlessPendingResizes);
    }

    [Fact]
    public void PatchedDrawExitsBeforeNextBeginAndDoesNotEndForeignBatch()
    {
        var game = Game.instance;
        GraphicsDeviceHooks.DrawSettings = new RuntimeSettings { EnableRtStagger = true };
        Assert.True(GraphicsDeviceHooks.Install(new Harmony("test.graphics.recovery"), typeof(Game)));
        GraphicsDeviceHooks.BeginFrame();
        game.IsActive = false;
        Assert.True(GraphicsDeviceHooks.CanRedraw()); // healthy windowed rendering
        GraphicsDeviceHooks.BeginFrame();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) GraphicsDeviceHooks.BeginFrame();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        game.GraphicsDevice.IsFullScreen = true;
        game.GraphicsDevice.StartReset();
        Assert.Contains("fullscreen=True", GraphicsDeviceHooks.Context());
        Assert.Contains("focused=False", GraphicsDeviceHooks.Context());
        Assert.Contains("resetting=True", GraphicsDeviceHooks.Context());
        Assert.False(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.FinishReset();
        Assert.True(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.GraphicsDeviceStatus = Status.Lost;
        game.GraphicsDevice.Lose();
        Assert.False(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.GraphicsDeviceStatus = Status.Normal;
        var device = game.GraphicsDevice;
        for (int i = 0; i < 5; i++)
        {
            device.Textures[i] = new Texture(i == 2 ? 256 : 300, 256);
            device.SamplerStates[i] = new Sampler(i == 3 ? "Clamp" : "Wrap");
        }
        var wrap = device.SamplerStates[4];
        for (int i = 0; i < 3; ++i)
        {
            GraphicsDeviceHooks.BeginFrame();
            game.DoDraw();
            game.EndDraw();
        }
        Assert.Equal(0, game.Presented);
        Assert.Equal(0, game.Drawn);
        Assert.True(GraphicsDeviceHooks.Recovery.Stale);
        game.IsActive = true;
        GraphicsDeviceHooks.BeginFrame();
        Assert.Equal(0, game.Prepared);
        Assert.NotNull(device.Textures[1]);
        game.DoDraw();
        Assert.False(game.StaleAtPaint);
        Assert.True(GraphicsDeviceHooks.Recovery.BeginRecovery());
        Assert.Null(device.Textures[0]);
        Assert.Null(device.Textures[1]);
        Assert.NotNull(device.Textures[2]); // power-of-two wrap
        Assert.NotNull(device.Textures[3]); // non-power-of-two clamp
        Assert.Null(device.Textures[4]);
        Assert.Same(wrap, device.SamplerStates[4]);
        game.Drawn = 0;
        GraphicsDeviceHooks.BeginFrame();
        device.Target = new object();
        Game.spriteBatch.inBeginEndPair = true;
        game.DoDraw();
        game.EndDraw();
        Assert.Null(device.Target);
        Assert.Equal(0, game.Presented);
        device.Target = new object();
        device.FailRestore = true;
        GraphicsDeviceHooks.BeginFrame();
        game.DoDraw();
        game.EndDraw();
        Assert.NotNull(device.Target);
        Assert.Equal(0, game.Presented);
        device.FailRestore = false;
        device.Target = null;
        Assert.True(Game.spriteBatch.inBeginEndPair);
        Assert.Equal(0, game.Drawn);
        Game.spriteBatch.inBeginEndPair = false;
        GraphicsDeviceHooks.BeginFrame();
        game.DoDraw();
        game.EndDraw();
        Assert.Equal(1, game.Presented);
        Assert.Equal(1, game.Drawn);
        GraphicsDeviceHooks.Recovery.Rebuilt();
        Assert.False(GraphicsDeviceHooks.Recovery.CompleteFrame());
        Assert.True(GraphicsDeviceHooks.Recovery.CompleteFrame());
        game.IsActive = false;
        GraphicsDeviceHooks.BeginFrame();
        game.DoDraw(); // fullscreen focus loss even without a reset callback
        game.EndDraw();
        Assert.True(GraphicsDeviceHooks.Recovery.Stale);
        Assert.Equal(1, game.Presented);
        game.GraphicsDevice.Dispose();
        Assert.False(GraphicsDeviceHooks.Ready);
        Game.instance = new Game();
        GraphicsDeviceHooks.BeginFrame();
        Assert.True(GraphicsDeviceHooks.Ready);
        game.GraphicsDevice.StartReset(); // retired device must not overwrite current diagnostics
        Assert.Contains("fullscreen=False", GraphicsDeviceHooks.Context());
        Assert.Contains("focused=True", GraphicsDeviceHooks.Context());
        Assert.Contains("resetting=False", GraphicsDeviceHooks.Context());
        Assert.True(GraphicsDeviceHooks.Ready);
    }
}
