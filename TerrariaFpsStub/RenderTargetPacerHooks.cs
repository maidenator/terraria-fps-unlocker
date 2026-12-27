using System;
using System.Reflection;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Staggers Main.RenderToTargets (1 target per frame) and optionally time-slices heavy
    /// rtSolid / rtWalls rebuilds across multiple frames using double-buffered PreserveContents targets.
    /// </summary>
    internal static class RenderTargetPacerHooks
    {
        private enum ActiveSliceKind { None = 0, SolidTile = 1, Wall = 2, NonSolidTile = 3 }

        private sealed class SlicedLayerState
        {
            public object BufferA;
            public object BufferB;
            public object OriginalTarget;
            public int Width;
            public int Height;

            public bool Active;
            public bool IsAlbedoJob;
            public int SliceIndex;
            public int SliceCount;
            public float AnchorScreenX;
            public float AnchorScreenY;
            public float AnchorTargetX;
            public float AnchorTargetY;
            public object StagingTarget;

            public void ResetJob()
            {
                Active = false;
                IsAlbedoJob = false;
                SliceIndex = 0;
                SliceCount = 0;
                StagingTarget = null;
            }

            public void DisposeBuffers(object keepTarget)
            {
                ResetJob();
                TryDisposeIfNot(BufferA, keepTarget);
                TryDisposeIfNot(BufferB, keepTarget);
                BufferA = null;
                BufferB = null;
                OriginalTarget = null;
                Width = 0;
                Height = 0;
            }

            private static void TryDisposeIfNot(object rt, object keep)
            {
                if (rt == null || ReferenceEquals(rt, keep)) return;
                try { if (rt is IDisposable d) d.Dispose(); } catch { }
            }
        }

        private static bool _installed;
        private static bool _slicingSupported;
        private static RuntimeSettings _settings;
        private static readonly RenderTargetScheduler _scheduler = new RenderTargetScheduler();

        private static readonly SlicedLayerState _tileSliceState = new SlicedLayerState();
        private static readonly SlicedLayerState _wallSliceState = new SlicedLayerState();
        private static readonly SlicedLayerState _tile2SliceState = new SlicedLayerState();
        private static readonly SlicedLayerState _waterSliceState = new SlicedLayerState();
        private static readonly SlicedLayerState _backWaterSliceState = new SlicedLayerState();
        private static Func<object> _getTilesRenderer;
        private static NonSolidSpecialCacheBuffer _tile2SpecialCache;

        private static ActiveSliceKind _activeSliceKind;
        private static int _activeSliceIndex;
        private static int _activeSliceCount;

        private static Func<bool> _getRender;
        private static Func<bool> _getRenderNow;
        private static Func<int> _getRenderCount;
        private static Action<bool> _setBgSwapPending;

        private static Func<object> _getWaterTarget;
        private static Func<object> _getBackWaterTarget;
        private static Func<object> _getBackgroundTarget;
        private static Func<object> _getBackgroundTargetSwap;
        private static Func<object> _getWallTarget;
        private static Func<object> _getTileTarget;
        private static Func<object> _getTile2Target;

        private static Func<object, bool> _isPartiallyOffscreen;
        private static Action<object, Action> _updateContent;
        private static Action _lastPass;
        private static int _loggedFailures;
        private static readonly LayerDraw _layerDraw = new LayerDraw();

        private static Func<object, object> _getWslTarget;
        private static Action<object, object, float, float> _commitWslTarget;
        private static Func<object, object> _clonePreserveTarget;
        private static RenderTargetSliceDelegates.TargetHealthDelegate _checkTargetHealth;
        private static RenderTargetSliceDelegates.ExecuteSlicedTargetDelegate _executeSlicedTarget;

        private static MethodInfo _renderWaterMethod;
        private static MethodInfo _renderBackWaterMethod;
        private static MethodInfo _renderBackgroundMethod;
        private static MethodInfo _renderWallsAndBlacksMethod;
        private static MethodInfo _renderWallsMethod;
        private static MethodInfo _renderTilesMethod;
        private static MethodInfo _renderTiles2Method;
        private static MethodInfo _applyPendingBgSwapMethod;

        private static object _boundMain;
        private static Action _renderWaterAction;
        private static Action _renderBackWaterAction;
        private static Action _renderBackgroundAction;
        private static Action _renderWallsAndBlacksAction;
        private static Action _renderWallsAction;
        private static Action _renderTilesAction;
        private static Action _renderTiles2Action;
        private static Action _applyPendingBgSwapAction;

        private static bool _executingScheduledTile;
        public static bool IsScheduledTileExecution => _executingScheduledTile;
        public static bool Installed => _installed;
        public static bool IsSlicingSupported => _slicingSupported;
        internal static object GetWslTargetForGpuLight(object wsl) => _getWslTarget != null ? _getWslTarget(wsl) : null;

        private static RenderTargetSliceDelegates.HasVisibleLiquidDelegate _hasVisibleLiquid;
        private static GpuLightingDelegates.ReadWslBoundsDelegate _waterReadWslBounds;
        private static GpuLightingDelegates.ReadCameraTargetOriginDelegate _waterReadCamOrigin;
        private static GpuLightingDelegates.ExecuteScrollBlitDelegate _waterExecuteScrollBlit;
        private static ScrollCopyPlan _pendingWaterPlan;
        private static Action _pendingWaterRenderAction;
        private static readonly Action _runWaterStrip1Delegate = RunPendingWaterStrip1;
        private static readonly Action _runWaterStrip2Delegate = RunPendingWaterStrip2;
        private const int WaterScrollMarginTiles = 2;
        private const int WaterPeriodicRefreshCycles = 8;
        private static int _lastWaterAnimFrame = -1;
        private static int _lastBackWaterAnimFrame = -1;
        private static int _waterScrollCycles;
        private static int _backWaterScrollCycles;

        private static readonly Action NoOpRenderAction = () => { };
        private static bool _waterCleanEmpty;
        private static bool _backWaterCleanEmpty;
        private static object _lastWaterRt;
        private static object _lastBackWaterRt;
        public static long WaterDrawn;
        public static long WaterSkipped;
        public static long BackWaterDrawn;
        public static long BackWaterSkipped;
        public static long WaterScrollUpdates;
        public static long BackWaterScrollUpdates;

        private static long _slicedTileCommits;
        private static long _slicedWallCommits;
        private static long _slicedTile2Commits;
        private static long _slicedAborts;
        public static long SlicedTileCommits => _slicedTileCommits;
        public static long SlicedWallCommits => _slicedWallCommits;
        public static long SlicedTile2Commits => _slicedTile2Commits;
        public static long SlicedAborts => _slicedAborts;

        public static void Reset()
        {
            _scheduler.Reset();
            _tileSliceState.ResetJob();
            _wallSliceState.ResetJob();
            _tile2SliceState.ResetJob();
            _waterSliceState.ResetJob();
            _backWaterSliceState.ResetJob();
            _activeSliceKind = ActiveSliceKind.None;
            _executingScheduledTile = false;
            _waterCleanEmpty = false;
            _backWaterCleanEmpty = false;
            _lastWaterAnimFrame = -1;
            _lastBackWaterAnimFrame = -1;
            _waterScrollCycles = 0;
            _backWaterScrollCycles = 0;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm, RuntimeSettings settings)
        {
            if (_installed || harmony == null || terrariaAsm == null || settings == null) return;
            _settings = settings;

            try
            {
                const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags InstanceAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                if (mainType == null) return;

                MethodInfo renderToTargets = mainType.GetMethod("RenderToTargets", InstanceAny, null, Type.EmptyTypes, null);
                FieldInfo tileTargetField = mainType.GetField("tileTarget", StaticAny);
                Type wslType = tileTargetField?.FieldType;
                if (renderToTargets == null || wslType == null)
                {
                    StubLogger.Warn("RtStagger: RenderToTargets or WorldSceneLayerTarget not found; disabled.");
                    return;
                }

                _getRender = RenderTargetSliceDelegates.BuildStaticFieldGetter<bool>(mainType.GetField("render", StaticAny));
                _getRenderNow = RenderTargetSliceDelegates.BuildStaticFieldGetter<bool>(mainType.GetField("renderNow", StaticAny));
                _getRenderCount = RenderTargetSliceDelegates.BuildStaticFieldGetter<int>(mainType.GetField("renderCount", StaticAny));
                _setBgSwapPending = RenderTargetSliceDelegates.BuildStaticFieldSetter<bool>(mainType.GetField("backgroundTargetSwapPending", StaticAny));

                _getWaterTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(mainType.GetField("waterTarget", StaticAny));
                _getBackWaterTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(mainType.GetField("backWaterTarget", StaticAny));
                _getBackgroundTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(mainType.GetField("backgroundTarget", StaticAny));
                _getBackgroundTargetSwap = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(mainType.GetField("backgroundTargetSwap", StaticAny));
                _getWallTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(mainType.GetField("wallTarget", StaticAny));
                _getTileTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(tileTargetField);
                _getTile2Target = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(mainType.GetField("tile2Target", StaticAny));

                MethodInfo isOffscreenGetter = wslType.GetProperty("IsPartiallyOffscreen", InstanceAny)?.GetGetMethod(true);
                MethodInfo updateContentMethod = wslType.GetMethod("UpdateContent", InstanceAny, null, new[] { typeof(Action) }, null);

                _isPartiallyOffscreen = RenderTargetSliceDelegates.BuildInstanceBoolGetter(wslType, isOffscreenGetter);
                _updateContent = RenderTargetSliceDelegates.BuildUpdateContentInvoker(wslType, updateContentMethod);

                _renderWaterMethod = mainType.GetMethod("RenderWater", InstanceAny, null, Type.EmptyTypes, null);
                _renderBackWaterMethod = mainType.GetMethod("RenderBackgroundWater", InstanceAny, null, Type.EmptyTypes, null);
                _renderBackgroundMethod = mainType.GetMethod("RenderBackground", InstanceAny, null, Type.EmptyTypes, null);
                _renderWallsAndBlacksMethod = mainType.GetMethod("RenderWallsAndBlacks", InstanceAny, null, Type.EmptyTypes, null);
                _renderWallsMethod = mainType.GetMethod("RenderWalls", InstanceAny, null, Type.EmptyTypes, null);
                _renderTilesMethod = mainType.GetMethod("RenderTiles", InstanceAny, null, Type.EmptyTypes, null);
                _renderTiles2Method = mainType.GetMethod("RenderTiles2", InstanceAny, null, Type.EmptyTypes, null);
                _applyPendingBgSwapMethod = mainType.GetMethod("ApplyPendingBackgroundTargetSwap", InstanceAny, null, Type.EmptyTypes, null);

                if (_getRender == null || _getRenderNow == null || _getRenderCount == null || _setBgSwapPending == null
                    || _getWaterTarget == null || _getBackWaterTarget == null || _getBackgroundTarget == null
                    || _getBackgroundTargetSwap == null || _getWallTarget == null || _getTileTarget == null || _getTile2Target == null
                    || _isPartiallyOffscreen == null || _updateContent == null
                    || _renderWaterMethod == null || _renderBackWaterMethod == null || _renderBackgroundMethod == null
                    || _renderWallsAndBlacksMethod == null || _renderTilesMethod == null || _renderTiles2Method == null
                    || _applyPendingBgSwapMethod == null)
                {
                    StubLogger.Warn("RtStagger: required RenderToTargets members could not be bound; disabled.");
                    return;
                }

                if (!GraphicsDeviceHooks.Install(harmony, mainType))
                {
                    StubLogger.Warn("RtStagger: unsafe DoDraw call boundary; leaving world redraws vanilla.");
                    return;
                }
                TryInstallSlicingSupport(harmony, terrariaAsm, mainType, wslType);
                _hasVisibleLiquid = RenderTargetSliceDelegates.BuildHasVisibleLiquidScanner(mainType);

                var prefix = new HarmonyMethod(typeof(RenderTargetPacerHooks), nameof(RenderToTargetsPrefix))
                {
                    priority = Priority.Low
                };
                harmony.Patch(renderToTargets, prefix: prefix);
                GraphicsDeviceHooks.DrawSettings = settings;
                _installed = true;

                StubLogger.Info($"RtStagger: patched Main.RenderToTargets (FIFO 1-target-per-frame active; slicingSupported={_slicingSupported}, rtSlice={settings.RtSliceCount}, waterSkip={_hasVisibleLiquid != null}).");
            }
            catch (Exception ex)
            {
                StubLogger.Error("RtStagger: failed to install hooks", ex);
            }
        }

        private static void TryInstallSlicingSupport(Harmony harmony, Assembly terrariaAsm, Type mainType, Type wslType)
        {
            try
            {
                const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags InstanceAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                FieldInfo targetField = wslType.GetField("_target", InstanceAny);
                FieldInfo posField = wslType.GetField("_position", InstanceAny);
                Type tdType = terrariaAsm.GetType("Terraria.GameContent.Drawing.TileDrawing", false);
                if (targetField == null || posField == null || tdType == null || _renderWallsMethod == null)
                {
                    StubLogger.Warn("RtSlice: missing WorldSceneLayerTarget or TileDrawing fields; slicing disabled.");
                    return;
                }

                MethodInfo getDrawArea = tdType.GetMethod("GetScreenDrawArea", StaticAny);
                MethodInfo clearCached = tdType.GetMethod("ClearCachedTileDraws", InstanceAny, null, new[] { typeof(bool) }, null);
                if (getDrawArea == null || clearCached == null)
                {
                    StubLogger.Warn("RtSlice: missing GetScreenDrawArea or ClearCachedTileDraws; slicing disabled.");
                    return;
                }

                Type rtType = targetField.FieldType;
                Type vec2Type = posField.FieldType;

                _getWslTarget = RenderTargetSliceDelegates.BuildGetWslTarget(wslType, targetField);
                _commitWslTarget = RenderTargetSliceDelegates.BuildCommitWslTarget(wslType, targetField, posField, vec2Type);
                _checkTargetHealth = RenderTargetSliceDelegates.BuildTargetHealthChecker(rtType);
                _clonePreserveTarget = RenderTargetSliceDelegates.BuildClonePreserveTarget(mainType, rtType);
                _executeSlicedTarget = RenderTargetSliceDelegates.BuildExecuteSlicedTarget(mainType, rtType, vec2Type);

                if (_getWslTarget == null || _commitWslTarget == null || _checkTargetHealth == null
                    || _clonePreserveTarget == null || _executeSlicedTarget == null)
                {
                    StubLogger.Warn("RtSlice: failed to emit one or more slicing delegates; slicing disabled.");
                    return;
                }

                harmony.Patch(getDrawArea, postfix: new HarmonyMethod(typeof(RenderTargetPacerHooks), nameof(GetScreenDrawAreaPostfix)));
                harmony.Patch(clearCached, prefix: new HarmonyMethod(typeof(RenderTargetPacerHooks), nameof(ClearCachedTileDrawsPrefix)));
                TryBindNonSolidSpecialCache(mainType, tdType);
                _waterReadWslBounds = GpuLightingDelegates.BuildReadWslBounds(wslType);
                _waterReadCamOrigin = GpuLightingDelegates.BuildReadCameraTargetOrigin(mainType, rtType);
                _waterExecuteScrollBlit = GpuLightingDelegates.BuildExecuteScrollBlit(mainType, rtType);
                _slicingSupported = true;
            }
            catch (Exception ex)
            {
                StubLogger.Warn("RtSlice: disabled due to init error: " + ex.Message);
                _slicingSupported = false;
            }
        }

        private static void TryBindNonSolidSpecialCache(Type mainType, Type tdType)
        {
            try
            {
                const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Func<object> getTr = RenderTargetSliceDelegates.BuildMainTilesRendererGetter(mainType);
                FieldInfo fCount = tdType.GetField("_specialsCount", InstAny);
                FieldInfo fPos = tdType.GetField("_specialPositions", InstAny);
                FieldInfo fVines = tdType.GetField("_vineRootsPositions", InstAny);
                FieldInfo fRevVines = tdType.GetField("_reverseVineRootsPositions", InstAny);

                var gCount = RenderTargetSliceDelegates.BuildInstanceObjectFieldGetter(tdType, fCount);
                var sCount = RenderTargetSliceDelegates.BuildInstanceObjectFieldSetter(tdType, fCount);
                var gPos = RenderTargetSliceDelegates.BuildInstanceObjectFieldGetter(tdType, fPos);
                var sPos = RenderTargetSliceDelegates.BuildInstanceObjectFieldSetter(tdType, fPos);
                var gVines = RenderTargetSliceDelegates.BuildInstanceObjectFieldGetter(tdType, fVines);
                var sVines = RenderTargetSliceDelegates.BuildInstanceObjectFieldSetter(tdType, fVines);
                var gRev = RenderTargetSliceDelegates.BuildInstanceObjectFieldGetter(tdType, fRevVines);
                var sRev = RenderTargetSliceDelegates.BuildInstanceObjectFieldSetter(tdType, fRevVines);

                if (getTr == null || gCount == null || sCount == null || gPos == null || sPos == null
                    || gVines == null || sVines == null || gRev == null || sRev == null)
                {
                    StubLogger.Warn("RtSlice: non-solid special-cache fields unavailable; Tile2 slicing will run without special-cache double buffering.");
                    return;
                }

                _getTilesRenderer = getTr;
                _tile2SpecialCache = new NonSolidSpecialCacheBuffer(gCount, sCount, gPos, sPos, gVines, sVines, gRev, sRev);
            }
            catch (Exception ex)
            {
                StubLogger.Warn("RtSlice: failed to bind non-solid special-cache swapper: " + ex.Message);
            }
        }

        private static bool RenderToTargetsPrefix(object __instance)
        {
            if (_settings == null || !_settings.EnableRtStagger)
                return true;

            try
            {
                _lastPass = null;
                if (!ReferenceEquals(_boundMain, __instance))
                    BindMainActions(__instance);

                var recovery = GraphicsDeviceHooks.Recovery;
                recovery.ObserveLayer(_getTileTarget());
                if (!GraphicsDeviceHooks.CanRedraw())
                {
                    Reset();
                    return false;
                }
                if (recovery.Disabled && !recovery.Stale && !recovery.Validating) return true;
                GraphicsDeviceHooks.MarkRendered();
                if (recovery.BeginRecovery())
                {
                    Reset();
                    _setBgSwapPending(false);
                    DropBuffers(_tileSliceState, _getTileTarget());
                    DropBuffers(_tile2SliceState, _getTile2Target());
                    DropBuffers(_wallSliceState, _getWallTarget());
                    DropBuffers(_waterSliceState, _getWaterTarget());
                    DropBuffers(_backWaterSliceState, _getBackWaterTarget());
                    GraphicsDeviceHooks.ClearWorldTextures();
                    GpuLightingHooks.InvalidateGraphics();
                    ChunkGeometryHooks.InvalidateAll();
                    WaterOptimizationHooks.Reset();
                    AsyncLiquidPrepHooks.Reset();
                    DustBatchCacheHooks.Reset(disposeGpu: true);
                    PostDrawTilesCacheHooks.Reset(disposeGpu: true);
                    GpuSpriteVertexCache.DisposeShared();
                    HudRefreshHooks.Invalidate();
                    ScreenPassOptimizationHooks.Reset();
                    StubLogger.Info("Graphics: invalidated world caches; rebuilding targets.");
                }
                if (GraphicsDeviceHooks.BatchOpen)
                    throw new InvalidOperationException("SpriteBatch already open on entry to RenderToTargets.");
                if (recovery.Rebuilding)
                {
                    // Rebuild directly as GPU-lit albedo when GPU lighting is active so recovery
                    // completes in one clean pass without a CPU-lit -> GPU-lit flicker transition.
                    bool gpuPrime = GpuLightingHooks.Installed && GpuLightingHooks.TryPrimeForRecovery();
                    bool gpuWater = gpuPrime && GpuLightingHooks.IsWaterGpuLightingReady;
                    bool gpuTile2 = gpuPrime && GpuLightingHooks.IsTile2GpuLightingReady;

                    RebuildWithOptionalAlbedo(_getWaterTarget(), _renderWaterAction, gpuWater);
                    GpuLightingHooks.NotifyWaterTargetUpdated(false, gpuWater);
                    RebuildWithOptionalAlbedo(_getBackWaterTarget(), _renderBackWaterAction, gpuWater);
                    GpuLightingHooks.NotifyWaterTargetUpdated(true, gpuWater);
                    Rebuild(_getBackgroundTarget(), _renderBackgroundAction);
                    RebuildWithOptionalAlbedo(_getWallTarget(), gpuPrime ? (_renderWallsAction ?? _renderWallsAndBlacksAction) : _renderWallsAndBlacksAction, gpuPrime);
                    GpuLightingHooks.NotifyWallTargetUpdated(gpuPrime);
                    RebuildWithOptionalAlbedo(_getTileTarget(), _renderTilesAction, gpuPrime);
                    GpuLightingHooks.NotifyTileTargetUpdated(gpuPrime);
                    RebuildWithOptionalAlbedo(_getTile2Target(), _renderTiles2Action, gpuTile2);
                    GpuLightingHooks.NotifyTile2TargetUpdated(gpuTile2);

                    recovery.Rebuilt();
                    return false;
                }
                // Keep our freshly rebuilt targets intact during the 2 validation frames rather
                // than letting vanilla RenderToTargets overwrite them back to CPU-lit.
                if (recovery.Validating) return false;

                bool render = _getRender();
                bool renderNow = _getRenderNow();
                int renderCount = _getRenderCount();
                int tileSlices = (_slicingSupported && _settings.RtSliceCount >= 2) ? _settings.RtSliceCount : 0;
                int wallSlices = RenderTargetScheduler.ComputeWallSliceCount(tileSlices);
                int tile2Slices = RenderTargetScheduler.ComputeNonSolidSliceCount(tileSlices, GpuLightingHooks.IsActiveNow);

                if (render)
                {
                    if (renderNow)
                    {
                        _scheduler.Reset();
                        _tileSliceState.ResetJob();
                        _wallSliceState.ResetJob();
                        _tile2SliceState.ResetJob();
                        _waterSliceState.ResetJob();
                        _backWaterSliceState.ResetJob();
                        _waterCleanEmpty = false;
                        _backWaterCleanEmpty = false;
                        _lastWaterAnimFrame = -1;
                        _lastBackWaterAnimFrame = -1;
                        _waterScrollCycles = 0;
                        _backWaterScrollCycles = 0;
                        GpuLightingHooks.NotifyTargetsResetToCpuLit();
                        return true;
                    }

                    bool gpuWaterNow = GpuLightingHooks.Installed && GpuLightingHooks.IsActiveNow && GpuLightingHooks.IsWaterGpuLightingReady;
                    bool gpuTile2Now = GpuLightingHooks.Installed && GpuLightingHooks.IsActiveNow && GpuLightingHooks.IsTile2GpuLightingReady;
                    int waterDivisor = gpuWaterNow
                        ? (WaterOptimizationHooks.HasActiveLiquidFlow ? 2 : 3)
                        : 1;
                    // Keep Tile2 at full 15 Hz cadence so animated non-solid blocks (campfires, torches,
                    // furnaces, fountains, monoliths) animate smoothly even while standing still.
                    _scheduler.EnqueueFromRenderCount(renderCount, waterDivisor, tile2ThrottleDivisor: 1);

                    if (GpuLightingHooks.Installed)
                    {
                        bool gpuNow = GpuLightingHooks.IsActiveNow;
                        if (gpuNow != GpuLightingHooks.TileTargetIsAlbedo) _scheduler.Enqueue(RenderTargetJob.Tile);
                        if (gpuNow != GpuLightingHooks.WallTargetIsAlbedo) _scheduler.Enqueue(RenderTargetJob.Wall);
                        if (gpuTile2Now != GpuLightingHooks.Tile2TargetIsAlbedo || (gpuTile2Now && GpuLightingHooks.IsTile2Dirty))
                            _scheduler.Enqueue(RenderTargetJob.Tile2);
                        if (gpuWaterNow != GpuLightingHooks.WaterTargetIsAlbedo) _scheduler.Enqueue(RenderTargetJob.Water);
                        if (gpuWaterNow != GpuLightingHooks.BackWaterTargetIsAlbedo) _scheduler.Enqueue(RenderTargetJob.BackWater);
                    }

                    if (_tileSliceState.Active)
                    {
                        if (tileSlices >= 2) StepSlicedTile(tileSlices);
                        else _tileSliceState.ResetJob();
                    }
                    else if (_wallSliceState.Active)
                    {
                        if (wallSlices >= 2) StepSlicedWall(wallSlices);
                        else _wallSliceState.ResetJob();
                    }
                    else if (_tile2SliceState.Active)
                    {
                        if (tile2Slices >= 2) StepSlicedTile2(tile2Slices);
                        else _tile2SliceState.ResetJob();
                    }
                    else
                    {
                        RenderTargetJob job = _scheduler.DequeueNext();
                        if (job != RenderTargetJob.None)
                            ExecuteScheduledJob(job, tileSlices, wallSlices, tile2Slices);
                    }

                    RunOffscreenSafetyChecks();
                    return false;
                }

                if (_tileSliceState.Active && tileSlices >= 2)
                {
                    StepSlicedTile(tileSlices);
                    return false;
                }
                if (_wallSliceState.Active && wallSlices >= 2)
                {
                    StepSlicedWall(wallSlices);
                    return false;
                }
                if (_tile2SliceState.Active && tile2Slices >= 2)
                {
                    StepSlicedTile2(tile2Slices);
                    return false;
                }
                if (_scheduler.PendingCount > 0)
                {
                    RenderTargetJob job = _scheduler.DequeueNext();
                    if (job != RenderTargetJob.None)
                        ExecuteScheduledJob(job, tileSlices, wallSlices, tile2Slices);
                    return false;
                }

                return false;
            }
            catch (Exception ex)
            {
                var recovery = GraphicsDeviceHooks.Recovery;
                if (_loggedFailures < 10)
                {
                    _loggedFailures++;
                    GraphicsDeviceHooks.InspectBindings(_lastPass?.Method.Name ?? "world entry");
                    StubLogger.Error($"RtStagger: interrupted world redraw (Reduce stutter while moving / EnableRtStagger, pass={_lastPass?.Method.Name ?? "entry"}, " +
                        $"RtSliceCount={_settings.RtSliceCount}, tileSlice={_tileSliceState.SliceIndex}, wallSlice={_wallSliceState.SliceIndex}, nonSolidSlice={_tile2SliceState.SliceIndex}); " +
                        TerrariaHooks.FailureContext(), ex);
                }
                Reset();
                GraphicsDeviceHooks.Abort();
                if (!recovery.Stale) recovery.Failed();
                if (recovery.Disabled) _settings.HookStatus = "Active (degraded: world redraws disabled)";
                return false;
            }
        }

        private static void DropBuffers(SlicedLayerState state, object layer)
        {
            if (_getWslTarget != null) state.DisposeBuffers(layer == null ? null : _getWslTarget(layer));
        }

        private static void CheckPass()
        {
            if (GraphicsDeviceHooks.Recovery.Stale || GraphicsDeviceHooks.BatchOpen)
                throw new InvalidOperationException("World redraw interrupted by device change or unfinished batch.");
        }

        private static void RebuildWithOptionalAlbedo(object layer, Action draw, bool isAlbedo)
        {
            if (isAlbedo)
            {
                GpuLightingHooks.BeginAlbedoRender();
                try { Rebuild(layer, draw); }
                finally { GpuLightingHooks.EndAlbedoRender(); }
            }
            else
            {
                Rebuild(layer, draw);
            }
        }

        private static void Rebuild(object layer, Action draw)
        {
            if (layer == null || (_slicingSupported && !_checkTargetHealth(_getWslTarget(layer), out _, out _)))
                throw new InvalidOperationException("Unavailable target for " + draw.Method.Name);
            UpdateLayer(layer, draw);
        }

        private static void UpdateLayer(object layer, Action draw)
        {
            _lastPass = draw;
            _layerDraw.Run(_updateContent, layer, draw);
            // Terraria can catch errors internally. Do not enter the next pass with
            // a leaked batch even when UpdateContent returned normally.
            CheckPass();
        }

        private static void ExecuteScheduledJob(RenderTargetJob job, int tileSlices, int wallSlices, int tile2Slices)
        {
            switch (job)
            {
                case RenderTargetJob.Water:
                {
                    ExecuteWaterJob(isBackWater: false);
                    break;
                }
                case RenderTargetJob.BackWater:
                {
                    ExecuteWaterJob(isBackWater: true);
                    break;
                }
                case RenderTargetJob.Background:
                {
                    object bgs = _getBackgroundTargetSwap();
                    if (bgs != null) UpdateLayer(bgs, _renderBackgroundAction);
                    _setBgSwapPending(true);
                    break;
                }
                case RenderTargetJob.Wall:
                {
                    ExecuteWallJob(wallSlices);
                    break;
                }
                case RenderTargetJob.Tile:
                {
                    ExecuteTileJob(tileSlices);
                    break;
                }
                case RenderTargetJob.Tile2:
                {
                    ExecuteTile2Job(tile2Slices);
                    break;
                }
            }
        }

        private static void ExecuteWaterJob(bool isBackWater)
        {
            object wsl = isBackWater ? _getBackWaterTarget() : _getWaterTarget();
            if (wsl == null) return;

            if (_hasVisibleLiquid != null)
            {
                object curRt = _getWslTarget != null ? _getWslTarget(wsl) : null;
                if (isBackWater)
                {
                    if (!ReferenceEquals(curRt, _lastBackWaterRt)) { _lastBackWaterRt = curRt; _backWaterCleanEmpty = false; }
                }
                else
                {
                    if (!ReferenceEquals(curRt, _lastWaterRt)) { _lastWaterRt = curRt; _waterCleanEmpty = false; }
                }

                if (!_hasVisibleLiquid(4))
                {
                    if (isBackWater)
                    {
                        if (!_backWaterCleanEmpty)
                        {
                            UpdateLayer(wsl, NoOpRenderAction);
                            _backWaterCleanEmpty = true;
                        }
                        _lastBackWaterAnimFrame = -1;
                        _backWaterScrollCycles = 0;
                        BackWaterSkipped++;
                    }
                    else
                    {
                        if (!_waterCleanEmpty)
                        {
                            UpdateLayer(wsl, NoOpRenderAction);
                            _waterCleanEmpty = true;
                        }
                        _lastWaterAnimFrame = -1;
                        _waterScrollCycles = 0;
                        WaterSkipped++;
                    }
                    return;
                }
            }

            bool useGpuLight = GpuLightingHooks.Installed && GpuLightingHooks.IsActiveNow && GpuLightingHooks.IsWaterGpuLightingReady;
            if (useGpuLight && TryRunIncrementalWaterScroll(isBackWater, wsl))
            {
                if (isBackWater)
                {
                    _backWaterCleanEmpty = false;
                    BackWaterDrawn++;
                    BackWaterScrollUpdates++;
                }
                else
                {
                    _waterCleanEmpty = false;
                    WaterDrawn++;
                    WaterScrollUpdates++;
                }
                return;
            }

            if (isBackWater)
            {
                _backWaterCleanEmpty = false;
                _backWaterScrollCycles = 0;
                BackWaterDrawn++;
                if (useGpuLight)
                {
                    GpuLightingHooks.BeginAlbedoRender();
                    try { UpdateLayer(wsl, _renderBackWaterAction); }
                    finally { GpuLightingHooks.EndAlbedoRender(); }
                    GpuLightingHooks.NotifyWaterTargetUpdated(true, true);
                    _lastBackWaterAnimFrame = WaterOptimizationHooks.CurrentAnimationFrame;
                }
                else
                {
                    UpdateLayer(wsl, _renderBackWaterAction);
                    GpuLightingHooks.NotifyWaterTargetUpdated(true, false);
                    _lastBackWaterAnimFrame = -1;
                }
            }
            else
            {
                _waterCleanEmpty = false;
                _waterScrollCycles = 0;
                WaterDrawn++;
                if (useGpuLight)
                {
                    GpuLightingHooks.BeginAlbedoRender();
                    try { UpdateLayer(wsl, _renderWaterAction); }
                    finally { GpuLightingHooks.EndAlbedoRender(); }
                    GpuLightingHooks.NotifyWaterTargetUpdated(false, true);
                    _lastWaterAnimFrame = WaterOptimizationHooks.CurrentAnimationFrame;
                }
                else
                {
                    UpdateLayer(wsl, _renderWaterAction);
                    GpuLightingHooks.NotifyWaterTargetUpdated(false, false);
                    _lastWaterAnimFrame = -1;
                }
            }
        }

        private static bool TryRunIncrementalWaterScroll(bool isBackWater, object wsl)
        {
            if (!_slicingSupported || _waterReadWslBounds == null || _waterReadCamOrigin == null || _waterExecuteScrollBlit == null)
                return false;

            bool isAlbedo = isBackWater ? GpuLightingHooks.BackWaterTargetIsAlbedo : GpuLightingHooks.WaterTargetIsAlbedo;
            if (!isAlbedo || !WaterOptimizationHooks.Installed
                || WaterOptimizationHooks.WaveQuality != 0
                || WaterOptimizationHooks.HasActiveLiquidFlow)
            {
                return false;
            }

            // Safety check: only reuse cached interior when LiquidRenderer._animationFrame is unchanged,
            // otherwise the scroll blit would mix two different water animation frames (visible seam).
            int curAnim = WaterOptimizationHooks.CurrentAnimationFrame;
            int lastAnim = isBackWater ? _lastBackWaterAnimFrame : _lastWaterAnimFrame;
            if (curAnim < 0 || curAnim != lastAnim)
                return false;

            int cycles = isBackWater ? _backWaterScrollCycles : _waterScrollCycles;
            if (cycles >= WaterPeriodicRefreshCycles)
                return false;

            if (!_waterReadWslBounds(wsl, out int tw, out int th, out float oldPosX, out float oldPosY))
                return false;

            object curRt = _getWslTarget(wsl);
            if (curRt == null)
                return false;

            _waterReadCamOrigin(curRt, out float newScreenX, out float newScreenY,
                out float newTargetX, out float newTargetY, out int newScreenW, out int newScreenH);

            int fullFirstX = (int)Math.Floor(newTargetX / 16.0) - 1;
            int fullLastXExcl = (int)Math.Ceiling((newTargetX + tw) / 16.0) + 2;
            int fullFirstY = (int)Math.Floor(newTargetY / 16.0) - 1;
            int fullLastYExcl = (int)Math.Ceiling((newTargetY + th) / 16.0) + 2;

            // Use seamOverlapTiles: 0 so translucent water is never alpha-blended twice over the blitted interior;
            // LiquidRenderer.InternalPrepareDraw automatically reads a 2-tile neighbor halo outside drawArea.
            ScrollCopyPlan plan = GpuLightingMath.ComputeScrollCopyPlan(
                oldPosX, oldPosY, newTargetX, newTargetY,
                tw, th,
                fullFirstX, fullLastXExcl, fullFirstY, fullLastYExcl,
                WaterScrollMarginTiles,
                seamOverlapTiles: 0);

            if (!plan.Valid)
                return false;

            SlicedLayerState state = isBackWater ? _backWaterSliceState : _waterSliceState;
            if (!EnsureSliceBuffers(state, wsl))
                return false;

            object srcRt = _getWslTarget(wsl);
            object dstRt = ReferenceEquals(srcRt, state.BufferA) ? state.BufferB : state.BufferA;
            if (srcRt == null || dstRt == null)
                return false;

            Action renderAction = isBackWater ? _renderBackWaterAction : _renderWaterAction;
            _pendingWaterPlan = plan;
            _pendingWaterRenderAction = renderAction;

            GpuLightingHooks.BeginAlbedoRender();
            try
            {
                _lastPass = renderAction;
                _waterExecuteScrollBlit(
                    srcRt, dstRt,
                    plan.SrcX, plan.SrcY, plan.DstX, plan.DstY, plan.CopyW, plan.CopyH,
                    newScreenX, newScreenY, newScreenW, newScreenH,
                    plan.HasStrip1 ? _runWaterStrip1Delegate : null,
                    plan.HasStrip2 ? _runWaterStrip2Delegate : null);
            }
            finally
            {
                GpuLightingHooks.EndAlbedoRender();
                WaterOptimizationHooks.ClearScrollStrip();
                _pendingWaterRenderAction = null;
            }

            CheckPass();
            _commitWslTarget(wsl, dstRt, newTargetX, newTargetY);
            DisposeIfOriginal(srcRt, state);
            GpuLightingHooks.NotifyWaterTargetUpdated(isBackWater, true);

            if (isBackWater) _backWaterScrollCycles = cycles + 1;
            else _waterScrollCycles = cycles + 1;
            return true;
        }

        private static void RunPendingWaterStrip1()
        {
            RunWaterStrip(_pendingWaterPlan.Strip1X0, _pendingWaterPlan.Strip1X1,
                _pendingWaterPlan.Strip1Y0, _pendingWaterPlan.Strip1Y1);
        }

        private static void RunPendingWaterStrip2()
        {
            RunWaterStrip(_pendingWaterPlan.Strip2X0, _pendingWaterPlan.Strip2X1,
                _pendingWaterPlan.Strip2Y0, _pendingWaterPlan.Strip2Y1);
        }

        private static void RunWaterStrip(int x0, int x1, int y0, int y1)
        {
            if (x1 <= x0 || y1 <= y0) return;
            if (!WaterOptimizationHooks.HasLiquidInRect(x0 - 1, y0 - 1, (x1 - x0) + 2, (y1 - y0) + 2))
                return;

            WaterOptimizationHooks.SetScrollStrip(x0, x1, y0, y1);
            try { _pendingWaterRenderAction(); }
            finally { WaterOptimizationHooks.ClearScrollStrip(); }
        }

        private static void ExecuteTile2Job(int tile2Slices)
        {
            object t2 = _getTile2Target();
            if (t2 == null) return;

            bool gpuAlbedo = GpuLightingHooks.Installed && GpuLightingHooks.IsActiveNow && GpuLightingHooks.IsTile2GpuLightingReady;

            if (tile2Slices >= 2)
            {
                StepSlicedTile2(tile2Slices, gpuAlbedo);
                return;
            }

            _executingScheduledTile = true;
            if (gpuAlbedo) GpuLightingHooks.BeginAlbedoRender();
            try { UpdateLayer(t2, _renderTiles2Action); }
            finally
            {
                if (gpuAlbedo) GpuLightingHooks.EndAlbedoRender();
                _executingScheduledTile = false;
            }
            GpuLightingHooks.NotifyTile2TargetUpdated(gpuAlbedo);
        }

        private static void ExecuteTileJob(int tileSlices)
        {
            object t = _getTileTarget();
            if (t == null) return;

            bool gpuAlbedo = GpuLightingHooks.IsActiveNow;
            if (gpuAlbedo)
            {
                var action = GpuLightingHooks.ClassifyLayerUpdate(
                    false, t, out ScrollCopyPlan plan,
                    out float sx, out float sy, out float tx, out float ty, out int sw, out int sh);

                if (action == GpuLightingHooks.AlbedoUpdateAction.None) return;

                if (action == GpuLightingHooks.AlbedoUpdateAction.Incremental
                    && TryRunIncrementalScroll(_tileSliceState, t, false, ref plan, sx, sy, tx, ty, sw, sh, _renderTilesAction))
                {
                    return;
                }

                GpuLightingHooks.FullAlbedoTileRebuilds++;
                if (tileSlices >= 2) { StepSlicedTile(tileSlices, true); return; }

                _executingScheduledTile = true;
                GpuLightingHooks.BeginAlbedoRender();
                try { UpdateLayer(t, _renderTilesAction); }
                finally { GpuLightingHooks.EndAlbedoRender(); _executingScheduledTile = false; }
                GpuLightingHooks.NotifyTileTargetUpdated(true);
                return;
            }

            if (tileSlices >= 2) { StepSlicedTile(tileSlices, false); return; }

            _executingScheduledTile = true;
            try { UpdateLayer(t, _renderTilesAction); }
            finally { _executingScheduledTile = false; }
            GpuLightingHooks.NotifyTileTargetUpdated(false);
        }

        private static void ExecuteWallJob(int wallSlices)
        {
            object w = _getWallTarget();
            if (w == null) return;

            bool gpuAlbedo = GpuLightingHooks.IsActiveNow;
            if (gpuAlbedo)
            {
                var action = GpuLightingHooks.ClassifyLayerUpdate(
                    true, w, out ScrollCopyPlan plan,
                    out float sx, out float sy, out float tx, out float ty, out int sw, out int sh);

                if (action == GpuLightingHooks.AlbedoUpdateAction.None) return;

                if (action == GpuLightingHooks.AlbedoUpdateAction.Incremental
                    && TryRunIncrementalScroll(_wallSliceState, w, true, ref plan, sx, sy, tx, ty, sw, sh, _renderWallsAction ?? _renderWallsAndBlacksAction))
                {
                    return;
                }

                GpuLightingHooks.FullAlbedoWallRebuilds++;
                if (wallSlices >= 2) { StepSlicedWall(wallSlices, true); return; }

                GpuLightingHooks.BeginAlbedoRender();
                try { UpdateLayer(w, _renderWallsAction ?? _renderWallsAndBlacksAction); }
                finally { GpuLightingHooks.EndAlbedoRender(); }
                GpuLightingHooks.NotifyWallTargetUpdated(true);
                return;
            }

            if (wallSlices >= 2) { StepSlicedWall(wallSlices, false); return; }

            UpdateLayer(w, _renderWallsAndBlacksAction);
            GpuLightingHooks.NotifyWallTargetUpdated(false);
        }

        private static bool TryRunIncrementalScroll(
            SlicedLayerState state,
            object wsl,
            bool isWall,
            ref ScrollCopyPlan plan,
            float newScreenX,
            float newScreenY,
            float newTargetX,
            float newTargetY,
            int newScreenW,
            int newScreenH,
            Action renderAction)
        {
            if (!_slicingSupported || !EnsureSliceBuffers(state, wsl))
                return false;

            object srcRt = _getWslTarget(wsl);
            object dstRt = ReferenceEquals(srcRt, state.BufferA) ? state.BufferB : state.BufferA;
            if (srcRt == null || dstRt == null) return false;

            if (!isWall) _executingScheduledTile = true;
            try
            {
                _lastPass = renderAction;
                GpuLightingHooks.ExecuteIncrementalScroll(
                    isWall, srcRt, dstRt, ref plan,
                    newScreenX, newScreenY, newScreenW, newScreenH,
                    renderAction);
            }
            finally
            {
                if (!isWall) _executingScheduledTile = false;
            }

            CheckPass();
            _commitWslTarget(wsl, dstRt, newTargetX, newTargetY);
            DisposeIfOriginal(srcRt, state);
            if (isWall) GpuLightingHooks.NotifyWallTargetUpdated(true, resetPeriodicCounter: false);
            else GpuLightingHooks.NotifyTileTargetUpdated(true, resetPeriodicCounter: false);
            return true;
        }

        private static void StepSlicedTile(int sliceCount, bool isAlbedo = false)
        {
            object wsl = _getTileTarget();
            if (wsl == null) { _tileSliceState.ResetJob(); return; }

            if (!EnsureSliceBuffers(_tileSliceState, wsl))
            {
                _slicedAborts++;
                _executingScheduledTile = true;
                try { UpdateLayer(wsl, _renderTilesAction); }
                finally { _executingScheduledTile = false; }
                return;
            }

            bool isFirst = !_tileSliceState.Active;
            if (isFirst)
            {
                object currentTarget = _getWslTarget(wsl);
                _tileSliceState.StagingTarget = ReferenceEquals(currentTarget, _tileSliceState.BufferA)
                    ? _tileSliceState.BufferB : _tileSliceState.BufferA;
                _tileSliceState.Active = true;
                _tileSliceState.IsAlbedoJob = isAlbedo;
                _tileSliceState.SliceIndex = 0;
                _tileSliceState.SliceCount = sliceCount;
            }
            else if (!_checkTargetHealth(_tileSliceState.StagingTarget, out _, out _))
            {
                _tileSliceState.ResetJob();
                _slicedAborts++;
                _executingScheduledTile = true;
                try { UpdateLayer(wsl, _renderTilesAction); }
                finally { _executingScheduledTile = false; }
                return;
            }

            int idx = _tileSliceState.SliceIndex;
            int total = _tileSliceState.SliceCount;

            bool useAlbedo = _tileSliceState.IsAlbedoJob;
            _executingScheduledTile = true;
            _activeSliceKind = ActiveSliceKind.SolidTile;
            _activeSliceIndex = idx;
            _activeSliceCount = total;
            if (useAlbedo) GpuLightingHooks.BeginAlbedoRender();
            try
            {
                _lastPass = _renderTilesAction;
                _executeSlicedTarget(
                    _tileSliceState.StagingTarget,
                    clearTarget: isFirst,
                    captureAnchor: isFirst,
                    ref _tileSliceState.AnchorScreenX,
                    ref _tileSliceState.AnchorScreenY,
                    ref _tileSliceState.AnchorTargetX,
                    ref _tileSliceState.AnchorTargetY,
                    _renderTilesAction);
                CheckPass();
            }
            finally
            {
                if (useAlbedo) GpuLightingHooks.EndAlbedoRender();
                _activeSliceKind = ActiveSliceKind.None;
                _executingScheduledTile = false;
            }

            _tileSliceState.SliceIndex = idx + 1;
            if (_tileSliceState.SliceIndex >= total)
            {
                object prev = _getWslTarget(wsl);
                _commitWslTarget(wsl, _tileSliceState.StagingTarget, _tileSliceState.AnchorTargetX, _tileSliceState.AnchorTargetY);
                DisposeIfOriginal(prev, _tileSliceState);
                GpuLightingHooks.NotifyTileTargetUpdated(useAlbedo);
                _tileSliceState.ResetJob();
                _slicedTileCommits++;
            }
        }

        private static void StepSlicedWall(int sliceCount, bool isAlbedo = false)
        {
            object wsl = _getWallTarget();
            if (wsl == null) { _wallSliceState.ResetJob(); return; }

            if (!EnsureSliceBuffers(_wallSliceState, wsl))
            {
                _slicedAborts++;
                UpdateLayer(wsl, _renderWallsAndBlacksAction);
                return;
            }

            bool isFirst = !_wallSliceState.Active;
            if (isFirst)
            {
                object currentTarget = _getWslTarget(wsl);
                _wallSliceState.StagingTarget = ReferenceEquals(currentTarget, _wallSliceState.BufferA)
                    ? _wallSliceState.BufferB : _wallSliceState.BufferA;
                _wallSliceState.Active = true;
                _wallSliceState.IsAlbedoJob = isAlbedo;
                _wallSliceState.SliceIndex = 0;
                _wallSliceState.SliceCount = sliceCount;
            }
            else if (!_checkTargetHealth(_wallSliceState.StagingTarget, out _, out _))
            {
                _wallSliceState.ResetJob();
                _slicedAborts++;
                UpdateLayer(wsl, _renderWallsAndBlacksAction);
                return;
            }

            int idx = _wallSliceState.SliceIndex;
            int total = _wallSliceState.SliceCount;
            bool useAlbedo = _wallSliceState.IsAlbedoJob;
            Action action = (isFirst && !useAlbedo) ? _renderWallsAndBlacksAction : (_renderWallsAction ?? _renderWallsAndBlacksAction);

            _activeSliceKind = ActiveSliceKind.Wall;
            _activeSliceIndex = idx;
            _activeSliceCount = total;
            if (useAlbedo) GpuLightingHooks.BeginAlbedoRender();
            try
            {
                _lastPass = action;
                _executeSlicedTarget(
                    _wallSliceState.StagingTarget,
                    clearTarget: isFirst,
                    captureAnchor: isFirst,
                    ref _wallSliceState.AnchorScreenX,
                    ref _wallSliceState.AnchorScreenY,
                    ref _wallSliceState.AnchorTargetX,
                    ref _wallSliceState.AnchorTargetY,
                    action);
                CheckPass();
            }
            finally
            {
                if (useAlbedo) GpuLightingHooks.EndAlbedoRender();
                _activeSliceKind = ActiveSliceKind.None;
            }

            _wallSliceState.SliceIndex = idx + 1;
            if (_wallSliceState.SliceIndex >= total)
            {
                object prev = _getWslTarget(wsl);
                _commitWslTarget(wsl, _wallSliceState.StagingTarget, _wallSliceState.AnchorTargetX, _wallSliceState.AnchorTargetY);
                DisposeIfOriginal(prev, _wallSliceState);
                GpuLightingHooks.NotifyWallTargetUpdated(useAlbedo);
                _wallSliceState.ResetJob();
                _slicedWallCommits++;
            }
        }

        private static void StepSlicedTile2(int sliceCount, bool isAlbedo = false)
        {
            object wsl = _getTile2Target();
            if (wsl == null) { _tile2SliceState.ResetJob(); return; }

            if (!EnsureSliceBuffers(_tile2SliceState, wsl))
            {
                _slicedAborts++;
                _executingScheduledTile = true;
                try { UpdateLayer(wsl, _renderTiles2Action); }
                finally { _executingScheduledTile = false; }
                GpuLightingHooks.NotifyTile2TargetUpdated(false);
                return;
            }

            bool isFirst = !_tile2SliceState.Active;
            if (isFirst)
            {
                object currentTarget = _getWslTarget(wsl);
                _tile2SliceState.StagingTarget = ReferenceEquals(currentTarget, _tile2SliceState.BufferA)
                    ? _tile2SliceState.BufferB : _tile2SliceState.BufferA;
                _tile2SliceState.Active = true;
                _tile2SliceState.IsAlbedoJob = isAlbedo;
                _tile2SliceState.SliceIndex = 0;
                _tile2SliceState.SliceCount = sliceCount;
            }
            else if (!_checkTargetHealth(_tile2SliceState.StagingTarget, out _, out _))
            {
                _tile2SliceState.ResetJob();
                _slicedAborts++;
                _executingScheduledTile = true;
                try { UpdateLayer(wsl, _renderTiles2Action); }
                finally { _executingScheduledTile = false; }
                GpuLightingHooks.NotifyTile2TargetUpdated(false);
                return;
            }

            int idx = _tile2SliceState.SliceIndex;
            int total = _tile2SliceState.SliceCount;

            object tr = _getTilesRenderer != null ? _getTilesRenderer() : null;
            bool swappedSpecial = tr != null && _tile2SpecialCache != null && _tile2SpecialCache.BeginSlice(tr);
            bool commitSpecial = false;

            bool useAlbedo = _tile2SliceState.IsAlbedoJob;
            _executingScheduledTile = true;
            _activeSliceKind = ActiveSliceKind.NonSolidTile;
            _activeSliceIndex = idx;
            _activeSliceCount = total;
            if (useAlbedo) GpuLightingHooks.BeginAlbedoRender();
            try
            {
                _lastPass = _renderTiles2Action;
                _executeSlicedTarget(
                    _tile2SliceState.StagingTarget,
                    clearTarget: isFirst,
                    captureAnchor: isFirst,
                    ref _tile2SliceState.AnchorScreenX,
                    ref _tile2SliceState.AnchorScreenY,
                    ref _tile2SliceState.AnchorTargetX,
                    ref _tile2SliceState.AnchorTargetY,
                    _renderTiles2Action);
                CheckPass();

                _tile2SliceState.SliceIndex = idx + 1;
                if (_tile2SliceState.SliceIndex >= total)
                {
                    object prev = _getWslTarget(wsl);
                    _commitWslTarget(wsl, _tile2SliceState.StagingTarget, _tile2SliceState.AnchorTargetX, _tile2SliceState.AnchorTargetY);
                    DisposeIfOriginal(prev, _tile2SliceState);
                    GpuLightingHooks.NotifyTile2TargetUpdated(useAlbedo);
                    _tile2SliceState.ResetJob();
                    _slicedTile2Commits++;
                    commitSpecial = true;
                }
            }
            finally
            {
                if (useAlbedo) GpuLightingHooks.EndAlbedoRender();
                if (swappedSpecial) _tile2SpecialCache.EndSlice(tr, commitSpecial);
                _activeSliceKind = ActiveSliceKind.None;
                _executingScheduledTile = false;
            }
        }

        private static bool EnsureSliceBuffers(SlicedLayerState state, object wsl)
        {
            object current = _getWslTarget(wsl);
            if (current == null || !_checkTargetHealth(current, out int curW, out int curH) || curW <= 0 || curH <= 0)
                return false;

            bool hasBoth = state.BufferA != null && state.BufferB != null;
            bool sizeMatches = state.Width == curW && state.Height == curH;
            bool isOursOrInitial = ReferenceEquals(current, state.BufferA) || ReferenceEquals(current, state.BufferB) || ReferenceEquals(current, state.OriginalTarget) || !hasBoth;

            if (hasBoth && sizeMatches && isOursOrInitial
                && _checkTargetHealth(state.BufferA, out _, out _)
                && _checkTargetHealth(state.BufferB, out _, out _))
            {
                return true;
            }

            state.DisposeBuffers(keepTarget: current);
            try
            {
                state.BufferA = _clonePreserveTarget(current);
                state.BufferB = _clonePreserveTarget(current);
                state.OriginalTarget = current;
                state.Width = curW;
                state.Height = curH;
                return state.BufferA != null && state.BufferB != null;
            }
            catch (Exception ex)
            {
                StubLogger.Warn("RtSlice: failed to allocate PreserveContents buffers: " + ex.Message);
                state.DisposeBuffers(keepTarget: current);
                return false;
            }
        }

        private static void DisposeIfOriginal(object prev, SlicedLayerState state)
        {
            if (prev == null || ReferenceEquals(prev, state.BufferA) || ReferenceEquals(prev, state.BufferB))
                return;
            if (ReferenceEquals(prev, state.OriginalTarget)) state.OriginalTarget = null;
            try { if (prev is IDisposable d) d.Dispose(); } catch { }
        }

        private static void RunOffscreenSafetyChecks()
        {
            object water = _getWaterTarget();
            if (water != null && _isPartiallyOffscreen(water))
            {
                ExecuteWaterJob(isBackWater: false);
                _scheduler.NotifyCompleted(RenderTargetJob.Water);
                _scheduler.NotifyOffscreenWaterCompleted(isBackWater: false);
            }

            object backWater = _getBackWaterTarget();
            if (backWater != null && _isPartiallyOffscreen(backWater))
            {
                ExecuteWaterJob(isBackWater: true);
                _scheduler.NotifyCompleted(RenderTargetJob.BackWater);
                _scheduler.NotifyOffscreenWaterCompleted(isBackWater: true);
            }

            object bg = _getBackgroundTarget();
            if (bg != null && _isPartiallyOffscreen(bg))
            {
                // Match Main.RenderToTargets: consume a prepared background first, then
                // re-check the new front layer before starting another drawing batch.
                _applyPendingBgSwapAction();
                bg = _getBackgroundTarget();
                if (bg != null && _isPartiallyOffscreen(bg)) UpdateLayer(bg, _renderBackgroundAction);
                _scheduler.NotifyCompleted(RenderTargetJob.Background);
            }

            object wall = _getWallTarget();
            if (wall != null && _isPartiallyOffscreen(wall))
            {
                if (_wallSliceState.Active) { _wallSliceState.ResetJob(); _slicedAborts++; }
                bool done = false;
                if (GpuLightingHooks.IsActiveNow)
                {
                    var act = GpuLightingHooks.ClassifyLayerUpdate(true, wall, out ScrollCopyPlan plan,
                        out float sx, out float sy, out float tx, out float ty, out int sw, out int sh);
                    if (act == GpuLightingHooks.AlbedoUpdateAction.Incremental)
                    {
                        done = TryRunIncrementalScroll(_wallSliceState, wall, true, ref plan, sx, sy, tx, ty, sw, sh, _renderWallsAction ?? _renderWallsAndBlacksAction);
                    }
                    if (!done)
                    {
                        GpuLightingHooks.FullAlbedoWallRebuilds++;
                        GpuLightingHooks.BeginAlbedoRender();
                        try { UpdateLayer(wall, _renderWallsAction ?? _renderWallsAndBlacksAction); }
                        finally { GpuLightingHooks.EndAlbedoRender(); }
                        GpuLightingHooks.NotifyWallTargetUpdated(true);
                        done = true;
                    }
                }
                if (!done)
                {
                    UpdateLayer(wall, _renderWallsAndBlacksAction);
                    GpuLightingHooks.NotifyWallTargetUpdated(false);
                }
                _scheduler.NotifyCompleted(RenderTargetJob.Wall);
            }

            object tile = _getTileTarget();
            if (tile != null && _isPartiallyOffscreen(tile))
            {
                if (_tileSliceState.Active) { _tileSliceState.ResetJob(); _slicedAborts++; }
                bool done = false;
                if (GpuLightingHooks.IsActiveNow)
                {
                    var act = GpuLightingHooks.ClassifyLayerUpdate(false, tile, out ScrollCopyPlan plan,
                        out float sx, out float sy, out float tx, out float ty, out int sw, out int sh);
                    if (act == GpuLightingHooks.AlbedoUpdateAction.Incremental)
                    {
                        done = TryRunIncrementalScroll(_tileSliceState, tile, false, ref plan, sx, sy, tx, ty, sw, sh, _renderTilesAction);
                    }
                    if (!done)
                    {
                        GpuLightingHooks.FullAlbedoTileRebuilds++;
                        GpuLightingHooks.BeginAlbedoRender();
                        try { UpdateLayer(tile, _renderTilesAction); }
                        finally { GpuLightingHooks.EndAlbedoRender(); }
                        GpuLightingHooks.NotifyTileTargetUpdated(true);
                        done = true;
                    }
                }
                if (!done)
                {
                    UpdateLayer(tile, _renderTilesAction);
                    GpuLightingHooks.NotifyTileTargetUpdated(false);
                }
                _scheduler.NotifyCompleted(RenderTargetJob.Tile);
            }

            object tile2 = _getTile2Target();
            if (tile2 != null && _isPartiallyOffscreen(tile2))
            {
                if (_tile2SliceState.Active) { _tile2SliceState.ResetJob(); _slicedAborts++; }
                bool gpuTile2 = GpuLightingHooks.Installed && GpuLightingHooks.IsActiveNow && GpuLightingHooks.IsTile2GpuLightingReady;
                if (gpuTile2)
                {
                    GpuLightingHooks.BeginAlbedoRender();
                    try { UpdateLayer(tile2, _renderTiles2Action); }
                    finally { GpuLightingHooks.EndAlbedoRender(); }
                    GpuLightingHooks.NotifyTile2TargetUpdated(true);
                }
                else
                {
                    UpdateLayer(tile2, _renderTiles2Action);
                    GpuLightingHooks.NotifyTile2TargetUpdated(false);
                }
                _scheduler.NotifyCompleted(RenderTargetJob.Tile2);
                _scheduler.NotifyOffscreenTile2Completed();
            }
        }

        private static void GetScreenDrawAreaPostfix(ref int firstTileX, ref int lastTileX, ref int firstTileY, ref int lastTileY)
        {
            if (WaterOptimizationHooks.ApplyLiquidBehindBounds(ref firstTileX, ref lastTileX, ref firstTileY, ref lastTileY))
                return;

            if (GpuLightingHooks.ApplyStripBounds(ref firstTileX, ref lastTileX, ref firstTileY, ref lastTileY))
                return;

            ActiveSliceKind kind = _activeSliceKind;
            if (kind == ActiveSliceKind.None) return;

            if (kind == ActiveSliceKind.SolidTile || kind == ActiveSliceKind.NonSolidTile)
            {
                RenderTargetScheduler.ComputeSliceRange(
                    firstTileY, lastTileY + 4, _activeSliceIndex, _activeSliceCount, out int sy0, out int sy1);
                firstTileY = sy0;
                lastTileY = sy1 - 4;
            }
            else if (kind == ActiveSliceKind.Wall)
            {
                RenderTargetScheduler.ComputeSliceRange(
                    firstTileY, lastTileY, _activeSliceIndex, _activeSliceCount, out int sy0, out int sy1);
                firstTileY = sy0;
                lastTileY = sy1;
            }
        }

        private static bool ClearCachedTileDrawsPrefix(bool solidLayer)
        {
            if (solidLayer && GpuLightingHooks.IsScrollStripActive)
                return false;
            if (_activeSliceKind == ActiveSliceKind.SolidTile && solidLayer && _activeSliceIndex > 0)
                return false;
            if (_activeSliceKind == ActiveSliceKind.NonSolidTile && !solidLayer && _activeSliceIndex > 0)
                return false;
            return true;
        }

        private static void BindMainActions(object mainInstance)
        {
            _boundMain = mainInstance;
            _renderWaterAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderWaterMethod);
            _renderBackWaterAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderBackWaterMethod);
            _renderBackgroundAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderBackgroundMethod);
            _renderWallsAndBlacksAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderWallsAndBlacksMethod);
            if (_renderWallsMethod != null)
                _renderWallsAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderWallsMethod);
            _renderTilesAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderTilesMethod);
            _renderTiles2Action = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _renderTiles2Method);
            _applyPendingBgSwapAction = (Action)Delegate.CreateDelegate(typeof(Action), mainInstance, _applyPendingBgSwapMethod);
        }
    }
}
