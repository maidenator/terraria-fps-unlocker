using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

[CollectionDefinition("Compaction hooks", DisableParallelization = true)]
public class CompactionHooksCollection { }

[Collection("Compaction hooks")]
public class CompactionHooksTests
{
    private struct FakeVec2
    {
        public float X;
        public float Y;
    }

    private sealed class FakeNpc
    {
        public bool active;
        public FakeVec2 position;
        public int width = 32;
        public int height = 32;
    }

    private sealed class FakePlayer
    {
        public bool active;
    }

    private static class FakeMain
    {
        public static FakeNpc[] npc = Array.Empty<FakeNpc>();
        public static int maxNPCs;
        public static FakePlayer[] player = Array.Empty<FakePlayer>();
        public static int[] otherTable = new int[255];
    }

    private static class ProjectileID
    {
        public static class Sets
        {
            public static bool[] IsAWhip = CreateBoolSet(16, 3, 7, 12);
            public static bool[] UninitializedSet = null!;

            private static bool[] CreateBoolSet(int len, params int[] trueIndices)
            {
                var arr = new bool[len];
                foreach (int idx in trueIndices) arr[idx] = true;
                return arr;
            }
        }
    }

    private sealed class FakeProjectile
    {
        public int type = 0;
        public int aiStyle = 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool CollidingWithLocalSwitchAndSets(int x)
        {
            if (ProjectileID.Sets.IsAWhip[this.type])
                return true;

            // Distinct case bodies force Roslyn to emit an IL `switch` jump table via a local variable.
            switch (this.type)
            {
                case 500: return x > 1;
                case 501: return x > 2;
                case 502: return x > 3;
                case 503: return x > 4;
                case 504: return x > 5;
                case 505: return x > 6;
                case 933: return x == 42;
            }

            if (this.aiStyle >= 80 && this.aiStyle <= 83)
                return x < 0;

            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool CollidingWithNullSet()
        {
            if (ProjectileID.Sets.UninitializedSet[this.type])
                return true;
            return false;
        }
    }

    [Fact]
    public void ActiveNpc_ReentrantCandidatePool_PreservesOuterBuffersAndFallsBackSafely()
    {
        FakeMain.npc = new[]
        {
            new FakeNpc { active = true, position = new FakeVec2 { X = 0, Y = 0 } },
            new FakeNpc { active = true, position = new FakeVec2 { X = 1000, Y = 0 } },
            new FakeNpc { active = true, position = new FakeVec2 { X = 2000, Y = 0 } },
            new FakeNpc { active = true, position = new FakeVec2 { X = 3000, Y = 0 } },
            new FakeNpc { active = true, position = new FakeVec2 { X = 4000, Y = 0 } }
        };
        FakeMain.maxNPCs = FakeMain.npc.Length;

        ActiveNpcCompactionHooks.BindForTest(typeof(FakeMain), typeof(FakeNpc));

        // Simulate 5 nested Damage_PVE calls (pool depth is 4; 5th falls back to full active list).
        ActiveNpcCompactionHooks.DamagePvePrefix(out int s0);
        int[] b0 = ActiveNpcCompactionHooks.GetCandidateIndices(1, 1, 0, 0, 10, 10, out int c0);
        Assert.Equal(1, c0);
        Assert.Equal(0, b0[0]);

        ActiveNpcCompactionHooks.DamagePvePrefix(out int s1);
        int[] b1 = ActiveNpcCompactionHooks.GetCandidateIndices(1, 1, 1000, 0, 10, 10, out int c1);
        Assert.Equal(1, c1);
        Assert.Equal(1, b1[0]);

        ActiveNpcCompactionHooks.DamagePvePrefix(out int s2);
        int[] b2 = ActiveNpcCompactionHooks.GetCandidateIndices(1, 1, 2000, 0, 10, 10, out int c2);
        Assert.Equal(1, c2);
        Assert.Equal(2, b2[0]);

        ActiveNpcCompactionHooks.DamagePvePrefix(out int s3);
        int[] b3 = ActiveNpcCompactionHooks.GetCandidateIndices(1, 1, 3000, 0, 10, 10, out int c3);
        Assert.Equal(1, c3);
        Assert.Equal(3, b3[0]);

        // Depth 4 exceeds pool: falls back to full active list (count == 5) without touching b0..b3.
        ActiveNpcCompactionHooks.DamagePvePrefix(out int s4);
        int[] b4 = ActiveNpcCompactionHooks.GetCandidateIndices(1, 1, 4000, 0, 10, 10, out int c4);
        Assert.Equal(5, c4);

        // Outer buffers must be completely distinct and unmodified.
        Assert.NotSame(b0, b1);
        Assert.NotSame(b1, b2);
        Assert.NotSame(b2, b3);
        Assert.NotSame(b3, b4);
        Assert.Equal(0, b0[0]);
        Assert.Equal(1, b1[0]);
        Assert.Equal(2, b2[0]);
        Assert.Equal(3, b3[0]);

        // Unwind via finalizers (simulating normal return or exception unwind).
        ActiveNpcCompactionHooks.DamagePveFinalizer(s4);
        ActiveNpcCompactionHooks.DamagePveFinalizer(s3);
        ActiveNpcCompactionHooks.DamagePveFinalizer(s2);
        ActiveNpcCompactionHooks.DamagePveFinalizer(s1);
        ActiveNpcCompactionHooks.DamagePveFinalizer(s0);
        Assert.Equal(0, ActiveNpcCompactionHooks.CandidateDepth);
    }

    [Fact]
    public void ActiveNpc_ScanSpecialColliding_HandlesLocalSwitchSetsAndRangeChecks()
    {
        MethodInfo colliding = typeof(FakeProjectile).GetMethod(nameof(FakeProjectile.CollidingWithLocalSwitchAndSets))!;
        FieldInfo typeField = typeof(FakeProjectile).GetField(nameof(FakeProjectile.type))!;
        FieldInfo styleField = typeof(FakeProjectile).GetField(nameof(FakeProjectile.aiStyle))!;

        ActiveNpcCompactionHooks.ScanSpecialCollidingProjectiles(colliding, typeField, styleField, out int styles, out int types);

        Assert.False(ActiveNpcCompactionHooks.BroadphaseDisabled);
        // ProjectileID.Sets.IsAWhip entries
        Assert.True(ActiveNpcCompactionHooks.IsSpecialProjType(3));
        Assert.True(ActiveNpcCompactionHooks.IsSpecialProjType(7));
        Assert.True(ActiveNpcCompactionHooks.IsSpecialProjType(12));
        Assert.False(ActiveNpcCompactionHooks.IsSpecialProjType(4));
        // Local-variable switch table entries + sparse case
        for (int t = 500; t <= 505; t++)
            Assert.True(ActiveNpcCompactionHooks.IsSpecialProjType(t));
        Assert.True(ActiveNpcCompactionHooks.IsSpecialProjType(933));
        // Range check on aiStyle 80..83
        for (int s = 80; s <= 83; s++)
            Assert.True(ActiveNpcCompactionHooks.IsSpecialAiStyle(s));
        Assert.True(styles >= 5);
        Assert.True(types >= 10);
    }

    [Fact]
    public void ActiveNpc_ScanSpecialColliding_UnreadableSetsFailsClosed()
    {
        MethodInfo colliding = typeof(FakeProjectile).GetMethod(nameof(FakeProjectile.CollidingWithNullSet))!;
        FieldInfo typeField = typeof(FakeProjectile).GetField(nameof(FakeProjectile.type))!;
        FieldInfo styleField = typeof(FakeProjectile).GetField(nameof(FakeProjectile.aiStyle))!;

        ActiveNpcCompactionHooks.ScanSpecialCollidingProjectiles(colliding, typeField, styleField, out _, out _);

        Assert.True(ActiveNpcCompactionHooks.BroadphaseDisabled);
    }

    [Fact]
    public void ActivePlayer_BuildScanPlayerLimit_BoundsChecksShortAndEmptyArrays()
    {
        FieldInfo playerField = typeof(FakeMain).GetField(nameof(FakeMain.player))!;
        Func<int> scan = ActivePlayerCompactionHooks.BuildScanPlayerLimit(typeof(FakeMain), typeof(FakePlayer), playerField);
        Assert.NotNull(scan);

        // Short array (length 4 < 255) must not throw IndexOutOfRangeException
        FakeMain.player = new[]
        {
            new FakePlayer { active = true },
            new FakePlayer { active = false },
            new FakePlayer { active = true },
            new FakePlayer { active = false }
        };
        Assert.Equal(3, scan());

        // Empty array returns 1 safely
        FakeMain.player = Array.Empty<FakePlayer>();
        Assert.Equal(1, scan());

        // Null array returns 255 safely
        FakeMain.player = null!;
        Assert.Equal(255, scan());
    }

    private sealed class FakePlayerLoopTarget
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CountPlayersAndSumOtherTable()
        {
            int activePlayers = 0;
            for (int i = 0; i < 255; i++)
            {
                if (FakeMain.player[i] != null && FakeMain.player[i].active)
                    activePlayers++;
            }

            // Non-player 0..255 loop must NOT be rewritten!
            int sum = 0;
            for (int j = 0; j < 255; j++)
            {
                sum += FakeMain.otherTable[j];
            }

            return activePlayers * 10000 + sum;
        }
    }

    [Fact]
    public void ActivePlayer_Transpiler_OnlyRewritesLoopsReferencingMainPlayer()
    {
        FieldInfo playerField = typeof(FakeMain).GetField(nameof(FakeMain.player))!;
        ActivePlayerCompactionHooks.BindForTest(playerField);

        var harmony = new Harmony("test.active.player.verify");
        MethodInfo target = typeof(FakePlayerLoopTarget).GetMethod(nameof(FakePlayerLoopTarget.CountPlayersAndSumOtherTable))!;
        harmony.Patch(target, transpiler: new HarmonyMethod(typeof(ActivePlayerCompactionHooks), nameof(ActivePlayerCompactionHooks.ReplacePlayerLoop255Transpiler)));

        try
        {
            // Exactly 1 loop (the Main.player loop) should be patched, NOT the otherTable loop!
            Assert.Equal(1, ActivePlayerCompactionHooks.PatchedLoops);

            FakeMain.player = new FakePlayer[256];
            FakeMain.player[0] = new FakePlayer { active = true };
            FakeMain.player[10] = new FakePlayer { active = true };
            FakeMain.otherTable = new int[255];
            for (int k = 0; k < 255; k++) FakeMain.otherTable[k] = 1;

            // Set PlayerLoopLimit = 1: player loop checks only slot 0 (1 active player),
            // while otherTable loop MUST still iterate all 255 elements (sum == 255).
            ActivePlayerCompactionHooks.PlayerLoopLimit = 1;
            int result = FakePlayerLoopTarget.CountPlayersAndSumOtherTable();
            Assert.Equal(10255, result);
        }
        finally
        {
            harmony.UnpatchAll("test.active.player.verify");
            ActivePlayerCompactionHooks.Reset();
        }
    }
}
