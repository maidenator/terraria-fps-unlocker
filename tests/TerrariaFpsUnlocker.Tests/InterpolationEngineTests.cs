using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class InterpolationEngineTests
{
    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(-0.5f, -0.5f)]
    [InlineData(1f, 1f)]
    [InlineData(-1f, -1f)]
    [InlineData(1.5f, -0.5f)] // 3π/2 wraps to -π/2
    [InlineData(-1.5f, 0.5f)] // -3π/2 wraps to π/2
    [InlineData(2.5f, 0.5f)] // 5π/2 wraps to π/2
    [InlineData(-2.5f, -0.5f)] // -5π/2 wraps to -π/2
    [InlineData(1.9f, -0.1f)] // just past π wraps to a small negative angle
    [InlineData(-1.9f, 0.1f)] // just past -π wraps to a small positive angle
    public void WrapAngle_NormalizesToPrincipalRange(float input, float expected)
    {
        float actual = InterpolationEngine.WrapAngle(input * MathF.PI);

        Assert.InRange(actual, -MathF.PI - 1e-4f, MathF.PI + 1e-4f);
        Assert.Equal(expected * MathF.PI, actual, 4);
    }

    [Fact]
    public void WrapAngle_KeepsBoundaryAngles()
    {
        Assert.Equal(MathF.PI, InterpolationEngine.WrapAngle(MathF.PI), 4);
        Assert.Equal(-MathF.PI, InterpolationEngine.WrapAngle(-MathF.PI), 4);
    }

    [Fact]
    public void Player_NormalMotion_StillInterpolates()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.position = new FakeVector { X = 100f, Y = 200f };

        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        player.position = new FakeVector { X = 110f, Y = 220f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);

        Assert.Equal(105f, player.position.X, 3);
        Assert.Equal(210f, player.position.Y, 3);

        engine.PostDraw();
        Assert.Equal(110f, player.position.X, 3);
        Assert.Equal(220f, player.position.Y, 3);
    }

    [Fact]
    public void Player_MountTransition_SnapsPositionAndGfxOffY()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.position = new FakeVector { X = 100f, Y = 200f };
        player.gfxOffY = 0f;

        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        // Establish a normal previous/current sample before mounting.
        player.position = new FakeVector { X = 110f, Y = 200f };
        engine.PreDraw(0f, tickRan: true, continuous: true, settings);
        engine.PostDraw();

        // Mounting changes height/type and shifts position.Y while keeping feet fixed.
        player.mount.Active = true;
        player.mount.Type = 3;
        player.height = 62;
        player.position = new FakeVector { X = 120f, Y = 180f };
        player.gfxOffY = 4f;

        engine.PreDraw(0.25f, tickRan: true, continuous: true, settings);

        Assert.Equal(120f, player.position.X, 3);
        Assert.Equal(180f, player.position.Y, 3);
        Assert.Equal(4f, player.gfxOffY, 3);

        engine.PostDraw();

        // The following tick resumes normal interpolation from the snapped sample.
        player.position = new FakeVector { X = 130f, Y = 180f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);
        Assert.Equal(125f, player.position.X, 3);
        Assert.Equal(180f, player.position.Y, 3);
        engine.PostDraw();
    }

    [Fact]
    public void Player_DismountAndMountSwitch_SnapPosition()
    {
        var (engine, player, settings) = CreateBoundEngine();

        // Start already mounted.
        player.mount.Active = true;
        player.mount.Type = 6;
        player.height = 62;
        player.position = new FakeVector { X = 100f, Y = 180f };
        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        // Dismounting restores height and shifts position.Y down while keeping feet fixed.
        player.mount.Active = false;
        player.mount.Type = -1;
        player.height = 42;
        player.position = new FakeVector { X = 110f, Y = 200f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);
        Assert.Equal(110f, player.position.X, 3);
        Assert.Equal(200f, player.position.Y, 3);
        engine.PostDraw();

        // Switching directly between mounts changes mount type/height while Active stays true.
        player.mount.Active = true;
        player.mount.Type = 1;
        player.height = 62;
        player.position = new FakeVector { X = 100f, Y = 180f };
        engine.PreDraw(0f, tickRan: true, continuous: true, settings);
        engine.PostDraw();

        player.mount.Type = 2;
        player.height = 68;
        player.position = new FakeVector { X = 120f, Y = 174f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);
        Assert.Equal(120f, player.position.X, 3);
        Assert.Equal(174f, player.position.Y, 3);
        engine.PostDraw();
    }

    [Fact]
    public void PlayerSwing_MountTransition_DropsSmoothedSwingSample()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.position = new FakeVector { X = 100f, Y = 200f };
        player.itemAnimation = 10;
        player.itemLocation = new FakeVector { X = 0f, Y = 0f };

        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        player.itemAnimation = 9;
        player.itemLocation = new FakeVector { X = 10f, Y = 0f };
        engine.PreDraw(0f, tickRan: true, continuous: true, settings);
        engine.PostDraw();

        player.mount.Active = true;
        player.mount.Type = 4;
        player.height = 60;
        player.position = new FakeVector { X = 100f, Y = 182f };
        player.itemAnimation = 8;
        player.itemLocation = new FakeVector { X = 30f, Y = 0f };

        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);

        Assert.Equal(30f, player.itemLocation.X, 3);
        Assert.Equal(0f, player.itemLocation.Y, 3);
        engine.PostDraw();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 0)]
    [InlineData(10, 9)]
    public void HeldItem_IdleAndSwingBoundaries_FollowPlayerBetweenTicks(int firstAnimation, int nextAnimation)
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.position = new FakeVector { X = 100, Y = 200 };
        player.itemLocation = new FakeVector { X = 112, Y = 216 };
        player.itemRotation = 0.1f;
        player.itemAnimation = firstAnimation;
        engine.PreDraw(0, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        player.position = new FakeVector { X = 110, Y = 220 };
        player.itemLocation = new FakeVector { X = 122, Y = 236 };
        player.itemRotation = 0.5f;
        player.itemAnimation = nextAnimation;
        engine.PreDraw(0.25f, tickRan: true, continuous: true, settings);
        Assert.Equal(12, player.itemLocation.X - player.position.X, 3);
        Assert.Equal(16, player.itemLocation.Y - player.position.Y, 3);
        Assert.Equal(114.5f, player.itemLocation.X, 3);
        Assert.Equal(0.2f, player.itemRotation, 3);
        engine.PostDraw();
        Assert.Equal(122, player.itemLocation.X, 3);
        Assert.Equal(236, player.itemLocation.Y, 3);
        Assert.Equal(0.5f, player.itemRotation, 3);

        engine.PreDraw(0.75f, tickRan: false, continuous: true, settings);
        Assert.Equal(119.5f, player.itemLocation.X, 3);
        Assert.Equal(12, player.itemLocation.X - player.position.X, 3);
        Assert.Equal(0.4f, player.itemRotation, 3);
        engine.PostDraw();
    }

    [Fact]
    public void HeldItem_ItemSwitchAndFacingChange_SnapAndThenResume()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.itemLocation.X = 10;
        engine.PreDraw(0, true, false, settings); engine.PostDraw();
        player.HeldItem = new FakeItem { type = 99 };
        player.itemLocation.X = 30;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(30, player.itemLocation.X, 3); engine.PostDraw();
        player.itemLocation.X = 40;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(35, player.itemLocation.X, 3); engine.PostDraw();
        player.direction = -1; player.itemLocation.X = -20;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(-20, player.itemLocation.X, 3); engine.PostDraw();
    }

    [Fact]
    public void HeldItem_DrawSideChanges_ArePreservedAndInvalidateHistory()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.itemLocation.X = 10;
        engine.PreDraw(0, true, false, settings); engine.PostDraw();
        player.itemLocation.X = 20;
        engine.PreDraw(0.5f, true, true, settings);
        player.itemLocation.X = 50; player.itemRotation = 1;
        engine.PostDraw();
        Assert.Equal(50, player.itemLocation.X, 3);
        Assert.Equal(1, player.itemRotation, 3);
        player.itemLocation.X = 60;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(60, player.itemLocation.X, 3); engine.PostDraw();
    }

    [Fact]
    public void HeldItem_EmptySlotAndReplacementPlayer_DoNotReuseOldPose()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.itemLocation.X = 10;
        engine.PreDraw(0, true, false, settings); engine.PostDraw();
        player.HeldItem.type = 0; player.itemLocation.X = 20;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(20, player.itemLocation.X, 3); engine.PostDraw();
        player.HeldItem.type = 8; player.itemLocation.X = 30;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(30, player.itemLocation.X, 3); engine.PostDraw();
        var replacement = new FakePlayer { itemLocation = new FakeVector { X = 50 } };
        FakeMain.player[0] = replacement;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(50, replacement.itemLocation.X, 3); engine.PostDraw();
    }

    [Fact]
    public void HeldItem_TeleportDiscontinuityAndRotationWrap_RemainSafe()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.itemLocation.X = 10; player.itemRotation = MathF.PI - 0.1f;
        engine.PreDraw(0, true, false, settings); engine.PostDraw();
        player.itemLocation.X = 20; player.itemRotation = -MathF.PI + 0.1f;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(MathF.PI, player.itemRotation, 3); engine.PostDraw();
        player.itemLocation.X = 600;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(600, player.itemLocation.X, 3); engine.PostDraw();
        player.itemLocation.X = 620;
        engine.PreDraw(0.5f, true, false, settings);
        Assert.Equal(620, player.itemLocation.X, 3); engine.PostDraw();
    }

    [Fact]
    public void HeldItem_WarmedDrawAndRestore_DoNotAllocate()
    {
        var (engine, player, settings) = CreateBoundEngine();
        for (int i = 0; i < 128; i++) Draw();
        AllocationTestHelper.AssertZeroAllocations(() =>
        {
            for (int i = 0; i < 4096; i++) Draw();
        });
        void Draw()
        {
            player.position.X += 1; player.itemLocation.X += 1;
            engine.PreDraw(0.5f, true, true, settings); engine.PostDraw();
        }
    }

    [Fact]
    public void HeldItem_BetweenTickSwitchAndDrawSideSwap_DoNotRestoreOldPose()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.itemLocation.X = 10;
        engine.PreDraw(0, true, false, settings); engine.PostDraw();
        player.itemLocation.X = 20;
        engine.PreDraw(0.5f, true, true, settings); engine.PostDraw();
        player.HeldItem = new FakeItem { type = 99 }; player.itemLocation.X = 50;
        engine.PreDraw(0.75f, false, true, settings);
        Assert.Equal(50, player.itemLocation.X, 3); engine.PostDraw();
        player.itemLocation.X = 60;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(60, player.itemLocation.X, 3); engine.PostDraw();
        player.itemLocation.X = 70;
        engine.PreDraw(0.5f, true, true, settings);
        float drawn = player.itemLocation.X;
        player.HeldItem = new FakeItem { type = 100 };
        engine.PostDraw();
        Assert.Equal(drawn, player.itemLocation.X, 3);
    }

    [Fact]
    public void HeldItem_NullItemAndDisabledSmoothing_LeaveNativeState()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.HeldItem = null!; player.itemLocation.X = 10;
        engine.PreDraw(0, true, false, settings); engine.PostDraw();
        player.HeldItem = new FakeItem(); player.itemLocation.X = 20;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(20, player.itemLocation.X, 3); engine.PostDraw();
        settings.InterpolateEntities = false;
        player.itemLocation.X = 40;
        engine.PreDraw(0.5f, true, true, settings);
        Assert.Equal(40, player.itemLocation.X, 3); engine.PostDraw();
    }

    [Fact]
    public void CameraPan_InterpolatesBetweenTicksAndRestores()
    {
        var (engine, _, settings) = CreateBoundEngine();
        FakeMain.CurrentPan = new FakeVector { X = 0f, Y = 0f };

        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        // Scope pan advances 24 px in this tick.
        FakeMain.CurrentPan = new FakeVector { X = 24f, Y = 8f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);

        Assert.Equal(12f, FakeMain.CurrentPan.X, 3);
        Assert.Equal(4f, FakeMain.CurrentPan.Y, 3);

        engine.PostDraw();
        Assert.Equal(24f, FakeMain.CurrentPan.X, 3);
        Assert.Equal(8f, FakeMain.CurrentPan.Y, 3);

        // Mid-tick render frames use the stored samples without a new tick.
        engine.PreDraw(1f, tickRan: false, continuous: true, settings);
        Assert.Equal(24f, FakeMain.CurrentPan.X, 3);
        Assert.Equal(8f, FakeMain.CurrentPan.Y, 3);
        engine.PostDraw();
    }

    [Fact]
    public void CameraPan_LargeJumpOrCameraTransition_Snaps()
    {
        var (engine, _, settings) = CreateBoundEngine();
        FakeMain.CurrentPan = new FakeVector { X = 0f, Y = 0f };
        FakeMain.cameraLerp = 0f;

        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        // Teleport-sized pan jump snaps immediately.
        FakeMain.CurrentPan = new FakeVector { X = 600f, Y = 0f };
        engine.PreDraw(0.25f, tickRan: true, continuous: true, settings);
        Assert.Equal(600f, FakeMain.CurrentPan.X, 3);
        engine.PostDraw();

        // An active camera transition also snapshots instead of smoothing the pan.
        FakeMain.cameraLerp = 0.5f;
        FakeMain.CurrentPan = new FakeVector { X = 620f, Y = 0f };
        engine.PreDraw(0.25f, tickRan: true, continuous: true, settings);
        Assert.Equal(620f, FakeMain.CurrentPan.X, 3);
        engine.PostDraw();
    }

    [Fact]
    public void CachedDust_AdvancesEvenly_WhenTickPhaseVaries()
    {
        var dust = new FakeDust();
        FakeMain.dust = new[] { dust };
        try
        {
            var (engine, player, settings) = CreateBoundEngine();
            engine.PreDraw(0f, tickRan: true, continuous: false, settings);
            engine.PostDraw();

            // The first frame after a tick lands at a different fraction each time at e.g. 144 FPS.
            float[] phases = { 0.05f, 0.45f, 0.20f, 0.60f, 0.35f };
            var cachedX = new List<float>();
            for (int tick = 1; tick <= phases.Length; tick++)
            {
                dust.position.X = tick * 10f;
                player.position.X = tick * 10f;
                float t = phases[tick - 1];
                engine.PreDraw(t, true, true, settings, skipDust: false, dustT: DustCachePolicy.DrawFraction(t, drawIsCached: true));
                cachedX.Add(dust.position.X);
                Assert.Equal((tick - 1 + t) * 10f, player.position.X, 3); // Entities keep the live fraction.
                engine.PostDraw();
                Assert.Equal(tick * 10f, dust.position.X, 3);
            }

            for (int i = 1; i < cachedX.Count; i++)
                Assert.Equal(10f, cachedX[i] - cachedX[i - 1], 3);
        }
        finally { FakeMain.dust = Array.Empty<FakeDust>(); }
    }

    [Fact]
    public void UncachedDust_KeepsLiveFraction()
    {
        Assert.Equal(0.3f, DustCachePolicy.DrawFraction(0.3f, drawIsCached: false));
        Assert.Equal(DustCachePolicy.CaptureFraction, DustCachePolicy.DrawFraction(0.3f, drawIsCached: true));
    }

    [Fact]
    public void Reset_ClearsHistoryAndSnapsNextTick()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.position = new FakeVector { X = 100f, Y = 200f };
        player.itemLocation = new FakeVector { X = 110f, Y = 210f };
        FakeMain.CurrentPan = new FakeVector { X = 20f, Y = 10f };

        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        player.position = new FakeVector { X = 120f, Y = 200f };
        player.itemLocation = new FakeVector { X = 130f, Y = 210f };
        FakeMain.CurrentPan = new FakeVector { X = 40f, Y = 10f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);
        Assert.Equal(110f, player.position.X, 3);
        Assert.Equal(120f, player.itemLocation.X, 3);
        Assert.Equal(30f, FakeMain.CurrentPan.X, 3);
        engine.PostDraw();

        // Simulate entering menu / changing worlds: Reset() clears all cached history.
        engine.Reset();

        // Next tick even with continuous=true must snap to new world positions instead of lerping from old history.
        player.position = new FakeVector { X = 140f, Y = 200f };
        player.itemLocation = new FakeVector { X = 150f, Y = 210f };
        FakeMain.CurrentPan = new FakeVector { X = 60f, Y = 10f };
        engine.PreDraw(0.5f, tickRan: true, continuous: true, settings);
        Assert.Equal(140f, player.position.X, 3);
        Assert.Equal(150f, player.itemLocation.X, 3);
        Assert.Equal(60f, FakeMain.CurrentPan.X, 3);
        engine.PostDraw();
    }

    [Fact]
    public void PreDraw_WhenGamePaused_DoesNotInterpolateOrMutateEntities()
    {
        var (engine, player, settings) = CreateBoundEngine();
        player.position = new FakeVector { X = 100f, Y = 200f };
        engine.PreDraw(0f, tickRan: true, continuous: false, settings);
        engine.PostDraw();

        player.position = new FakeVector { X = 120f, Y = 200f };
        engine.PreDraw(0f, tickRan: true, continuous: true, settings);
        engine.PostDraw();

        FakeMain.gamePaused = true;
        engine.PreDraw(0.25f, tickRan: false, continuous: true, settings);
        Assert.Equal(120f, player.position.X, 3);
        engine.PostDraw();
        Assert.Equal(120f, player.position.X, 3);
        FakeMain.gamePaused = false;
    }

    private static (InterpolationEngine Engine, FakePlayer Player, RuntimeSettings Settings) CreateBoundEngine()
    {
        FakeMain.gameMenu = false;
        FakeMain.gamePaused = false;
        FakeMain.CurrentPan = new FakeVector();
        FakeMain.cameraLerp = 0f;
        var player = new FakePlayer();
        FakeMain.player = new[] { player };

        var engine = new InterpolationEngine();
        engine.Bind(typeof(FakeMain));
        Assert.True(engine.IsBound);

        var settings = new RuntimeSettings
        {
            EnableInterpolation = true,
            InterpolateEntities = true,
            InterpolateGore = false
        };
        return (engine, player, settings);
    }

    private struct FakeVector
    {
        public float X;
        public float Y;
    }

    private sealed class FakeMount
    {
        public bool Active { get; set; }
        public int Type { get; set; } = -1;
    }

    private sealed class FakePlayer
    {
        public bool active = true;
        public FakeVector position = new();
        public FakeVector velocity = new();
        public float gfxOffY;
        public int height = 42;
        public FakeMount mount = new();
        public int itemAnimation;
        public FakeVector itemLocation = new();
        public float itemRotation = 0f;
        public int direction = 1;
        public FakeItem HeldItem { get; set; } = new();
    }

    private sealed class FakeItem { public int type = 8; }

    private sealed class FakeDust
    {
        public bool active = true;
        public FakeVector position = new();
        public FakeVector velocity = new();
        public float rotation = 0f;
    }

    private static class FakeMain
    {
        public static bool gameMenu;
        public static bool gamePaused;
        public static FakePlayer[] player = Array.Empty<FakePlayer>();
        public static FakeDust[] dust = Array.Empty<FakeDust>();
        public static FakeVector CurrentPan = new();
        public static float cameraLerp;
    }
}
