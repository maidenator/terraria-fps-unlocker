using System;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Opt-in automated benchmark driver (--bench idle|walk|minecart).
    /// Zero hooks are installed unless BenchLaunchOptions.Enabled is true at launch.
    /// Blocks all player/world/settings disk saves and exits cleanly via TerminateProcess after writing artifacts.
    /// </summary>
    internal static class BenchmarkHooks
    {
        private enum BenchPhase
        {
            Inactive = 0,
            WaitingForTitle = 1,
            LoadingWorld = 2,
            WaitingForWorldLoad = 3,
            Warmup = 4,
            Capturing = 5,
            Completed = 6
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SwRestore = 9;
        private const int MinecartTrackTileX = 2100;
        private const int MinecartTrackTileY = 239;
        private const int ChaosLeverTileX = 2104;
        private const int ChaosLeverTileY = 243;

        private static bool _active;
        private static BenchPhase _phase = BenchPhase.Inactive;
        private static RuntimeSettings _settings;
        private static BenchLaunchOptions _opts;
        private static string _gameVersion;
        private static BenchmarkStats _stats;

        private static long _titleReadyTimestamp;
        private static long _phaseStartTimestamp;
        private static long _hardTimeoutTimestamp;

        private static string _resolvedPlayerName;
        private static string _resolvedWorldName;
        private static int _moveDir = 1;
        private static int _minecartAttemptCooldown;
        private static bool _initialMinecartPositioned;
        private static bool _chaosTriggered;
        private static bool _focusNudged;
        private static int _captureControlTicks;
        private static int _captureCartTicks;
        private static int _captureOnTrackTicks;
        private static float _captureLastTileY;
        private static float _captureMinTileX;
        private static float _captureMaxTileX;
        private static float _captureLastTileX;
        private static double _captureDistanceTiles;
        private static bool _captureHasPos;

        private static FieldInfo _showSplashField;
        private static FieldInfo _gameMenuField;
        private static FieldInfo _menuModeField;
        private static FieldInfo _hideUiField;
        private static FieldInfo _playerListField;
        private static FieldInfo _worldListField;
        private static FieldInfo _isGeneratingOrLoadingField;
        private static FieldInfo _loadFailedField;

        private static MethodInfo _loadPlayersMethod;
        private static MethodInfo _selectPlayerMethod;
        private static MethodInfo _loadWorldsMethod;
        private static MethodInfo _playWorldMethod;
        private static MethodInfo _getLocalPlayerMethod;
        private static MethodInfo _fileDataSetAsActiveMethod;
        private static FieldInfo _fileDataNameField;
        private static PropertyInfo _fileDataPathProp;
        private static PropertyInfo _worldIsValidProp;
        private static MethodInfo _hitSwitchMethod;
        private static PropertyInfo _lightingModeProp;
        private static Type _lightModeEnum;

        private static FieldInfo _controlLeftField;
        private static FieldInfo _controlRightField;
        private static FieldInfo _controlUpField;
        private static FieldInfo _controlDownField;
        private static FieldInfo _controlJumpField;
        private static FieldInfo _controlMountField;
        private static FieldInfo _controlUseItemField;
        private static FieldInfo _controlHookField;
        private static FieldInfo _controlInvField;
        private static FieldInfo _playerMountField;
        private static PropertyInfo _mountCartProp;
        private static FieldInfo _statLifeField;
        private static FieldInfo _statLifeMax2Field;
        private static FieldInfo _immuneField;
        private static FieldInfo _immuneNoBlinkField;
        private static FieldInfo _immuneTimeField;
        private static FieldInfo _releaseLeftField;
        private static FieldInfo _releaseRightField;
        private static FieldInfo _cartFlipField;
        private static FieldInfo _onTrackField;
        private static FieldInfo _minecartSettingsField;
        private static FieldInfo _entityWidthField;
        private static FieldInfo _entityHeightField;
        private static FieldInfo _positionField;
        private static FieldInfo _velocityField;
        private static FieldInfo _vecXField;
        private static FieldInfo _vecYField;
        private static MethodInfo _mountSetMountMethod;
        private static MethodInfo _mountGetHeightBoostMethod;
        private static MethodInfo _minecartGetOnTrackMethod;

        public static bool IsActive => _active;

        public static void Install(Harmony harmony, Assembly terrariaAssembly, RuntimeSettings settings, string gameVersion)
        {
            if (settings?.Bench == null || !settings.Bench.Enabled) return;

            _settings = settings;
            _opts = settings.Bench;
            _gameVersion = gameVersion ?? "unknown";
            _stats = new BenchmarkStats();

            try
            {
                BindMembers(terrariaAssembly);
                PatchSaveBlockers(harmony, terrariaAssembly);
                PatchInputOverride(harmony, terrariaAssembly);

                long now = Stopwatch.GetTimestamp();
                _phaseStartTimestamp = now;
                int maxTotalSeconds = _opts.WarmupSeconds + _opts.DurationSeconds + 120;
                _hardTimeoutTimestamp = now + maxTotalSeconds * Stopwatch.Frequency;
                _phase = BenchPhase.WaitingForTitle;
                _active = true;

                StubLogger.Info(
                    $"Bench: initialized mode={_opts.Mode} player='{_opts.PlayerName ?? "(auto)"}' " +
                    $"world='{_opts.WorldName ?? "(auto)"}' warmup={_opts.WarmupSeconds}s duration={_opts.DurationSeconds}s " +
                    $"lighting='{_opts.LightingMode ?? "(keep)"}' chaos={_opts.TriggerChaos} hideUi={_opts.HideUi} out='{GetOutputDir()}'.");
            }
            catch (Exception ex)
            {
                StubLogger.Error("Bench: failed to initialize benchmark hooks", ex);
                _active = false;
                _phase = BenchPhase.Inactive;
                Program.TerminateSelf(3);
            }
        }

        private static void BindMembers(Assembly asm)
        {
            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type mainType = asm.GetType("Terraria.Main", throwOnError: true);
            Type worldGenType = asm.GetType("Terraria.WorldGen", throwOnError: true);
            Type fileDataType = asm.GetType("Terraria.IO.FileData", throwOnError: true);
            Type worldFileDataType = asm.GetType("Terraria.IO.WorldFileData", throwOnError: true);
            Type playerType = asm.GetType("Terraria.Player", throwOnError: true);
            Type entityType = asm.GetType("Terraria.Entity", throwOnError: true);
            Type mountType = asm.GetType("Terraria.Mount", throwOnError: true);
            Type minecartType = asm.GetType("Terraria.Minecart", throwOnError: false);
            Type wiringType = asm.GetType("Terraria.Wiring", throwOnError: false);
            Type lightingType = asm.GetType("Terraria.Lighting", throwOnError: false);

            _showSplashField = mainType.GetField("showSplash", StaticAny);
            _gameMenuField = mainType.GetField("gameMenu", StaticAny);
            _menuModeField = mainType.GetField("menuMode", StaticAny);
            _hideUiField = mainType.GetField("hideUI", StaticAny);
            _playerListField = mainType.GetField("PlayerList", StaticAny);
            _worldListField = mainType.GetField("WorldList", StaticAny);
            _loadPlayersMethod = mainType.GetMethod("LoadPlayers", StaticAny, null, Type.EmptyTypes, null);
            _selectPlayerMethod = mainType.GetMethod("SelectPlayer", StaticAny);
            _loadWorldsMethod = mainType.GetMethod("LoadWorlds", StaticAny, null, Type.EmptyTypes, null);
            _getLocalPlayerMethod = mainType.GetMethod("get_LocalPlayer", StaticAny, null, Type.EmptyTypes, null);

            _playWorldMethod = worldGenType.GetMethod("playWorld", StaticAny, null, Type.EmptyTypes, null);
            _isGeneratingOrLoadingField = worldGenType.GetField("isGeneratingOrLoadingWorld", StaticAny);
            _loadFailedField = worldGenType.GetField("loadFailed", StaticAny);

            _fileDataSetAsActiveMethod = fileDataType.GetMethod("SetAsActive", InstanceAny, null, Type.EmptyTypes, null);
            _fileDataNameField = fileDataType.GetField("Name", InstanceAny);
            _fileDataPathProp = fileDataType.GetProperty("Path", InstanceAny);
            _worldIsValidProp = worldFileDataType.GetProperty("IsValid", InstanceAny);

            _hitSwitchMethod = wiringType?.GetMethod("HitSwitch", StaticAny, null, new[] { typeof(int), typeof(int) }, null);
            _lightingModeProp = lightingType?.GetProperty("Mode", StaticAny);
            _lightModeEnum = _lightingModeProp?.PropertyType;

            _controlLeftField = playerType.GetField("controlLeft", InstanceAny);
            _controlRightField = playerType.GetField("controlRight", InstanceAny);
            _controlUpField = playerType.GetField("controlUp", InstanceAny);
            _controlDownField = playerType.GetField("controlDown", InstanceAny);
            _controlJumpField = playerType.GetField("controlJump", InstanceAny);
            _controlMountField = playerType.GetField("controlMount", InstanceAny);
            _controlUseItemField = playerType.GetField("controlUseItem", InstanceAny);
            _controlHookField = playerType.GetField("controlHook", InstanceAny);
            _controlInvField = playerType.GetField("controlInv", InstanceAny);
            _playerMountField = playerType.GetField("mount", InstanceAny);
            _mountCartProp = mountType.GetProperty("Cart", InstanceAny);
            _statLifeField = playerType.GetField("statLife", InstanceAny);
            _statLifeMax2Field = playerType.GetField("statLifeMax2", InstanceAny);
            _immuneField = playerType.GetField("immune", InstanceAny);
            _immuneNoBlinkField = playerType.GetField("immuneNoBlink", InstanceAny);
            _immuneTimeField = playerType.GetField("immuneTime", InstanceAny);
            _releaseLeftField = playerType.GetField("releaseLeft", InstanceAny);
            _releaseRightField = playerType.GetField("releaseRight", InstanceAny);
            _cartFlipField = playerType.GetField("cartFlip", InstanceAny);
            _onTrackField = playerType.GetField("onTrack", InstanceAny);
            _minecartSettingsField = playerType.GetField("MinecartSettings", InstanceAny);

            _entityWidthField = entityType.GetField("width", InstanceAny);
            _entityHeightField = entityType.GetField("height", InstanceAny);
            _positionField = entityType.GetField("position", InstanceAny);
            _velocityField = entityType.GetField("velocity", InstanceAny);
            _vecXField = _positionField?.FieldType.GetField("X", InstanceAny);
            _vecYField = _positionField?.FieldType.GetField("Y", InstanceAny);

            _mountSetMountMethod = mountType.GetMethod("SetMount", InstanceAny);
            _mountGetHeightBoostMethod = mountType.GetMethod("GetHeightBoost", StaticAny, null, new[] { typeof(int) }, null);
            _minecartGetOnTrackMethod = minecartType?.GetMethod("GetOnTrack", StaticAny);
        }

        private static void PatchSaveBlockers(Harmony harmony, Assembly asm)
        {
            const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var blockVoid = new HarmonyMethod(typeof(BenchmarkHooks), nameof(BlockVoidPrefix));
            var blockBool = new HarmonyMethod(typeof(BenchmarkHooks), nameof(BlockBoolTruePrefix));

            int patched = 0;

            Type mainType = asm.GetType("Terraria.Main", throwOnError: false);
            MethodInfo autoSave = mainType?.GetMethod("DoUpdate_AutoSave", Any, null, Type.EmptyTypes, null);
            if (autoSave != null) { harmony.Patch(autoSave, prefix: blockVoid); patched++; }

            MethodInfo saveSettings = mainType?.GetMethod("SaveSettings", Any, null, Type.EmptyTypes, null);
            if (saveSettings != null) { harmony.Patch(saveSettings, prefix: blockBool); patched++; }

            Type worldFileType = asm.GetType("Terraria.IO.WorldFile", throwOnError: false);
            if (worldFileType != null)
            {
                foreach (MethodInfo m in worldFileType.GetMethods(Any))
                {
                    if (m.Name == "SaveWorld" && m.ReturnType == typeof(void))
                    {
                        harmony.Patch(m, prefix: blockVoid);
                        patched++;
                    }
                }
            }

            Type playerType = asm.GetType("Terraria.Player", throwOnError: false);
            if (playerType != null)
            {
                foreach (MethodInfo m in playerType.GetMethods(Any))
                {
                    if (m.Name == "SavePlayer" && m.ReturnType == typeof(void))
                    {
                        harmony.Patch(m, prefix: blockVoid);
                        patched++;
                    }
                }
            }

            StubLogger.Info($"Bench: installed {patched} no-save guard hooks (player/world/settings writes blocked).");
        }

        private static void PatchInputOverride(Harmony harmony, Assembly asm)
        {
            const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type triggersSetType = asm.GetType("Terraria.GameInput.TriggersSet", throwOnError: false);
            MethodInfo copyInto = triggersSetType?.GetMethod("CopyInto", InstanceAny);
            if (copyInto != null)
            {
                harmony.Patch(copyInto, postfix: new HarmonyMethod(typeof(BenchmarkHooks), nameof(CopyIntoPostfix)));
                StubLogger.Info("Bench: patched TriggersSet.CopyInto for deterministic movement input.");
            }
            else
            {
                StubLogger.Warn("Bench: TriggersSet.CopyInto not found; scripted movement will be unavailable.");
            }
        }

        private static bool BlockVoidPrefix() => false;

        private static bool BlockBoolTruePrefix(ref bool __result)
        {
            __result = true;
            return false;
        }

        public static void OnUpdate(object mainInstance)
        {
            if (!_active || _phase == BenchPhase.Completed) return;

            long now = Stopwatch.GetTimestamp();
            if (now >= _hardTimeoutTimestamp)
            {
                StubLogger.Error($"Bench: global timeout exceeded in phase {_phase}; aborting.");
                _phase = BenchPhase.Completed;
                Program.TerminateSelf(4);
                return;
            }

            try
            {
                switch (_phase)
                {
                    case BenchPhase.WaitingForTitle:
                        TickWaitingForTitle(now);
                        break;
                    case BenchPhase.WaitingForWorldLoad:
                        TickWaitingForWorldLoad(now);
                        break;
                    case BenchPhase.Warmup:
                        TickWarmup(now);
                        break;
                    case BenchPhase.Capturing:
                        TickCapturing(now);
                        break;
                }
            }
            catch (Exception ex)
            {
                StubLogger.Error($"Bench: fatal error during phase {_phase}", ex);
                _phase = BenchPhase.Completed;
                Program.TerminateSelf(5);
            }
        }

        public static void OnFrameEnd(long nowTicks, long drawTicks, uint tickDelta, bool focused)
        {
            if (!_active || _phase != BenchPhase.Capturing) return;
            _stats.RecordFrame(nowTicks, drawTicks, tickDelta, focused);
        }

        private static void TickWaitingForTitle(long now)
        {
            bool splash = ReadStaticBool(_showSplashField, true);
            bool menu = ReadStaticBool(_gameMenuField, true);
            int menuMode = ReadStaticInt(_menuModeField, -1);

            if (splash || !menu || menuMode != 0)
            {
                _titleReadyTimestamp = 0;
                return;
            }

            if (_titleReadyTimestamp == 0)
            {
                _titleReadyTimestamp = now;
                return;
            }

            double settledSec = (now - _titleReadyTimestamp) / (double)Stopwatch.Frequency;
            if (settledSec < 1.5) return;

            _phase = BenchPhase.LoadingWorld;
            _phaseStartTimestamp = now;
            StartWorldLoad();
        }

        private static void StartWorldLoad()
        {
            StubLogger.Info("Bench: title menu settled; loading player and world...");
            _loadPlayersMethod.Invoke(null, null);
            var players = _playerListField.GetValue(null) as IList;
            object selectedPlayer = FindSaveEntry(players, _opts.PlayerName, requireValidWorld: false);
            if (selectedPlayer == null)
            {
                throw new InvalidOperationException($"Player '{_opts.PlayerName ?? "(any)"}' not found in Main.PlayerList (count={players?.Count ?? 0}).");
            }
            _resolvedPlayerName = ReadEntryName(selectedPlayer);
            _selectPlayerMethod.Invoke(null, new[] { selectedPlayer });

            _loadWorldsMethod.Invoke(null, null);
            var worlds = _worldListField.GetValue(null) as IList;
            object selectedWorld = FindSaveEntry(worlds, _opts.WorldName, requireValidWorld: true);
            if (selectedWorld == null)
            {
                throw new InvalidOperationException($"World '{_opts.WorldName ?? "(any)"}' not found in Main.WorldList (count={worlds?.Count ?? 0}).");
            }
            _resolvedWorldName = ReadEntryName(selectedWorld);

            _fileDataSetAsActiveMethod.Invoke(selectedWorld, null);
            _menuModeField.SetValue(null, 10);
            _playWorldMethod.Invoke(null, null);

            StubLogger.Info($"Bench: launched WorldGen.playWorld() for player='{_resolvedPlayerName}', world='{_resolvedWorldName}'.");
            _phase = BenchPhase.WaitingForWorldLoad;
            _phaseStartTimestamp = Stopwatch.GetTimestamp();
        }

        private static void TickWaitingForWorldLoad(long now)
        {
            if (ReadStaticBool(_loadFailedField, false))
            {
                throw new InvalidOperationException($"WorldGen.loadFailed became true while loading '{_resolvedWorldName}'.");
            }

            bool menu = ReadStaticBool(_gameMenuField, true);
            bool loading = ReadStaticBool(_isGeneratingOrLoadingField, false);
            if (menu || loading)
            {
                double waitSec = (now - _phaseStartTimestamp) / (double)Stopwatch.Frequency;
                if (waitSec > 60.0)
                {
                    throw new TimeoutException($"Timed out waiting for world '{_resolvedWorldName}' to finish loading (menu={menu}, loading={loading}).");
                }
                return;
            }

            object localPlayer = _getLocalPlayerMethod.Invoke(null, null);
            if (localPlayer == null) return;

            ApplyLightingOverride();
            EnsureForegroundWindow();

            if (_opts.HideUi && _hideUiField != null)
            {
                try
                {
                    _hideUiField.SetValue(null, true);
                    StubLogger.Info("Bench: set Main.hideUI = true (HUD hidden).");
                }
                catch (Exception ex)
                {
                    StubLogger.Warn($"Bench: could not hide HUD: {ex.Message}");
                }
            }

            if (_opts.TriggerChaos && !_chaosTriggered && _hitSwitchMethod != null)
            {
                _chaosTriggered = true;
                _hitSwitchMethod.Invoke(null, new object[] { ChaosLeverTileX, ChaosLeverTileY });
                StubLogger.Info($"Bench: triggered Chaos Lever at ({ChaosLeverTileX}, {ChaosLeverTileY}).");
            }

            _moveDir = 1;
            _minecartAttemptCooldown = 0;
            _initialMinecartPositioned = false;
            _phase = BenchPhase.Warmup;
            _phaseStartTimestamp = now;

            StubLogger.Info(
                $"Bench: world active! Entering {_opts.WarmupSeconds}s warmup (mode={_opts.Mode}, " +
                $"lighting={ReadLightingModeName()}, focused={_settings.IsGameFocused}).");
        }

        private static void TickWarmup(long now)
        {
            EnsureForegroundWindow();
            double elapsed = (now - _phaseStartTimestamp) / (double)Stopwatch.Frequency;
            if (elapsed < _opts.WarmupSeconds) return;

            _captureControlTicks = 0;
            _captureCartTicks = 0;
            _captureOnTrackTicks = 0;
            _captureLastTileY = 0f;
            _captureMinTileX = float.MaxValue;
            _captureMaxTileX = float.MinValue;
            _captureLastTileX = 0f;
            _captureDistanceTiles = 0.0;
            _captureHasPos = false;
            _stats.Start(now);
            TerrariaHooks.ResetProfilerForBenchmark();
            GpuLightingHooks.ResetStats();
            DustBatchCacheHooks.ResetStats();
            PostDrawTilesCacheHooks.ResetStats();
            ActiveNpcCompactionHooks.ResetStats();
            TextLayoutCacheHooks.ResetStats();
            _phase = BenchPhase.Capturing;
            _phaseStartTimestamp = now;

            StubLogger.Info(
                $"Bench: warmup complete; capturing {_opts.DurationSeconds}s (mode={_opts.Mode}, " +
                $"lighting={ReadLightingModeName()}, focused={_settings.IsGameFocused}).");
        }

        private static void TickCapturing(long now)
        {
            double elapsed = (now - _phaseStartTimestamp) / (double)Stopwatch.Frequency;
            if (elapsed < _opts.DurationSeconds) return;

            _phase = BenchPhase.Completed;
            CompleteAndExit(now);
        }

        private static void CompleteAndExit(long now)
        {
            try
            {
                TerrariaHooks.FlushProfilerForBenchmark();

                BenchmarkSummary summary = _stats.ComputeSummary(Stopwatch.Frequency, now);
                string outDir = GetOutputDir();
                var meta = new BenchmarkRunMetadata
                {
                    TimestampUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    GameVersion = _gameVersion,
                    Tag = _opts.Tag ?? "",
                    Mode = _opts.Mode,
                    PlayerName = _resolvedPlayerName ?? _opts.PlayerName ?? "",
                    WorldName = _resolvedWorldName ?? _opts.WorldName ?? "",
                    LightingMode = ReadLightingModeName(),
                    TargetFps = _settings.TargetFps,
                    DisableVSync = _settings.DisableVSync,
                    EnableInterpolation = _settings.EnableInterpolation,
                    EnableProfiler = _settings.EnableProfiler,
                    EnableTileScratch = _settings.EnableTileScratch,
                    EnableNineSliceBatch = _settings.EnableNineSliceBatch,
                    EnableRtStagger = _settings.EnableRtStagger,
                    RtSliceCount = _settings.RtSliceCount,
                    EnableGpuLighting = _settings.EnableGpuLighting,
                    VanillaBaseline = _settings.VanillaBaseline,
                    TriggerChaos = _opts.TriggerChaos,
                    WarmupSeconds = _opts.WarmupSeconds,
                    DurationSeconds = _opts.DurationSeconds,
                    HookStatus = _settings.HookStatus ?? "",
                    RuntimeBuildId = FrameProfiler.RuntimeBuildId
                };

                _stats.WriteArtifacts(outDir, Stopwatch.Frequency, summary, meta);

                if (RenderTargetPacerHooks.Installed)
                {
                    StubLogger.Info($"Bench.RtSlice: tileCommits={RenderTargetPacerHooks.SlicedTileCommits} wallCommits={RenderTargetPacerHooks.SlicedWallCommits} tile2Commits={RenderTargetPacerHooks.SlicedTile2Commits} aborts={RenderTargetPacerHooks.SlicedAborts}");
                    StubLogger.Info($"Bench.RtWater: waterDrawn={RenderTargetPacerHooks.WaterDrawn} waterSkipped={RenderTargetPacerHooks.WaterSkipped} waterScroll={RenderTargetPacerHooks.WaterScrollUpdates} backDrawn={RenderTargetPacerHooks.BackWaterDrawn} backSkipped={RenderTargetPacerHooks.BackWaterSkipped} backScroll={RenderTargetPacerHooks.BackWaterScrollUpdates}");
                }
                if (WaterOptimizationHooks.Installed)
                {
                    double areaPct = WaterOptimizationHooks.TotalFullTiles > 0
                        ? (WaterOptimizationHooks.TotalTightTiles * 100.0) / WaterOptimizationHooks.TotalFullTiles
                        : 100.0;
                    StubLogger.Info(string.Format(
                        CultureInfo.InvariantCulture,
                        "Bench.WaterOpt: prepCalls={0} dedupHits={1} avgAreaPct={2:F1}% behindClamps={3}",
                        WaterOptimizationHooks.PrepareCalls, WaterOptimizationHooks.PrepareDedupHits, areaPct, WaterOptimizationHooks.BehindClamps));
                }
                if (DustBatchCacheHooks.Installed)
                {
                    StubLogger.Info($"Bench.DustCache: captures={DustBatchCacheHooks.DustCaptures} replays={DustBatchCacheHooks.DustReplays} bypassed={DustBatchCacheHooks.DustBypassed}");
                }
                if (PostDrawTilesCacheHooks.Installed)
                {
                    StubLogger.Info($"Bench.PostDrawCache: captures={PostDrawTilesCacheHooks.Captures} replays={PostDrawTilesCacheHooks.Replays} bypassed={PostDrawTilesCacheHooks.Bypassed}");
                }
                if (ActiveNpcCompactionHooks.Installed)
                {
                    double avgNpcs = ActiveNpcCompactionHooks.DamagePveCalls > 0
                        ? (double)ActiveNpcCompactionHooks.NpcSlotsVisited / ActiveNpcCompactionHooks.DamagePveCalls
                        : 0.0;
                    StubLogger.Info(string.Format(
                        CultureInfo.InvariantCulture,
                        "Bench.ActiveNpc: damagePveCalls={0} broadphaseCalls={1} avgCandidates={2:F2}/200 rebuilds={3}",
                        ActiveNpcCompactionHooks.DamagePveCalls, ActiveNpcCompactionHooks.BroadphaseCalls, avgNpcs, ActiveNpcCompactionHooks.Rebuilds));
                }
                if (ActivePlayerCompactionHooks.Installed)
                {
                    StubLogger.Info($"Bench.ActivePlayer: patchedLoops={ActivePlayerCompactionHooks.PatchedLoops} loopLimit={ActivePlayerCompactionHooks.PlayerLoopLimit}/255");
                }
                if (TextLayoutCacheHooks.Installed)
                {
                    StubLogger.Info(TextLayoutCacheHooks.FormatDiagnostics());
                }
                if (GpuLightingHooks.Installed)
                {
                    StubLogger.Info($"Bench.GpuLight: {GpuLightingHooks.GetDiagnosticState()} lightUploads={GpuLightingHooks.LightUploads} tileComposites={GpuLightingHooks.GpuTileComposites} wallComposites={GpuLightingHooks.GpuWallComposites} tile2Composites={GpuLightingHooks.GpuTile2Composites} waterComposites={GpuLightingHooks.GpuWaterComposites} backWaterComposites={GpuLightingHooks.GpuBackWaterComposites} scrollTiles={GpuLightingHooks.ScrollTileUpdates} scrollWalls={GpuLightingHooks.ScrollWallUpdates} skipTiles={GpuLightingHooks.SkippedTileRebuilds} skipWalls={GpuLightingHooks.SkippedWallRebuilds} skipTile2={GpuLightingHooks.SkippedTile2Rebuilds} fullTiles={GpuLightingHooks.FullAlbedoTileRebuilds}(dirty={GpuLightingHooks.FullTileDirty},per={GpuLightingHooks.FullTilePeriodic},plan={GpuLightingHooks.FullTilePlan}) fullWalls={GpuLightingHooks.FullAlbedoWallRebuilds}");
                }
                if (AsyncLightingHooks.Installed)
                {
                    StubLogger.Info($"Bench.AsyncLight: {AsyncLightingHooks.GetDiagnosticState()}");
                }
                if (AsyncLiquidPrepHooks.Installed)
                {
                    StubLogger.Info($"Bench.AsyncLiquid: {AsyncLiquidPrepHooks.DescribeStats()}");
                }
                if (AsyncMinimapHooks.Installed)
                {
                    StubLogger.Info($"Bench.AsyncMinimap: {AsyncMinimapHooks.FormatDiagnostics()}");
                }
                if (ChunkGeometryHooks.Installed)
                {
                    StubLogger.Info($"Bench.ChunkGeom: {ChunkGeometryHooks.GetDiagnosticSummary()}");
                }
                if (WorkerThreadBudgetHooks.Installed)
                {
                    StubLogger.Info($"Bench.ThreadBudget: maxFastParallel={WorkerThreadBudgetHooks.MaxFastParallelThreads} bgWorkers={WorkerThreadBudgetHooks.RecommendedBackgroundWorkers} forceInline={WorkerThreadBudgetHooks.ForceCallingThread} calls={WorkerThreadBudgetHooks.FastParallelCalls} inline={WorkerThreadBudgetHooks.InlineCalls} capped={WorkerThreadBudgetHooks.CappedParallelCalls}");
                }
                if (AsyncIoWriter.IsSharedInitialized)
                {
                    var io = AsyncIoWriter.Shared;
                    StubLogger.Info($"Bench.AsyncIo: enqueued={io.EnqueuedRecords} written={io.WrittenRecords} dropped={io.DroppedRecords} errors={io.WriteErrors} batches={io.FlushBatches}");
                }

                if (_captureHasPos)
                {
                    StubLogger.Info(string.Format(
                        CultureInfo.InvariantCulture,
                        "Bench.Movement: ticks={0} cartTicks={1} onTrackTicks={2} tileX=[{3:F1}..{4:F1}] tileY={5:F1} distance={6:F1}tiles",
                        _captureControlTicks, _captureCartTicks, _captureOnTrackTicks, _captureMinTileX, _captureMaxTileX, _captureLastTileY, _captureDistanceTiles));
                }

                StubLogger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Bench.Complete: mode={0} lighting={1} frames={2} elapsed={3:F2}s fps={4:F1} 1%low={5:F1} 0.1%low={6:F1} " +
                        "frame_ms[avg={7:F2} p50={8:F2} p95={9:F2} p99={10:F2} max={11:F2}] " +
                        "draw_ms[avg={12:F2} p95={13:F2} p99={14:F2} max={15:F2}] " +
                        "over[>8={16} >12={17} >16.7={18} >20={19}] unfocused={20} out='{21}'",
                        meta.Mode, meta.LightingMode, summary.FrameCount, summary.ElapsedSeconds,
                        summary.AvgFps, summary.OnePercentLowFps, summary.PointOnePercentLowFps,
                        summary.FrameAvgMs, summary.FrameP50Ms, summary.FrameP95Ms, summary.FrameP99Ms, summary.FrameMaxMs,
                        summary.DrawAvgMs, summary.DrawP95Ms, summary.DrawP99Ms, summary.DrawMaxMs,
                        summary.FrameOver8Ms, summary.FrameOver12Ms, summary.FrameOver16Ms, summary.FrameOver20Ms,
                        summary.UnfocusedFrames, outDir));
            }
            catch (Exception ex)
            {
                StubLogger.Error("Bench: failed while writing artifacts", ex);
                Program.TerminateSelf(6);
                return;
            }

            Program.TerminateSelf(0);
        }

        private static void CopyIntoPostfix(object p)
        {
            if (!_active || (_phase != BenchPhase.Warmup && _phase != BenchPhase.Capturing)) return;
            if (p == null) return;

            try
            {
                object localPlayer = _getLocalPlayerMethod.Invoke(null, null);
                if (!ReferenceEquals(p, localPlayer)) return;

                KeepPlayerAlive(p);

                _controlLeftField.SetValue(p, false);
                _controlRightField.SetValue(p, false);
                _controlUpField.SetValue(p, false);
                _controlDownField.SetValue(p, false);
                _controlJumpField.SetValue(p, false);
                _controlMountField.SetValue(p, false);
                _controlUseItemField.SetValue(p, false);
                _controlHookField.SetValue(p, false);
                _controlInvField.SetValue(p, false);

                GetVector2(_positionField.GetValue(p), out float posX, out float posY);
                GetVector2(_velocityField.GetValue(p), out float velX, out float velY);
                float tileX = posX / 16f;

                object mountObj = _playerMountField.GetValue(p);
                bool inCart = mountObj != null && (bool)_mountCartProp.GetValue(mountObj, null);
                bool onTrack = _onTrackField != null && (bool)_onTrackField.GetValue(p);

                if (_phase == BenchPhase.Capturing)
                {
                    _captureControlTicks++;
                    if (inCart) _captureCartTicks++;
                    if (onTrack) _captureOnTrackTicks++;
                    _captureLastTileY = posY / 16f;
                    if (tileX < _captureMinTileX) _captureMinTileX = tileX;
                    if (tileX > _captureMaxTileX) _captureMaxTileX = tileX;
                    if (_captureHasPos) _captureDistanceTiles += Math.Abs(tileX - _captureLastTileX);
                    _captureLastTileX = tileX;
                    _captureHasPos = true;
                }

                string mode = _opts.Mode;
                if (mode == "idle")
                {
                    return;
                }

                if (mode == "walk")
                {
                    if (tileX >= 2350f) _moveDir = -1;
                    else if (tileX <= 1850f) _moveDir = 1;

                    if (_moveDir > 0) _controlRightField.SetValue(p, true);
                    else _controlLeftField.SetValue(p, true);
                    return;
                }

                if (mode == "walk-straight")
                {
                    // Stand still during warmup so world/lighting/chaos settle at spawn (2100, 243),
                    // then walk strictly right along the flat corridor without ever reversing.
                    if (_phase == BenchPhase.Capturing && tileX < 2765f)
                    {
                        _controlRightField.SetValue(p, true);
                    }
                    return;
                }

                if (mode == "minecart")
                {

                    bool offTrackOnFloor = inCart && !onTrack && Math.Abs(velY) < 0.01f && Math.Abs((posY / 16f) - (MinecartTrackTileY - 3f)) > 3.5f;
                    if (!inCart || offTrackOnFloor)
                    {
                        if (_minecartAttemptCooldown > 0)
                        {
                            _minecartAttemptCooldown--;
                            return;
                        }

                        MountOnMinecartTrack(p, mountObj);
                        _minecartAttemptCooldown = 20;
                        _moveDir = 1;
                        return;
                    }

                    _cartFlipField?.SetValue(p, false);
                    if (velX > 2.5f) _moveDir = 1;
                    else if (velX < -2.5f) _moveDir = -1;

                    if (tileX >= 2765f) _moveDir = -1;
                    else if (tileX <= 1435f) _moveDir = 1;

                    if (_moveDir > 0)
                    {
                        _controlRightField.SetValue(p, true);
                        _releaseRightField?.SetValue(p, false);
                    }
                    else
                    {
                        _controlLeftField.SetValue(p, true);
                        _releaseLeftField?.SetValue(p, false);
                    }
                }
            }
            catch
            {
            }
        }

        private static void MountOnMinecartTrack(object player, object mountObj)
        {
            if (mountObj == null || _mountSetMountMethod == null || _minecartGetOnTrackMethod == null) return;
            const int MechanicalMinecartMountId = 11;

            // Mount FIRST so Mount.SetMount applies heightBoost to player.height before GetOnTrack computes rail position.
            _mountSetMountMethod.Invoke(mountObj, new object[] { MechanicalMinecartMountId, player });

            int width = (int)_entityWidthField.GetValue(player);
            int height = (int)_entityHeightField.GetValue(player);
            object settings = _minecartSettingsField.GetValue(player);
            object posBox = Activator.CreateInstance(_positionField.FieldType);

            object[] args = new object[] { MinecartTrackTileX, MinecartTrackTileY, posBox, width, height, settings };
            bool onTrack = (bool)_minecartGetOnTrackMethod.Invoke(null, args);
            if (onTrack)
            {
                _positionField.SetValue(player, args[2]);
                SetVector2(player, _velocityField, 12f, 0f);
                _cartFlipField?.SetValue(player, false);
                if (!_initialMinecartPositioned)
                {
                    _initialMinecartPositioned = true;
                    StubLogger.Info($"Bench: mounted Mechanical Minecart (id={MechanicalMinecartMountId}) on track ({MinecartTrackTileX}, {MinecartTrackTileY}).");
                }
            }
            else
            {
                StubLogger.Warn($"Bench: Minecart.GetOnTrack returned false at ({MinecartTrackTileX}, {MinecartTrackTileY}).");
            }
        }

        private static void KeepPlayerAlive(object player)
        {
            if (_statLifeField != null && _statLifeMax2Field != null)
            {
                object maxLife = _statLifeMax2Field.GetValue(player);
                _statLifeField.SetValue(player, maxLife);
            }
            _immuneField?.SetValue(player, true);
            _immuneNoBlinkField?.SetValue(player, true);
            _immuneTimeField?.SetValue(player, 60);
        }

        private static void ApplyLightingOverride()
        {
            if (string.IsNullOrWhiteSpace(_opts.LightingMode) || _lightingModeProp == null || _lightModeEnum == null)
                return;

            try
            {
                object parsed = Enum.Parse(_lightModeEnum, _opts.LightingMode.Trim(), ignoreCase: true);
                _lightingModeProp.SetValue(null, parsed, null);
                StubLogger.Info($"Bench: set Lighting.Mode = {parsed}.");
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Bench: could not apply lighting mode '{_opts.LightingMode}': {ex.Message}");
            }
        }

        private static string ReadLightingModeName()
        {
            if (_lightingModeProp == null) return "unknown";
            try { return _lightingModeProp.GetValue(null, null)?.ToString() ?? "unknown"; }
            catch { return "unknown"; }
        }

        private static void EnsureForegroundWindow()
        {
            if (_focusNudged || _settings.IsGameFocused) return;
            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    IntPtr hwnd = current.MainWindowHandle;
                    if (hwnd != IntPtr.Zero)
                    {
                        ShowWindow(hwnd, SwRestore);
                        SetForegroundWindow(hwnd);
                        _focusNudged = true;
                    }
                }
            }
            catch
            {
            }
        }

        private static object FindSaveEntry(IList list, string requestedName, bool requireValidWorld)
        {
            if (list == null || list.Count == 0) return null;

            string target = string.IsNullOrWhiteSpace(requestedName) ? null : requestedName.Trim();
            object firstValid = null;

            for (int i = 0; i < list.Count; i++)
            {
                object item = list[i];
                if (item == null) continue;

                if (requireValidWorld && _worldIsValidProp != null)
                {
                    bool valid = (bool)_worldIsValidProp.GetValue(item, null);
                    if (!valid) continue;
                }

                if (firstValid == null) firstValid = item;
                if (target == null) return item;

                string name = ReadEntryName(item);
                string path = _fileDataPathProp?.GetValue(item, null) as string;
                string stem = !string.IsNullOrEmpty(path) ? Path.GetFileNameWithoutExtension(path) : null;

                if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stem, target, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return target == null ? firstValid : null;
        }

        private static string ReadEntryName(object fileData)
        {
            if (fileData == null) return "";
            string name = _fileDataNameField?.GetValue(fileData) as string;
            if (!string.IsNullOrWhiteSpace(name)) return name;
            string path = _fileDataPathProp?.GetValue(fileData, null) as string;
            return !string.IsNullOrWhiteSpace(path) ? Path.GetFileNameWithoutExtension(path) : "";
        }

        private static void GetVector2(object vecObj, out float x, out float y)
        {
            x = (float)_vecXField.GetValue(vecObj);
            y = (float)_vecYField.GetValue(vecObj);
        }

        private static void SetVector2(object target, FieldInfo vecField, float x, float y)
        {
            object boxed = Activator.CreateInstance(vecField.FieldType);
            _vecXField.SetValue(boxed, x);
            _vecYField.SetValue(boxed, y);
            vecField.SetValue(target, boxed);
        }

        private static bool ReadStaticBool(FieldInfo field, bool fallback)
        {
            if (field == null) return fallback;
            try { return (bool)field.GetValue(null); } catch { return fallback; }
        }

        private static int ReadStaticInt(FieldInfo field, int fallback)
        {
            if (field == null) return fallback;
            try { return (int)field.GetValue(null); } catch { return fallback; }
        }

        private static string GetOutputDir()
        {
            if (!string.IsNullOrWhiteSpace(_opts?.OutputDir)) return _opts.OutputDir;
            return Path.Combine(StubLogger.LogDirectory, "bench");
        }
    }
}
