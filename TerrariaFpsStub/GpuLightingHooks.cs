using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// GPU-side LightMap compositing + 1-quad unlit albedo rendering + incremental scroll-strip caching.
    /// When enabled in Color lighting mode, solid tiles and walls render unlit albedo (1 quad/tile,
    /// bypassing CPU 9-slice and 9-neighbor corner lighting) and composite with a 15 Hz uploaded
    /// LightMap Texture2D in a D3D9 ps_2_0 shader. Because albedo is lighting-independent, stationary
    /// frames skip tile/wall rebuilds completely and scrolling frames GPU-blit the unchanged interior
    /// while rendering only the newly uncovered edge strip(s).
    /// </summary>
    internal static class GpuLightingHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private const int ScrollMarginTiles = 2;
        private const int TilePeriodicRefreshCycles = 45;
        private const int WallPeriodicRefreshCycles = 60;

        private static bool _installed;
        private static bool _shaderFailed;
        private static RuntimeSettings _settings;

        private static Type _effectType;
        private static Type _colorType;
        private static MethodInfo _colorWhiteGetter;
        private static MethodInfo _lightingGetColor;
        private static MethodInfo _lightingNotRetro;

        // Read by JIT-inlined IL transpilers in TileDrawing & WallDrawing
        private static bool _renderingAlbedo;
        public static bool IsRenderingAlbedo => _renderingAlbedo;

        // Tracks whether the currently committed tileTarget / wallTarget holds unlit albedo
        private static bool _tileTargetIsAlbedo;
        private static bool _wallTargetIsAlbedo;

        // Dirty flags + cached world-tile bounds of tileTarget / wallTarget for spatial dirty filtering
        private static volatile bool _lightMapDirty = true;
        private static volatile bool _tilesDirty = true;
        private static volatile bool _wallsDirty = true;
        private static bool _hasTileBounds;
        private static int _tileMinX, _tileMaxX, _tileMinY, _tileMaxY;
        private static bool _hasWallBounds;
        private static int _wallMinX, _wallMaxX, _wallMinY, _wallMaxY;
        private static bool _hasUploadedLightMap;
        private static int _tileCleanCycles;
        private static int _wallCleanCycles;

        // Active scroll strip override read by RenderTargetPacerHooks.GetScreenDrawAreaPostfix
        private static bool _scrollStripActive;
        private static bool _scrollStripIsWall;
        private static int _stripX0, _stripX1, _stripY0, _stripY1;
        public static bool IsScrollStripActive => _scrollStripActive;

        // GPU resources (created lazily on the game/graphics thread)
        private static object _lightEffect;
        private static object _lightTexParam;
        private static object _lightVecParam;
        private static object _lightTexture;
        private static uint[] _lightPixels;
        private static int _areaX, _areaY, _lightW, _lightH;

        // Compiled delegates
        private static GpuLightingDelegates.ReadAndPackLightMapDelegate _readAndPack;
        private static GpuLightingDelegates.CreateEffectDelegate _createEffect;
        private static GpuLightingDelegates.CreateTextureDelegate _createTexture;
        private static GpuLightingDelegates.UploadTextureDelegate _uploadTexture;
        private static GpuLightingDelegates.TextureHealthDelegate _checkTexHealth;
        private static GpuLightingDelegates.BindLightParamsDelegate _bindParams;
        private static GpuLightingDelegates.ReadWslBoundsDelegate _readWslBounds;
        private static GpuLightingDelegates.ReadCameraTargetOriginDelegate _readCamOrigin;
        private static GpuLightingDelegates.DrawWallTargetWithEffectDelegate _drawWallWithEffect;
        private static GpuLightingDelegates.ExecuteScrollBlitDelegate _executeScrollBlit;
        private static GpuLightingDelegates.IsSolidLayerTileDelegate _isSolidLayerTile;
        private static GpuLightingDelegates.PruneTileEntityCachesDelegate _pruneTileEntityCaches;
        private static GpuLightingDelegates.ApplySpecialVisionOverlayDelegate _applySpecialVision;

        // Fast runtime condition readers
        private static Func<bool> _getUsingNewLighting;
        private static Func<bool> _getDrawToScreen;
        private static Func<int> _getSpecialVisionMask;
        private static int _lastVisionMask;
        private static Func<object> _getTileTarget;
        private static Func<object> _getWallTarget;

        // Diagnostics
        public static bool Installed => _installed;
        internal static string RuntimeState => _shaderFailed ? "Failed" : !IsActiveNow ? "Suspended" :
            _lightEffect == null ? "Pending shader" : "Active";
        public static bool TileTargetIsAlbedo => _tileTargetIsAlbedo;
        public static bool WallTargetIsAlbedo => _wallTargetIsAlbedo;
        public static long LightUploads;
        public static long ScrollTileUpdates;
        public static long ScrollWallUpdates;
        public static long SkippedTileRebuilds;
        public static long SkippedWallRebuilds;
        public static long FullAlbedoTileRebuilds;
        public static long FullAlbedoWallRebuilds;
        public static long FullTileDirty;
        public static long FullTilePeriodic;
        public static long FullTilePlan;
        public static long GpuTileComposites;
        public static long GpuWallComposites;

        public static bool IsActiveNow
        {
            get
            {
                if (!_installed || _shaderFailed || _settings == null || !_settings.EnableGpuLighting)
                    return false;
                if (!_getUsingNewLighting() || _getDrawToScreen())
                    return false;
                if (_applySpecialVision == null && _getSpecialVisionMask != null && _getSpecialVisionMask() != 0)
                    return false;
                return true;
            }
        }

        public static string GetDiagnosticState()
        {
            if (!_installed) return "installed=False";
            bool newL = _getUsingNewLighting != null && _getUsingNewLighting();
            bool dts = _getDrawToScreen != null && _getDrawToScreen();
            int vm = _getSpecialVisionMask != null ? _getSpecialVisionMask() : 0;
            return $"active={IsActiveNow} shaderFailed={_shaderFailed} usingNew={newL} drawToScreen={dts} visionMask={vm} visionOverlay={_applySpecialVision != null} tileAlbedo={_tileTargetIsAlbedo} wallAlbedo={_wallTargetIsAlbedo}";
        }

        public static void BeginAlbedoRender() => _renderingAlbedo = true;
        public static void EndAlbedoRender() => _renderingAlbedo = false;

        public static void NotifyTileTargetUpdated(bool isAlbedo, bool resetPeriodicCounter = true)
        {
            _tileTargetIsAlbedo = isAlbedo;
            if (isAlbedo)
            {
                _tilesDirty = false;
                if (resetPeriodicCounter) _tileCleanCycles = 0;
                CacheLayerBounds(false);
                if (!resetPeriodicCounter && _pruneTileEntityCaches != null && _hasTileBounds)
                    _pruneTileEntityCaches(_tileMinX, _tileMaxX, _tileMinY, _tileMaxY);
            }
            else
            {
                _hasTileBounds = false;
            }
        }

        public static void NotifyWallTargetUpdated(bool isAlbedo, bool resetPeriodicCounter = true)
        {
            _wallTargetIsAlbedo = isAlbedo;
            if (isAlbedo)
            {
                _wallsDirty = false;
                if (resetPeriodicCounter) _wallCleanCycles = 0;
                CacheLayerBounds(true);
            }
            else
            {
                _hasWallBounds = false;
            }
        }

        private static void CacheLayerBounds(bool isWall)
        {
            if (_readWslBounds == null) return;
            object wsl = isWall ? _getWallTarget?.Invoke() : _getTileTarget?.Invoke();
            if (wsl == null || !_readWslBounds(wsl, out int tw, out int th, out float px, out float py))
                return;
            int minX = (int)Math.Floor(px / 16.0) - 4;
            int maxX = (int)Math.Ceiling((px + tw) / 16.0) + 4;
            int minY = (int)Math.Floor(py / 16.0) - 4;
            int maxY = (int)Math.Ceiling((py + th) / 16.0) + 4;
            if (isWall)
            {
                _wallMinX = minX; _wallMaxX = maxX; _wallMinY = minY; _wallMaxY = maxY;
                _hasWallBounds = true;
            }
            else
            {
                _tileMinX = minX; _tileMaxX = maxX; _tileMinY = minY; _tileMaxY = maxY;
                _hasTileBounds = true;
            }
        }

        public static void NotifyTargetsResetToCpuLit()
        {
            _tileTargetIsAlbedo = false;
            _wallTargetIsAlbedo = false;
            _tilesDirty = true;
            _wallsDirty = true;
            _hasTileBounds = false;
            _hasWallBounds = false;
            _tileCleanCycles = 0;
            _wallCleanCycles = 0;
        }

        internal static void InvalidateGraphics()
        {
            NotifyTargetsResetToCpuLit();
            _hasUploadedLightMap = false;
            _lightMapDirty = true;
            try { (_lightEffect as IDisposable)?.Dispose(); } catch { }
            try { (_lightTexture as IDisposable)?.Dispose(); } catch { }
            _lightEffect = _lightTexture = _lightTexParam = _lightVecParam = null;
        }

        public static void ResetStats()
        {
            LightUploads = 0;
            ScrollTileUpdates = 0;
            ScrollWallUpdates = 0;
            SkippedTileRebuilds = 0;
            SkippedWallRebuilds = 0;
            FullAlbedoTileRebuilds = 0;
            FullAlbedoWallRebuilds = 0;
            FullTileDirty = 0;
            FullTilePeriodic = 0;
            FullTilePlan = 0;
            GpuTileComposites = 0;
            GpuWallComposites = 0;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm, RuntimeSettings settings)
        {
            if (_installed || harmony == null || terrariaAsm == null || settings == null) return;
            _settings = settings;

            try
            {
                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                Type tdType = terrariaAsm.GetType("Terraria.GameContent.Drawing.TileDrawing", false);
                Type wdType = terrariaAsm.GetType("Terraria.GameContent.Drawing.WallDrawing", false);
                Type lightingType = terrariaAsm.GetType("Terraria.Lighting", false);
                Type leType = terrariaAsm.GetType("Terraria.Graphics.Light.LightingEngine", false);
                Type wgType = terrariaAsm.GetType("Terraria.WorldGen", false);
                if (mainType == null || tdType == null || wdType == null || lightingType == null || leType == null)
                {
                    StubLogger.Warn("GpuLight: required Terraria types not found; disabled.");
                    return;
                }

                FieldInfo tileTargetField = mainType.GetField("tileTarget", StaticAny);
                FieldInfo wallTargetField = mainType.GetField("wallTarget", StaticAny);
                Type wslType = tileTargetField?.FieldType;
                Type rtType = wslType?.GetField("_target", InstAny)?.FieldType;
                if (tileTargetField == null || wallTargetField == null || wslType == null || rtType == null)
                {
                    StubLogger.Warn("GpuLight: WorldSceneLayerTarget fields not found; disabled.");
                    return;
                }

                _lightingGetColor = lightingType.GetMethod("GetColor", StaticAny, null, new[] { typeof(int), typeof(int) }, null);
                _lightingNotRetro = lightingType.GetProperty("NotRetro", StaticAny)?.GetGetMethod(true);
                _colorType = _lightingGetColor?.ReturnType;
                _colorWhiteGetter = _colorType?.GetProperty("White", StaticAny)?.GetGetMethod(true);
                _effectType = rtType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Effect", false);

                MethodInfo getUsingNew = lightingType.GetProperty("UsingNewLighting", StaticAny)?.GetGetMethod(true);
                FieldInfo drawToScreenField = mainType.GetField("drawToScreen", StaticAny);
                if (_lightingGetColor == null || _lightingNotRetro == null || _colorWhiteGetter == null
                    || _effectType == null || getUsingNew == null || drawToScreenField == null)
                {
                    StubLogger.Warn("GpuLight: core lighting/XNA methods not found; disabled.");
                    return;
                }

                _readAndPack = GpuLightingDelegates.BuildReadAndPackLightMap(terrariaAsm);
                _createEffect = GpuLightingDelegates.BuildCreateEffect(mainType);
                _createTexture = GpuLightingDelegates.BuildCreateLightTexture(mainType);
                _uploadTexture = GpuLightingDelegates.BuildUploadLightTexture(mainType);
                _checkTexHealth = GpuLightingDelegates.BuildTextureHealthChecker(mainType);
                _bindParams = GpuLightingDelegates.BuildBindLightParams(mainType);
                _readWslBounds = GpuLightingDelegates.BuildReadWslBounds(wslType);
                _readCamOrigin = GpuLightingDelegates.BuildReadCameraTargetOrigin(mainType, rtType);
                _drawWallWithEffect = GpuLightingDelegates.BuildDrawWallTargetWithEffect(mainType, wslType);
                _executeScrollBlit = GpuLightingDelegates.BuildExecuteScrollBlit(mainType, rtType);
                _isSolidLayerTile = GpuLightingDelegates.BuildIsSolidLayerTile(mainType, tdType);
                _pruneTileEntityCaches = GpuLightingDelegates.BuildPruneTileEntityCaches(mainType, tdType);
                _applySpecialVision = GpuLightingDelegates.BuildApplySpecialVisionOverlay(mainType, tdType);

                if (_readAndPack == null || _createEffect == null || _createTexture == null || _uploadTexture == null
                    || _checkTexHealth == null || _bindParams == null || _readWslBounds == null
                    || _readCamOrigin == null || _drawWallWithEffect == null || _executeScrollBlit == null)
                {
                    StubLogger.Warn("GpuLight: failed to build one or more compiled delegates; disabled.");
                    return;
                }

                _getUsingNewLighting = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getUsingNew);
                _getDrawToScreen = RenderTargetSliceDelegates.BuildStaticFieldGetter<bool>(drawToScreenField);
                _getTileTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(tileTargetField);
                _getWallTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(wallTargetField);
                _getSpecialVisionMask = BuildGetSpecialVisionMask(mainType);

                // Patch rendering & compositing
                PatchMethod(harmony, tdType.GetMethod("DrawBasicTile", InstAny), nameof(DrawBasicTileTranspiler));
                PatchMethod(harmony, tdType.GetMethod("DrawSingleTile", InstAny), nameof(DrawSingleTileTranspiler));
                PatchMethod(harmony, wdType.GetMethod("DrawWalls", InstAny), nameof(DrawWallsTranspiler));
                PatchMethod(harmony, mainType.GetMethod("DoDraw_Tiles_Solid", InstAny), nameof(DoDrawTilesSolidTranspiler));
                PatchMethod(harmony, mainType.GetMethod("DoDraw_WallsAndBlacks", InstAny), nameof(DoDrawWallsAndBlacksTranspiler));

                MethodInfo presentMethod = leType.GetMethod("Present", InstAny, null, Type.EmptyTypes, null);
                if (presentMethod != null)
                {
                    harmony.Patch(presentMethod, postfix: new HarmonyMethod(typeof(GpuLightingHooks), nameof(LightingPresentPostfix)));
                }

                // Patch WorldGen tile/wall mutation entry points for dirty invalidation
                if (wgType != null)
                {
                    var markTilesSq = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkTilesSqPostfix));
                    var markTilesAny = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkTilesAnyPostfix));
                    var markWalls = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkWallsDirtyPostfix));
                    TryPostfix(harmony, wgType, "SquareTileFrame", markTilesSq);
                    TryPostfix(harmony, wgType, "PlaceTile", markTilesSq);
                    TryPostfix(harmony, wgType, "KillTile", markTilesAny);
                    TryPostfix(harmony, wgType, "SquareWallFrame", markWalls);
                    TryPostfix(harmony, wgType, "PlaceWall", markWalls);
                    TryPostfix(harmony, wgType, "KillWall", markWalls);
                }

                _installed = true;
                StubLogger.Info("GpuLight: installed GPU-side LightMap compositing + 1-quad albedo + incremental scroll-strip cache.");
            }
            catch (Exception ex)
            {
                StubLogger.Error("GpuLight: failed to install hooks", ex);
            }
        }

        private static void PatchMethod(Harmony harmony, MethodInfo target, string transpilerName)
        {
            if (target == null) throw new MissingMethodException("Missing target for " + transpilerName);
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(GpuLightingHooks), transpilerName));
        }

        private static void TryPostfix(Harmony harmony, Type type, string name, HarmonyMethod postfix)
        {
            try
            {
                MethodInfo m = type.GetMethod(name, StaticAny);
                if (m != null) harmony.Patch(m, postfix: postfix);
            }
            catch { }
        }

        private static void LightingPresentPostfix() => _lightMapDirty = true;

        private static void MarkTilesSqPostfix(int i, int j)
        {
            if (_hasTileBounds && (i < _tileMinX || i > _tileMaxX || j < _tileMinY || j > _tileMaxY))
                return;
            if (_isSolidLayerTile != null && !_isSolidLayerTile(i, j))
                return;
            _tilesDirty = true;
        }

        private static void MarkTilesAnyPostfix(int i, int j)
        {
            if (!_hasTileBounds || (i >= _tileMinX && i <= _tileMaxX && j >= _tileMinY && j <= _tileMaxY))
                _tilesDirty = true;
        }

        private static void MarkWallsDirtyPostfix(int i, int j)
        {
            if (!_hasWallBounds || (i >= _wallMinX && i <= _wallMaxX && j >= _wallMinY && j <= _wallMaxY))
                _wallsDirty = true;
        }

        private static bool EnsureShaderAndLightMap()
        {
            if (_shaderFailed) return false;
            try
            {
                if (_lightEffect == null)
                {
                    _lightEffect = _createEffect(GpuLightShaderBytecode.Bytes, out _lightTexParam, out _lightVecParam);
                    if (_lightEffect == null || _lightTexParam == null || _lightVecParam == null)
                    {
                        _shaderFailed = true;
                        StubLogger.Warn("GpuLight: Effect creation returned null; disabling GPU lighting.");
                        return false;
                    }
                    StubLogger.Info("GpuLight: loaded ps_2_0 GpuLightComposite Effect cleanly.");
                }

                int visionMask = _getSpecialVisionMask != null ? _getSpecialVisionMask() : 0;
                if (visionMask != _lastVisionMask)
                {
                    _lastVisionMask = visionMask;
                    _lightMapDirty = true;
                }

                int tw = 0, th = 0;
                bool texHealthy = _lightTexture != null && _checkTexHealth(_lightTexture, out tw, out th) && tw > 0 && th > 0;
                if (_lightMapDirty || !_hasUploadedLightMap || !texHealthy)
                {
                    if (!_readAndPack(ref _lightPixels, out int ax, out int ay, out int lw, out int lh))
                        return _hasUploadedLightMap && texHealthy;

                    if (visionMask != 0 && _applySpecialVision != null)
                        _applySpecialVision(_lightPixels, ax, ay, lw, lh, visionMask);

                    if (!texHealthy || tw != lw || th != lh)
                    {
                        try { (_lightTexture as IDisposable)?.Dispose(); } catch { }
                        _lightTexture = _createTexture(lw, lh);
                        if (_lightTexture == null) return false;
                    }

                    _uploadTexture(_lightTexture, _lightPixels, lw * lh);
                    _areaX = ax;
                    _areaY = ay;
                    _lightW = lw;
                    _lightH = lh;
                    _lightMapDirty = false;
                    _hasUploadedLightMap = true;
                    LightUploads++;
                }

                return _hasUploadedLightMap && _lightTexture != null;
            }
            catch (Exception ex)
            {
                _shaderFailed = true;
                StubLogger.Error("GpuLight: runtime shader/LightMap error; disabling GPU lighting (EnableGpuLighting); " + GraphicsDeviceHooks.Context(), ex);
                return false;
            }
        }

        /// <summary>
        /// Called by Main.DoDraw_Tiles_Solid transpiler to obtain the Effect for drawing tileTarget.
        /// Returns null (exact vanilla path) whenever GPU lighting or tileTarget albedo is inactive.
        /// </summary>
        public static object PrepareTileCompositeEffect()
        {
            if (!_tileTargetIsAlbedo || !IsActiveNow) return null;
            if (!EnsureShaderAndLightMap()) return null;

            object wsl = _getTileTarget();
            if (!_readWslBounds(wsl, out int tw, out int th, out float px, out float py))
                return null;

            GpuLightingMath.ComputeLightTransform(tw, th, px, py, _areaX, _areaY, _lightW, _lightH,
                out float sx, out float sy, out float ox, out float oy);
            _bindParams(_lightTexParam, _lightVecParam, _lightTexture, sx, sy, ox, oy);
            GpuTileComposites++;
            return _lightEffect;
        }

        /// <summary>
        /// Called by Main.DoDraw_WallsAndBlacks transpiler before vanilla wallTarget draw.
        /// Returns true if wallTarget was drawn with GPU LightMap shader.
        /// </summary>
        public static bool TryDrawWallTargetGpuLit()
        {
            if (!_wallTargetIsAlbedo || !IsActiveNow) return false;
            if (!EnsureShaderAndLightMap()) return false;

            object wsl = _getWallTarget();
            if (!_readWslBounds(wsl, out int tw, out int th, out float px, out float py))
                return false;

            GpuLightingMath.ComputeLightTransform(tw, th, px, py, _areaX, _areaY, _lightW, _lightH,
                out float sx, out float sy, out float ox, out float oy);
            _bindParams(_lightTexParam, _lightVecParam, _lightTexture, sx, sy, ox, oy);
            _drawWallWithEffect(_lightEffect);
            GpuWallComposites++;
            return true;
        }

        public enum AlbedoUpdateAction
        {
            None = 0,        // Target is clean & stationary -> skip rebuild completely!
            Incremental = 1, // Target scrolled within threshold -> GPU blit + thin edge strip(s)
            FullRebuild = 2  // Dirty / mode transition / periodic refresh / large jump -> full rebuild
        }

        public static AlbedoUpdateAction ClassifyLayerUpdate(
            bool isWall,
            object wsl,
            out ScrollCopyPlan plan,
            out float newScreenX,
            out float newScreenY,
            out float newTargetX,
            out float newTargetY,
            out int newScreenW,
            out int newScreenH)
        {
            plan = default(ScrollCopyPlan);
            newScreenX = 0f; newScreenY = 0f; newTargetX = 0f; newTargetY = 0f;
            newScreenW = 0; newScreenH = 0;

            bool isAlbedo = isWall ? _wallTargetIsAlbedo : _tileTargetIsAlbedo;
            bool isDirty = isWall ? _wallsDirty : _tilesDirty;
            if (!isAlbedo || isDirty)
            {
                if (!isWall && isDirty) FullTileDirty++;
                return AlbedoUpdateAction.FullRebuild;
            }

            int cycles = isWall ? ++_wallCleanCycles : ++_tileCleanCycles;
            int maxCycles = isWall ? WallPeriodicRefreshCycles : TilePeriodicRefreshCycles;
            if (cycles >= maxCycles)
            {
                if (!isWall) FullTilePeriodic++;
                return AlbedoUpdateAction.FullRebuild;
            }

            if (!_readWslBounds(wsl, out int tw, out int th, out float oldPosX, out float oldPosY))
                return AlbedoUpdateAction.FullRebuild;

            object curRt = RenderTargetPacerHooks.GetWslTargetForGpuLight(wsl);
            if (curRt == null)
                return AlbedoUpdateAction.FullRebuild;

            _readCamOrigin(curRt, out newScreenX, out newScreenY, out newTargetX, out newTargetY, out newScreenW, out newScreenH);

            int dx = (int)Math.Round(newTargetX) - (int)Math.Round(oldPosX);
            int dy = (int)Math.Round(newTargetY) - (int)Math.Round(oldPosY);

            if (dx == 0 && dy == 0)
            {
                if (isWall) SkippedWallRebuilds++; else SkippedTileRebuilds++;
                return AlbedoUpdateAction.None;
            }

            // Compute full tile loop bounds covered by the new target origin
            int fullFirstX = (int)Math.Floor(newTargetX / 16.0) - 1;
            int fullLastXExcl = (int)Math.Ceiling((newTargetX + tw) / 16.0) + 2;
            int fullFirstY = (int)Math.Floor(newTargetY / 16.0) - 1;
            int fullLastYExcl = (int)Math.Ceiling((newTargetY + th) / 16.0) + 2;

            plan = GpuLightingMath.ComputeScrollCopyPlan(
                oldPosX, oldPosY, newTargetX, newTargetY,
                tw, th,
                fullFirstX, fullLastXExcl, fullFirstY, fullLastYExcl,
                ScrollMarginTiles,
                seamOverlapTiles: isWall ? 1 : 0);

            if (!plan.Valid && !isWall) FullTilePlan++;
            return plan.Valid ? AlbedoUpdateAction.Incremental : AlbedoUpdateAction.FullRebuild;
        }

        private static ScrollCopyPlan _pendingPlan;
        private static bool _pendingIsWall;
        private static Action _pendingRenderAction;
        private static readonly Action _runStrip1Delegate = RunPendingStrip1;
        private static readonly Action _runStrip2Delegate = RunPendingStrip2;

        private static void RunPendingStrip1()
        {
            _scrollStripIsWall = _pendingIsWall;
            _stripX0 = _pendingPlan.Strip1X0;
            _stripX1 = _pendingPlan.Strip1X1;
            _stripY0 = _pendingPlan.Strip1Y0;
            _stripY1 = _pendingPlan.Strip1Y1;
            _scrollStripActive = true;
            try { _pendingRenderAction(); }
            finally { _scrollStripActive = false; }
        }

        private static void RunPendingStrip2()
        {
            _scrollStripIsWall = _pendingIsWall;
            _stripX0 = _pendingPlan.Strip2X0;
            _stripX1 = _pendingPlan.Strip2X1;
            _stripY0 = _pendingPlan.Strip2Y0;
            _stripY1 = _pendingPlan.Strip2Y1;
            _scrollStripActive = true;
            try { _pendingRenderAction(); }
            finally { _scrollStripActive = false; }
        }

        public static void ExecuteIncrementalScroll(
            bool isWall,
            object srcRt,
            object dstRt,
            ref ScrollCopyPlan plan,
            float newScreenX,
            float newScreenY,
            int newScreenW,
            int newScreenH,
            Action renderAction)
        {
            _pendingPlan = plan;
            _pendingIsWall = isWall;
            _pendingRenderAction = renderAction;

            _renderingAlbedo = true;
            try
            {
                _executeScrollBlit(
                    srcRt, dstRt,
                    plan.SrcX, plan.SrcY, plan.DstX, plan.DstY, plan.CopyW, plan.CopyH,
                    newScreenX, newScreenY, newScreenW, newScreenH,
                    plan.HasStrip1 ? _runStrip1Delegate : null,
                    plan.HasStrip2 ? _runStrip2Delegate : null);
            }
            finally
            {
                _renderingAlbedo = false;
                _scrollStripActive = false;
                _pendingRenderAction = null;
            }

            if (isWall) ScrollWallUpdates++; else ScrollTileUpdates++;
        }
        public static bool ApplyStripBounds(ref int firstTileX, ref int lastTileX, ref int firstTileY, ref int lastTileY)
        {
            if (!_scrollStripActive) return false;

            if (_scrollStripIsWall)
            {
                // WallDrawing.DrawWalls loops: [firstTileX, lastTileX) x [firstTileY, lastTileY)
                int x0 = Math.Max(firstTileX, _stripX0);
                int x1 = Math.Min(lastTileX, _stripX1);
                int y0 = Math.Max(firstTileY, _stripY0);
                int y1 = Math.Min(lastTileY, _stripY1);
                firstTileX = x0;
                lastTileX = x1 > x0 ? x1 : x0;
                firstTileY = y0;
                lastTileY = y1 > y0 ? y1 : y0;
            }
            else
            {
                // TileDrawing.Draw loops: [firstTileX - 2, lastTileX + 2) x [firstTileY, lastTileY + 4)
                int fullX0 = firstTileX - 2;
                int fullX1 = lastTileX + 2;
                int fullY0 = firstTileY;
                int fullY1 = lastTileY + 4;

                int x0 = Math.Max(fullX0, _stripX0);
                int x1 = Math.Min(fullX1, _stripX1);
                int y0 = Math.Max(fullY0, _stripY0);
                int y1 = Math.Min(fullY1, _stripY1);

                firstTileX = x0 + 2;
                lastTileX = (x1 > x0 ? x1 : x0) - 2;
                firstTileY = y0;
                lastTileY = (y1 > y0 ? y1 : y0) - 4;
            }

            return true;
        }

        private static Func<int> BuildGetSpecialVisionMask(Type mainType)
        {
            try
            {
                MethodInfo getLocal = mainType.GetProperty("LocalPlayer", StaticAny)?.GetGetMethod(true);
                Type playerType = getLocal?.ReturnType;
                if (playerType == null) return null;

                FieldInfo fSpel = playerType.GetField("findTreasure", InstAny);
                FieldInfo fDang = playerType.GetField("dangerSense", InstAny);
                FieldInfo fBiome = playerType.GetField("biomeSight", InstAny);
                if (fSpel == null || fDang == null || fBiome == null) return null;

                var dm = new DynamicMethod("GpuSpecialVisionMask", typeof(int), Type.EmptyTypes, mainType, true);
                ILGenerator il = dm.GetILGenerator();
                LocalBuilder locP = il.DeclareLocal(playerType);
                LocalBuilder locMask = il.DeclareLocal(typeof(int));
                Label retZero = il.DefineLabel();
                Label skip1 = il.DefineLabel(), skip2 = il.DefineLabel(), skip4 = il.DefineLabel();

                il.Emit(OpCodes.Call, getLocal);
                il.Emit(OpCodes.Stloc, locP);
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Brfalse_S, retZero);

                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locMask);

                il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldfld, fSpel); il.Emit(OpCodes.Brfalse_S, skip1);
                il.Emit(OpCodes.Ldloc, locMask); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locMask);
                il.MarkLabel(skip1);

                il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldfld, fDang); il.Emit(OpCodes.Brfalse_S, skip2);
                il.Emit(OpCodes.Ldloc, locMask); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locMask);
                il.MarkLabel(skip2);

                il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldfld, fBiome); il.Emit(OpCodes.Brfalse_S, skip4);
                il.Emit(OpCodes.Ldloc, locMask); il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locMask);
                il.MarkLabel(skip4);

                il.Emit(OpCodes.Ldloc, locMask); il.Emit(OpCodes.Ret);

                il.MarkLabel(retZero);
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);

                return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
            }
            catch { return null; }
        }

        private static IEnumerable<CodeInstruction> DrawBasicTileTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            return ReplaceNotRetroCalls(instructions, ilGen, "DrawBasicTile");
        }

        private static IEnumerable<CodeInstruction> DrawSingleTileTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            return ReplaceGetColorCalls(instructions, ilGen, "DrawSingleTile");
        }

        private static IEnumerable<CodeInstruction> DrawWallsTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            var step1 = ReplaceGetColorCalls(instructions, ilGen, "DrawWalls");
            return ReplaceNotRetroCalls(step1, ilGen, "DrawWalls");
        }

        private static IEnumerable<CodeInstruction> ReplaceNotRetroCalls(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen, string tag)
        {
            MethodInfo isAlbedoGetter = typeof(GpuLightingHooks).GetProperty(nameof(IsRenderingAlbedo), StaticAny).GetGetMethod(true);
            var list = new List<CodeInstruction>();
            int patched = 0;

            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Call && Equals(ins.operand, _lightingNotRetro))
                {
                    Label skipLabel = ilGen.DefineLabel();
                    Label doneLabel = ilGen.DefineLabel();

                    var check = new CodeInstruction(OpCodes.Call, isAlbedoGetter);
                    check.labels.AddRange(ins.labels);
                    ins.labels.Clear();

                    list.Add(check);
                    list.Add(new CodeInstruction(OpCodes.Brtrue_S, skipLabel));
                    list.Add(ins);
                    list.Add(new CodeInstruction(OpCodes.Br_S, doneLabel));

                    var loadFalse = new CodeInstruction(OpCodes.Ldc_I4_0);
                    loadFalse.labels.Add(skipLabel);
                    list.Add(loadFalse);

                    var nop = new CodeInstruction(OpCodes.Nop);
                    nop.labels.Add(doneLabel);
                    list.Add(nop);
                    patched++;
                }
                else
                {
                    list.Add(ins);
                }
            }

            StubLogger.Info($"GpuLight: {tag} NotRetro transpiler patched {patched} call(s).");
            return list;
        }

        private static IEnumerable<CodeInstruction> ReplaceGetColorCalls(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen, string tag)
        {
            MethodInfo isAlbedoGetter = typeof(GpuLightingHooks).GetProperty(nameof(IsRenderingAlbedo), StaticAny).GetGetMethod(true);
            var list = new List<CodeInstruction>();
            int patched = 0;

            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Call && Equals(ins.operand, _lightingGetColor))
                {
                    Label callOrigLabel = ilGen.DefineLabel();
                    Label doneLabel = ilGen.DefineLabel();

                    var check = new CodeInstruction(OpCodes.Call, isAlbedoGetter);
                    check.labels.AddRange(ins.labels);
                    ins.labels.Clear();

                    list.Add(check);
                    list.Add(new CodeInstruction(OpCodes.Brfalse_S, callOrigLabel));
                    list.Add(new CodeInstruction(OpCodes.Pop)); // pop y
                    list.Add(new CodeInstruction(OpCodes.Pop)); // pop x
                    list.Add(new CodeInstruction(OpCodes.Call, _colorWhiteGetter));
                    list.Add(new CodeInstruction(OpCodes.Br_S, doneLabel));

                    ins.labels.Add(callOrigLabel);
                    list.Add(ins);

                    var nop = new CodeInstruction(OpCodes.Nop);
                    nop.labels.Add(doneLabel);
                    list.Add(nop);
                    patched++;
                }
                else
                {
                    list.Add(ins);
                }
            }

            StubLogger.Info($"GpuLight: {tag} GetColor transpiler patched {patched} call(s).");
            return list;
        }

        private static IEnumerable<CodeInstruction> DoDrawTilesSolidTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo prepEffect = typeof(GpuLightingHooks).GetMethod(nameof(PrepareTileCompositeEffect), StaticAny);
            var list = new List<CodeInstruction>(instructions);
            int patched = 0;

            for (int i = 0; i < list.Count - 4; i++)
            {
                if (list[i].opcode == OpCodes.Ldnull
                    && list[i + 2].opcode == OpCodes.Callvirt
                    && list[i + 2].operand is MethodInfo mi && mi.Name == "Begin"
                    && list[i + 4].opcode == OpCodes.Ldsfld
                    && list[i + 4].operand is FieldInfo fi && fi.Name == "tileTarget")
                {
                    var callPrep = new CodeInstruction(OpCodes.Call, prepEffect);
                    callPrep.labels.AddRange(list[i].labels);
                    callPrep.blocks.AddRange(list[i].blocks);
                    list[i] = callPrep;
                    list.Insert(i + 1, new CodeInstruction(OpCodes.Castclass, _effectType));
                    patched++;
                    break;
                }
            }

            StubLogger.Info($"GpuLight: DoDraw_Tiles_Solid transpiler patched {patched} site(s).");
            return list;
        }

        private static IEnumerable<CodeInstruction> DoDrawWallsAndBlacksTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            MethodInfo tryDrawWalls = typeof(GpuLightingHooks).GetMethod(nameof(TryDrawWallTargetGpuLit), StaticAny);
            var list = new List<CodeInstruction>(instructions);
            int patched = 0;

            for (int i = 0; i < list.Count - 10; i++)
            {
                if (list[i].opcode == OpCodes.Ldsfld && list[i].operand is FieldInfo sbFi && sbFi.Name == "spriteBatch"
                    && list[i + 1].opcode == OpCodes.Ldsfld && list[i + 1].operand is FieldInfo wtFi && wtFi.Name == "wallTarget")
                {
                    // Find the SpriteBatch.Draw call that ends the wallTarget draw block
                    int afterDrawIdx = -1;
                    for (int j = i + 2; j < Math.Min(i + 14, list.Count); j++)
                    {
                        if (list[j].opcode == OpCodes.Callvirt && list[j].operand is MethodInfo dmi && dmi.Name == "Draw")
                        {
                            afterDrawIdx = j + 1;
                            break;
                        }
                    }

                    if (afterDrawIdx > i && afterDrawIdx < list.Count)
                    {
                        Label afterWallDraw = ilGen.DefineLabel();
                        list[afterDrawIdx].labels.Add(afterWallDraw);

                        var callTry = new CodeInstruction(OpCodes.Call, tryDrawWalls);
                        callTry.labels.AddRange(list[i].labels);
                        callTry.blocks.AddRange(list[i].blocks);
                        list[i].labels.Clear();
                        list[i].blocks.Clear();

                        list.Insert(i, new CodeInstruction(OpCodes.Brtrue_S, afterWallDraw));
                        list.Insert(i, callTry);
                        patched++;
                        break;
                    }
                }
            }

            StubLogger.Info($"GpuLight: DoDraw_WallsAndBlacks transpiler patched {patched} site(s).");
            return list;
        }
    }
}
