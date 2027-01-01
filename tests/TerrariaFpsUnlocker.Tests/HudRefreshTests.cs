using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TerrariaFpsStub;
using unlockfps_terraria.Models;
using unlockfps_terraria.Services;
using Xunit;

namespace Terraria
{
    internal static class IngameOptions
    {
        public static float[] leftScale = new float[1], rightScale = new float[1];
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Draw(bool hover, float step)
        {
            if (hover) leftScale[0] += step; else leftScale[0] -= step;
            if (hover) rightScale[0] += step; else rightScale[0] -= step;
        }
    }
}

namespace Terraria.UI
{
    internal static class CoinSlot
    {
        public static int Updates;
        [MethodImpl(MethodImplOptions.NoInlining)] public static void UpdateSlotAnims() => Updates++;
    }
}

namespace Terraria.GameInput
{
    internal static class PlayerInput { public static bool UsingGamepad { get; set; } }
}

namespace TerrariaFpsUnlocker.Tests
{
    [CollectionDefinition("HUD hooks", DisableParallelization = true)]
    public class HudCollection { }

    [Collection("HUD hooks")]
    public class HudRefreshTests
    {
        [Theory]
        [InlineData(144, 60, 60)]
        [InlineData(180, 30, 30)]
        [InlineData(60, 120, 60)]
        [InlineData(120, 0, 120)]
        public void ClockFollowsRequestedRateWithoutSlowingGame(int fps, int rate, int expected)
        {
            var clock = new HudClock();
            int draws = 0;
            for (int i = 0; i < fps; i++)
                if (clock.Refresh(Stopwatch.Frequency * i / fps, rate)) draws++;
            Assert.Equal(expected, draws);
            Assert.True(clock.Refresh(Stopwatch.Frequency * 10, 45));
            Assert.False(clock.Refresh(Stopwatch.Frequency * 10 + 1, 45));
            Assert.True(clock.Refresh(Stopwatch.Frequency * 10 + 2, 60));
        }

        [Fact]
        public void LiveRateIsOptionalAndBounded()
        {
            var cfg = new Config();
            Assert.Equal(0, cfg.UiFps);
            cfg.UiFps = 1500;
            cfg.Sanitize();
            Assert.Equal(1000, cfg.UiFps);
            var settings = new RuntimeSettings();
            using var ipc = new IpcClient("unused", settings);
            ipc.HandleCommand(IpcService.BuildConfigLine(cfg));
            Assert.Equal(1000, settings.UiFps);
            ipc.HandleCommand("CONFIG|fps=120");
            ipc.HandleCommand("CONFIG|ui_fps=bad");
            Assert.Equal(1000, settings.UiFps);
            ipc.HandleCommand("CONFIG|ui_fps=-1");
            Assert.Equal(0, settings.UiFps);
            Assert.Equal(120, settings.TargetFps);
        }

        [Fact]
        public void UiNeverPacesPresentation()
        {
            var s = new RuntimeSettings { UiFps = 60, TargetFps = 0, IsInGameMenu = true };
            Assert.Equal(0, s.GetEffectiveTargetFps());
            s.TargetFps = 30;
            Assert.Equal(30, s.GetEffectiveTargetFps());
            s.TargetFps = 180;
            s.IsInGameMenu = false;
            Assert.Equal(180, s.GetEffectiveTargetFps());
            s.IsInGameMenu = true;
            Assert.Equal(180, s.GetEffectiveTargetFps());
            s.IsGameFocused = false;
            s.PowerSaveEnabled = true;
            s.PowerSaveFps = 30;
            s.UiFps = 10;
            Assert.Equal(30, s.GetEffectiveTargetFps());
        }

        private sealed class Batch
        {
            public int[] spriteQueue = new int[16];
            public object[] spriteTextures = new object[16];
            public int spriteQueueCount, vertexBufferPosition, spriteSortMode = 0;
            public bool inBeginEndPair = true;
        }

        private sealed class Resources
        {
            [MethodImpl(MethodImplOptions.NoInlining)] public void Draw() => Game.Emit();
        }

        private sealed class Game
        {
            public static Batch spriteBatch = new();
            public static Resources ResourceSetsManager = new();
            public static int screenWidth = 1920, screenHeight = 1080, mouseX = 900, mouseY = 400;
            public static float UIScale { get; set; } = 1;
            public static bool playerInventory, ingameOptionsWindow = false, inFancyUI = false, hideUI = false, mapFullscreen = false;
            public static int Calls;
            public static bool Flush;
            internal static void Emit()
            {
                if (Flush) spriteBatch.vertexBufferPosition++;
                int i = spriteBatch.spriteQueueCount++;
                spriteBatch.spriteQueue[i] = ++Calls;
                spriteBatch.spriteTextures[i] = ResourceSetsManager;
            }
            [MethodImpl(MethodImplOptions.NoInlining)] public void GUIHotbarDrawInner()
            {
                if (mouseX == 40) hotbarScale[0] += 0.05f; else hotbarScale[0] -= 0.05f;
                Emit();
            }
            public static bool remixWorldGen = false, dayTime = true, LogoT;
            public float logoScaleSpeed;
            public float[] menuItemScale = new float[1];
            public int background, cursor, clicks, inventoryInput, fade;
            public static float armorAlpha, craftingAlpha, reforgeScale;
            [MethodImpl(MethodImplOptions.NoInlining)] public void DrawMenu(bool hover)
            {
                background++;
                if (remixWorldGen) logoScaleSpeed--; else logoScaleSpeed++;
                clicks++;
                if (dayTime) { fade++; LogoT = true; }
                if (hover) menuItemScale[0] += 0.02f; else menuItemScale[0] -= 0.02f;
                if (hover) textBlinkerCount++;
                if (remixWorldGen) textBlinkerCount++;
                if (!dayTime) textBlinkerCount++;
                if (!LogoT) textBlinkerCount++;
                cursor++;
            }
            [MethodImpl(MethodImplOptions.NoInlining)] public void DrawInventory(bool hover)
            {
                inventoryInput++;
                if (hover) armorAlpha += 0.025f; else armorAlpha -= 0.1f;
                if (hover) craftingAlpha += 0.025f; else craftingAlpha -= 0.1f;
                if (hover) reforgeScale += 0.02f; else reforgeScale -= 0.02f;
            }
            public static float[] hotbarScale = new float[1];
            public static bool drawingPlayerChat;
            public int textBlinkerCount;
            [MethodImpl(MethodImplOptions.NoInlining)] public void DrawPlayerChat()
            {
                textBlinkerCount++;
                Emit();
            }
            [MethodImpl(MethodImplOptions.NoInlining)] public static void DrawSettingButton(ref float scale, bool hover)
            {
                if (hover) scale += 0.02f; else scale -= 0.02f;
            }
            [MethodImpl(MethodImplOptions.NoInlining)] public void DrawInterface_Resources_Buffs() => Emit();
            [MethodImpl(MethodImplOptions.NoInlining)] public void DrawInfoAccs() => Emit();
        }

        [Fact]
        public void ReplaysOnlyIsolatedSpritesAndBypassesInteractiveFrames()
        {
            var settings = new RuntimeSettings { UiFps = 30, IsInGameMenu = false };
            Assert.True(HudRefreshHooks.Install(new Harmony("test.hud.refresh"), typeof(Game), settings));
            var game = new Game();
            var b = Game.spriteBatch;
            long now = 0;
            void Draw()
            {
                HudRefreshHooks.BeginFrame(++now);
                b.spriteQueueCount = 1;
                b.spriteQueue[0] = 42;
                b.spriteQueue[1] = 0;
                b.spriteTextures[1] = null!;
                game.GUIHotbarDrawInner();
            }
            Draw();
            Draw();
            Assert.Equal(1, Game.Calls);
            Assert.Equal(2, b.spriteQueueCount);
            Assert.Equal(42, b.spriteQueue[0]);
            Assert.Equal(1, b.spriteQueue[1]);
            Assert.Same(Game.ResourceSetsManager, b.spriteTextures[1]);
            AllocationTestHelper.AssertZeroAllocations(() =>
            {
                for (int i = 0; i < 1000; i++) Draw();
            });
            now += Stopwatch.Frequency;
            Draw();
            Assert.Equal(2, Game.Calls);
            Game.mouseX = Game.mouseY = 40;
            Draw(); Draw();
            Assert.Equal(4, Game.Calls);
            Game.mouseY = 400;
            Draw(); Draw();
            Assert.Equal(5, Game.Calls);
            Game.playerInventory = true;
            Draw(); Draw();
            Assert.Equal(7, Game.Calls);
            Game.playerInventory = false;
            Game.Flush = true;
            Draw(); Draw();
            Assert.Equal(9, Game.Calls);
            Game.Flush = false;
            Draw(); Draw();
            Game.UIScale = 1.5f;
            Draw(); Draw();
            Assert.Equal(11, Game.Calls);
            settings.UiFps = 0;
            Draw(); Draw();
            Assert.Equal(13, Game.Calls);

            settings.UiFps = 60;
            Game.drawingPlayerChat = true;
            float scale = 0;
            void ChatAndButtons()
            {
                HudRefreshHooks.BeginFrame(++now);
                b.spriteQueueCount = 1;
                game.DrawPlayerChat();
                Game.DrawSettingButton(ref scale, true);
                Terraria.IngameOptions.Draw(true, 0.01f);
            }
            ChatAndButtons(); ChatAndButtons();
            Assert.Equal(15, Game.Calls); // input still runs
            Assert.Equal(14, b.spriteQueue[1]); // visuals held
            Assert.Equal(1, game.textBlinkerCount);
            Assert.Equal(0.02f, scale);
            Assert.Equal(0.01f, Terraria.IngameOptions.leftScale[0]);
            Assert.Equal(0.01f, Terraria.IngameOptions.rightScale[0]);
            now += Stopwatch.Frequency;
            ChatAndButtons();
            Assert.Equal(16, b.spriteQueue[1]);
            Assert.Equal(2, game.textBlinkerCount);
            Assert.Equal(0.04f, scale);
            Game.drawingPlayerChat = false;
            ChatAndButtons();
            Assert.Equal(17, b.spriteQueue[1]);
            settings.UiFps = 0;
            ChatAndButtons();
            Assert.Equal(3, game.textBlinkerCount);

            settings.UiFps = 60;
            settings.IsInGameMenu = true;
            var title = new Game();
            for (int i = 0; i < 240; i++)
            {
                HudRefreshHooks.BeginFrame(now + i * Stopwatch.Frequency / 240);
                title.DrawMenu(true);
            }
            Assert.Equal(240, title.background);
            Assert.Equal(240, title.cursor);
            Assert.Equal(240, title.clicks);
            Assert.Equal(60, title.logoScaleSpeed);
            Assert.Equal(60, title.fade);
            Assert.Equal(60, title.textBlinkerCount);
            Assert.Equal(1.2f, title.menuItemScale[0], 4);
            settings.IsInGameMenu = false;
            Game.playerInventory = true;
            now += Stopwatch.Frequency;
            for (int i = 0; i < 4; i++)
            {
                HudRefreshHooks.BeginFrame(++now);
                game.DrawInventory(true);
                Terraria.UI.CoinSlot.UpdateSlotAnims();
            }
            Assert.Equal(4, game.inventoryInput);
            Assert.Equal(1, Terraria.UI.CoinSlot.Updates);
            Assert.Equal(0.025f, Game.armorAlpha);
            Assert.Equal(0.025f, Game.craftingAlpha);
            Assert.Equal(0.02f, Game.reforgeScale);
            settings.UiFps = 0;
            HudRefreshHooks.BeginFrame(++now);
            game.DrawInventory(false);
            Assert.Equal(0f, Game.reforgeScale);

            // Verify UI-scale hit zones for _bars, _buffs (expanded 4th row), and _info (scaled width).
            settings.UiFps = 30;
            Game.playerInventory = false;
            Game.screenWidth = 1920;
            Game.UIScale = 1.5f; // scaledWidth = 1280
            now += Stopwatch.Frequency;

            // Outside all hit zones at UIScale 1.5 (x=600, y=400): _bars, _buffs, _info all replay on 2nd frame.
            Game.mouseX = 600;
            Game.mouseY = 400;
            void DrawAllHud()
            {
                HudRefreshHooks.BeginFrame(++now);
                b.spriteQueueCount = 0;
                Game.ResourceSetsManager.Draw();
                game.DrawInterface_Resources_Buffs();
                game.DrawInfoAccs();
            }

            int beforeCalls = Game.Calls;
            DrawAllHud(); // fresh capture (+3 calls)
            DrawAllHud(); // all 3 replayed (+0 calls)
            Assert.Equal(beforeCalls + 3, Game.Calls);

            // Hovering over _info at UIScale 1.5: x=960 >= 1280 - 360 (920), even though 960 < 1920 - 360!
            Game.mouseX = 960;
            Game.mouseY = 400;
            beforeCalls = Game.Calls;
            HudRefreshHooks.BeginFrame(++now);
            b.spriteQueueCount = 0;
            game.DrawInfoAccs();
            HudRefreshHooks.BeginFrame(++now);
            b.spriteQueueCount = 0;
            game.DrawInfoAccs();
            Assert.Equal(beforeCalls + 2, Game.Calls); // bypassed replay on both frames

            // Hovering over _bars hearts (top-right at UIScale 1.5: x=1000 >= 1280 - 420, y=50 < 150)
            Game.mouseX = 1000;
            Game.mouseY = 50;
            beforeCalls = Game.Calls;
            HudRefreshHooks.BeginFrame(++now);
            b.spriteQueueCount = 0;
            Game.ResourceSetsManager.Draw();
            HudRefreshHooks.BeginFrame(++now);
            b.spriteQueueCount = 0;
            Game.ResourceSetsManager.Draw();
            Assert.Equal(beforeCalls + 2, Game.Calls);

            // Hovering over 4th buff row (expanded height: x=100 < 480, y=300 < 340)
            Game.mouseX = 100;
            Game.mouseY = 300;
            beforeCalls = Game.Calls;
            HudRefreshHooks.BeginFrame(++now);
            b.spriteQueueCount = 0;
            game.DrawInterface_Resources_Buffs();
            HudRefreshHooks.BeginFrame(++now);
            b.spriteQueueCount = 0;
            game.DrawInterface_Resources_Buffs();
            Assert.Equal(beforeCalls + 2, Game.Calls);
        }

        private sealed class PartialFailGame
        {
            public static Batch spriteBatch = new();
            public static Resources ResourceSetsManager = new();
            public static int screenWidth = 1920, screenHeight = 1080, mouseX = 900, mouseY = 400;
            public static float UIScale { get; set; } = 1;
            public static bool playerInventory = false, ingameOptionsWindow = false, inFancyUI = false, hideUI = false, mapFullscreen = false, drawingPlayerChat = false;
            public static bool remixWorldGen = false, dayTime = true, LogoT;
            public float logoScaleSpeed;
            public float[] menuItemScale = new float[1];
            public int textBlinkerCount;
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void DrawMenu(bool hover)
            {
                if (remixWorldGen) logoScaleSpeed--; else logoScaleSpeed++;
                if (dayTime) LogoT = true;
                if (hover) menuItemScale[0] += 0.02f; else menuItemScale[0] -= 0.02f;
                if (hover) textBlinkerCount++;
                if (remixWorldGen) textBlinkerCount++;
                if (!dayTime) textBlinkerCount++;
                if (!LogoT) textBlinkerCount++;
            }
            // Deliberately invalid DrawInventory (missing expected armor/crafting/reforge scales) -> triggers partial failure after DrawMenu patched.
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void DrawInventory(bool hover) { }
        }

        [Fact]
        public void Install_PartialFailure_RollsBackEarlierHarmonyPatches()
        {
            var harmony = new Harmony("test.hud.rollback");
            var settings = new RuntimeSettings { UiFps = 30 };

            Assert.False(HudRefreshHooks.Install(harmony, typeof(PartialFailGame), settings));

            var drawMenu = AccessTools.Method(typeof(PartialFailGame), nameof(PartialFailGame.DrawMenu));
            var patches = Harmony.GetPatchInfo(drawMenu);
            Assert.True(patches == null || patches.Transpilers.Count == 0);
        }
    }
}
