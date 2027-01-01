using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private const int StationaryTileRefreshCycles = 24; // ~1.6s at 15 Hz lighting cadence
        private const int StationaryWallRefreshCycles = 30; // ~2.0s at 15 Hz lighting cadence
        private static readonly long StationaryTileRefreshTicks = (long)(Stopwatch.Frequency * 1.5);
        private static readonly long StationaryWallRefreshTicks = (long)(Stopwatch.Frequency * 2.0);

        private static bool _installed;
        private static bool _shaderFailed;
        private static RuntimeSettings _settings;

        private static Type _effectType;
        private static Type _colorType;
        private static MethodInfo _colorWhiteGetter;
        private static MethodInfo _colorMultiplyFloat;
        private static MethodInfo _lightingGetColor;
        private static MethodInfo _lightingGetCornerColors;
        private static MethodInfo _lightingNotRetro;
        private static Type _vertexColorsType;
        private static FieldInfo _vcTopLeft, _vcTopRight, _vcBottomLeft, _vcBottomRight;

        // Read by JIT-inlined IL transpilers in TileDrawing, WallDrawing & LiquidRenderer
        private static bool _renderingAlbedo;
        public static bool IsRenderingAlbedo => _renderingAlbedo;

        // Tracks whether the currently committed tileTarget / wallTarget / water targets hold unlit albedo
        private static bool _tileTargetIsAlbedo;
        private static bool _wallTargetIsAlbedo;
        private static bool _tile2TargetIsAlbedo;
        private static bool _tile2GpuLightReady;
        private static int _doDrawTile2SitesPatched;
        private static bool _waterTargetIsAlbedo;
        private static bool _backWaterTargetIsAlbedo;
        private static bool _waterGpuLightReady;
        private static int _doDrawWaterSitesPatched;
        private static int _cornerColorsSitesPatched;
        public static bool IsTile2GpuLightingReady => _tile2GpuLightReady;
        public static bool Tile2TargetIsAlbedo => _tile2TargetIsAlbedo;
        public static bool IsWaterGpuLightingReady => _waterGpuLightReady;
        public static bool WaterTargetIsAlbedo => _waterTargetIsAlbedo;
        public static bool BackWaterTargetIsAlbedo => _backWaterTargetIsAlbedo;

        // Dirty flags + cached world-tile bounds of tileTarget / wallTarget / tile2Target for spatial dirty filtering
        private static volatile bool _lightMapDirty = true;
        internal static readonly LayerDirtyFlag TileDirty = new LayerDirtyFlag();
        internal static readonly LayerDirtyFlag WallDirty = new LayerDirtyFlag();
        internal static readonly LayerDirtyFlag Tile2Dirty = new LayerDirtyFlag();
        // Paint can become ready between slices. A commit of the older job must not
        // clear that notification; consume it only when planning the next redraw.
        private static volatile bool _tilePaintPending, _wallPaintPending;
        private static bool _hasTileBounds;
        private static int _tileMinX, _tileMaxX, _tileMinY, _tileMaxY;
        private static bool _hasWallBounds;
        private static int _wallMinX, _wallMaxX, _wallMinY, _wallMaxY;
        private static bool _wallTargetHasAnimatedWall;
        private static readonly bool[] _animatedWallTypes = new bool[1024];
        private static bool _hasAnimatedWallTable;
        private static GpuLightingDelegates.HasAnimatedWallDelegate _hasAnimatedWallInBounds;
        private static bool _tileTargetHasAnimatedTile;
        private static readonly bool[] _animatedTileTypes = new bool[2048];
        private static bool _hasAnimatedTileTable;
        private static GpuLightingDelegates.HasAnimatedTileDelegate _hasAnimatedTileInBounds;
        private static bool _hasUploadedLightMap;
        private static int _tileCleanCycles;
        private static int _wallCleanCycles;
        private static int _tile2CleanCycles;
        private static long _lastTileFullRefreshStamp;
        private static long _lastWallFullRefreshStamp;
        private static bool _hasLastTile2Origin;
        private static int _lastTile2OriginX, _lastTile2OriginY;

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
        private static int _lastAsyncLightSeq;

        // Compiled delegates
        private static GpuLightingDelegates.ReadAndPackLightMapDelegate _readAndPack;
        private static GpuLightingDelegates.CreateEffectDelegate _createEffect;
        private static GpuLightingDelegates.CreateTextureDelegate _createTexture;
        private static GpuLightingDelegates.UploadTextureDelegate _uploadTexture;
        private static GpuLightingDelegates.TextureHealthDelegate _checkTexHealth;
        private static GpuLightingDelegates.BindLightParamsDelegate _bindParams;
        private static GpuLightingDelegates.RestoreSamplerStateDelegate _restoreSamplerSlot1;
        private static GpuLightingDelegates.ReadWslBoundsDelegate _readWslBounds;
        private static GpuLightingDelegates.ReadCameraTargetOriginDelegate _readCamOrigin;
        private static GpuLightingDelegates.DrawWallTargetWithEffectDelegate _drawWallWithEffect;
        private static GpuLightingDelegates.DrawWallTargetWithEffectDelegate _drawTile2WithEffect;
        private static GpuLightingDelegates.DrawWallTargetWithEffectDelegate _drawWaterWithEffect;
        private static GpuLightingDelegates.DrawWallTargetWithEffectDelegate _drawBackWaterWithEffect;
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
        private static Func<object> _getTile2Target;
        private static Func<object> _getWaterTarget;
        private static Func<object> _getBackWaterTarget;

        // Diagnostics
        public static long GpuTile2Composites;
        public static long SkippedTile2Rebuilds;
        public static long GpuWaterComposites;
        public static long GpuBackWaterComposites;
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
            return $"active={IsActiveNow} shaderFailed={_shaderFailed} usingNew={newL} drawToScreen={dts} visionMask={vm} visionOverlay={_applySpecialVision != null} tileAlbedo={_tileTargetIsAlbedo} wallAlbedo={_wallTargetIsAlbedo} tile2Albedo={_tile2TargetIsAlbedo} waterAlbedo={_waterTargetIsAlbedo} backWaterAlbedo={_backWaterTargetIsAlbedo}";
        }

        public static void BeginAlbedoRender() => _renderingAlbedo = true;
        public static void EndAlbedoRender() => _renderingAlbedo = false;

        /// <summary>
        /// Primes the GPU LightMap shader and uploads the current LightMap during device recovery
        /// so targets can be rebuilt directly as GPU-lit albedo in a single pass with zero flicker.
        /// </summary>
        public static bool TryPrimeForRecovery() => IsActiveNow && EnsureShaderAndLightMap();

        public static void NotifyTileTargetUpdated(bool isAlbedo, bool resetPeriodicCounter = true)
        {
            _tileTargetIsAlbedo = isAlbedo;
            PostDrawTilesCacheHooks.Invalidate();
            if (isAlbedo)
            {
                if (resetPeriodicCounter)
                {
                    _tileCleanCycles = 0;
                    _lastTileFullRefreshStamp = Stopwatch.GetTimestamp();
                }
                CacheLayerBounds(false);
                if (!resetPeriodicCounter && _pruneTileEntityCaches != null && _hasTileBounds)
                    _pruneTileEntityCaches(_tileMinX, _tileMaxX, _tileMinY, _tileMaxY);
            }
            else
            {
                _hasTileBounds = false;
                _tileTargetHasAnimatedTile = false;
            }
        }

        public static void NotifyWallTargetUpdated(bool isAlbedo, bool resetPeriodicCounter = true)
        {
            _wallTargetIsAlbedo = isAlbedo;
            if (isAlbedo)
            {
                if (resetPeriodicCounter)
                {
                    _wallCleanCycles = 0;
                    _lastWallFullRefreshStamp = Stopwatch.GetTimestamp();
                }
                CacheLayerBounds(true);
            }
            else
            {
                _hasWallBounds = false;
                _wallTargetHasAnimatedWall = false;
            }
        }

        internal static void MarkAllLayersDirty()
        {
            TileDirty.Mark();
            WallDirty.Mark();
            Tile2Dirty.Mark();
        }

        /// <summary>
        /// Widens the dirty filter to cover the area a sliced redraw is about to draw. Until it commits,
        /// the cached bounds describe the old target and would drop edits in the newly scrolled-in area.
        /// </summary>
        public static void NotifyRedrawStarting(bool isWall, object wsl)
        {
            if (!(isWall ? _hasWallBounds : _hasTileBounds)) return; // Unfiltered: every edit counts.
            object rt = RenderTargetPacerHooks.GetWslTargetForGpuLight(wsl);
            if (rt == null || !_readWslBounds(wsl, out int tw, out int th, out _, out _))
            {
                if (isWall) _hasWallBounds = false; else _hasTileBounds = false;
                return;
            }
            _readCamOrigin(rt, out _, out _, out float px, out float py, out _, out _);
            GpuLightingMath.TargetTileBounds(px, py, tw, th, out int minX, out int maxX, out int minY, out int maxY);
            if (isWall)
            {
                _wallMinX = Math.Min(_wallMinX, minX); _wallMaxX = Math.Max(_wallMaxX, maxX);
                _wallMinY = Math.Min(_wallMinY, minY); _wallMaxY = Math.Max(_wallMaxY, maxY);
            }
            else
            {
                _tileMinX = Math.Min(_tileMinX, minX); _tileMaxX = Math.Max(_tileMaxX, maxX);
                _tileMinY = Math.Min(_tileMinY, minY); _tileMaxY = Math.Max(_tileMaxY, maxY);
            }
        }

        private static void CacheLayerBounds(bool isWall)
        {
            if (_readWslBounds == null) return;
            object wsl = isWall ? _getWallTarget?.Invoke() : _getTileTarget?.Invoke();
            if (wsl == null || !_readWslBounds(wsl, out int tw, out int th, out float px, out float py))
                return;
            GpuLightingMath.TargetTileBounds(px, py, tw, th, out int minX, out int maxX, out int minY, out int maxY);
            if (isWall)
            {
                _wallMinX = minX; _wallMaxX = maxX; _wallMinY = minY; _wallMaxY = maxY;
                _hasWallBounds = true;
                _wallTargetHasAnimatedWall = _hasAnimatedWallTable && _hasAnimatedWallInBounds != null
                    && _hasAnimatedWallInBounds(minX, maxX, minY, maxY, _animatedWallTypes);
            }
            else
            {
                _tileMinX = minX; _tileMaxX = maxX; _tileMinY = minY; _tileMaxY = maxY;
                _hasTileBounds = true;
                _tileTargetHasAnimatedTile = _hasAnimatedTileTable && _hasAnimatedTileInBounds != null
                    && _hasAnimatedTileInBounds(minX, maxX, minY, maxY, _animatedTileTypes);
            }
        }

        public static bool IsTile2Dirty => Tile2Dirty.IsDirty || _tilePaintPending;

        public static void NotifyTile2TargetUpdated(bool isAlbedo)
        {
            _tile2TargetIsAlbedo = isAlbedo;
            PostDrawTilesCacheHooks.Invalidate();
            if (isAlbedo)
            {
                _tile2CleanCycles = 0;
                object wsl = _getTile2Target?.Invoke();
                if (wsl != null && _readWslBounds != null && _readWslBounds(wsl, out _, out _, out float px, out float py))
                {
                    _lastTile2OriginX = (int)Math.Round(px);
                    _lastTile2OriginY = (int)Math.Round(py);
                    _hasLastTile2Origin = true;
                }
            }
            else
            {
                _hasLastTile2Origin = false;
            }
        }

        public static bool ShouldSkipTile2Rebuild(object wsl)
        {
            if (!_tile2TargetIsAlbedo || !_tile2GpuLightReady || Tile2Dirty.IsDirty || _tilePaintPending)
                return false;
            if (++_tile2CleanCycles >= StationaryTileRefreshCycles)
                return false;
            if (!_hasLastTile2Origin || _readWslBounds == null || _readCamOrigin == null)
                return false;
            object curRt = RenderTargetPacerHooks.GetWslTargetForGpuLight(wsl);
            if (curRt == null) return false;
            _readCamOrigin(curRt, out _, out _, out float newTargetX, out float newTargetY, out _, out _);
            int nx = (int)Math.Round(newTargetX);
            int ny = (int)Math.Round(newTargetY);
            if (nx == _lastTile2OriginX && ny == _lastTile2OriginY)
            {
                SkippedTile2Rebuilds++;
                return true;
            }
            return false;
        }

        public static void NotifyWaterTargetUpdated(bool isBackWater, bool isAlbedo)
        {
            if (isBackWater) _backWaterTargetIsAlbedo = isAlbedo;
            else _waterTargetIsAlbedo = isAlbedo;
        }

        public static void NotifyTargetsResetToCpuLit()
        {
            _tileTargetIsAlbedo = false;
            _wallTargetIsAlbedo = false;
            _tile2TargetIsAlbedo = false;
            _waterTargetIsAlbedo = false;
            _backWaterTargetIsAlbedo = false;
            MarkAllLayersDirty();
            _hasTileBounds = false;
            _hasWallBounds = false;
            _tileTargetHasAnimatedTile = false;
            _wallTargetHasAnimatedWall = false;
            _hasLastTile2Origin = false;
            _tileCleanCycles = 0;
            _wallCleanCycles = 0;
            _tile2CleanCycles = 0;
            _lastTileFullRefreshStamp = 0;
            _lastWallFullRefreshStamp = 0;
        }

        internal static void InvalidateGraphics()
        {
            NotifyTargetsResetToCpuLit();
            _hasUploadedLightMap = false;
            _lightMapDirty = true;
            _lastAsyncLightSeq = 0;
            AsyncLightingHooks.Invalidate();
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
            GpuTile2Composites = 0;
            SkippedTile2Rebuilds = 0;
            GpuWaterComposites = 0;
            GpuBackWaterComposites = 0;
            AsyncLightingHooks.ResetStats();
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
                _restoreSamplerSlot1 = GpuLightingDelegates.BuildRestoreSamplerSlot1(mainType);
                _readWslBounds = GpuLightingDelegates.BuildReadWslBounds(wslType);
                _readCamOrigin = GpuLightingDelegates.BuildReadCameraTargetOrigin(mainType, rtType);
                _drawWallWithEffect = GpuLightingDelegates.BuildDrawWallTargetWithEffect(mainType, wslType);
                _executeScrollBlit = GpuLightingDelegates.BuildExecuteScrollBlit(mainType, rtType);
                _isSolidLayerTile = GpuLightingDelegates.BuildIsSolidLayerTile(mainType, tdType);
                _pruneTileEntityCaches = GpuLightingDelegates.BuildPruneTileEntityCaches(mainType, tdType);
                _applySpecialVision = GpuLightingDelegates.BuildApplySpecialVisionOverlay(mainType, tdType);
                _hasAnimatedWallInBounds = GpuLightingDelegates.BuildHasAnimatedWall(mainType);
                ScanAnimatedWallTypes(mainType);
                _hasAnimatedTileInBounds = GpuLightingDelegates.BuildHasAnimatedTile(mainType, tdType);
                ScanAnimatedTileTypes(mainType);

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

                // A teleport can expose an unprepared paint variant. Terraria draws the
                // base texture until a later PrepareAllRequests completes the holder.
                var paint = terrariaAsm.GetType("Terraria.GameContent.TilePaintSystemV2", true);
                harmony.Patch(paint.GetNestedType("TileRenderTargetHolder", BindingFlags.Public | BindingFlags.NonPublic)
                    .GetMethod("Prepare", InstAny), postfix: new HarmonyMethod(typeof(GpuLightingHooks), nameof(TilePaintReady)));
                harmony.Patch(paint.GetNestedType("WallRenderTargetHolder", BindingFlags.Public | BindingFlags.NonPublic)
                    .GetMethod("Prepare", InstAny), postfix: new HarmonyMethod(typeof(GpuLightingHooks), nameof(WallPaintReady)));

                // Server paint updates can reuse an already prepared texture.
                var tilePaint = new HarmonyMethod(typeof(GpuLightingHooks), nameof(TilePaintChanged));
                var wallPaint = new HarmonyMethod(typeof(GpuLightingHooks), nameof(WallPaintChanged));
                harmony.Patch(wgType.GetMethod("paintTile", StaticAny), postfix: tilePaint);
                harmony.Patch(wgType.GetMethod("paintCoatTile", StaticAny), postfix: tilePaint);
                harmony.Patch(wgType.GetMethod("paintWall", StaticAny), postfix: wallPaint);
                harmony.Patch(wgType.GetMethod("paintCoatWall", StaticAny), postfix: wallPaint);

                // Patch rendering & compositing
                PatchMethod(harmony, tdType.GetMethod("DrawBasicTile", InstAny), nameof(DrawBasicTileTranspiler));
                PatchMethod(harmony, tdType.GetMethod("DrawSingleTile", InstAny), nameof(DrawSingleTileTranspiler));
                PatchMethod(harmony, wdType.GetMethod("DrawWalls", InstAny), nameof(DrawWallsTranspiler));
                PatchMethod(harmony, mainType.GetMethod("DoDraw_Tiles_Solid", InstAny), nameof(DoDrawTilesSolidTranspiler));
                MethodInfo doDrawSolid = mainType.GetMethod("DoDraw_Tiles_Solid", InstAny);
                if (doDrawSolid != null && _restoreSamplerSlot1 != null)
                {
                    harmony.Patch(doDrawSolid, postfix: new HarmonyMethod(typeof(GpuLightingHooks), nameof(DoDrawTilesSolidPostfix)));
                }
                PatchMethod(harmony, mainType.GetMethod("DoDraw_WallsAndBlacks", InstAny), nameof(DoDrawWallsAndBlacksTranspiler));

                MethodInfo presentMethod = leType.GetMethod("Present", InstAny, null, Type.EmptyTypes, null);
                if (presentMethod != null)
                {
                    harmony.Patch(presentMethod, postfix: new HarmonyMethod(typeof(GpuLightingHooks), nameof(LightingPresentPostfix)));
                }

                // Patch WorldGen & Wiring tile/wall mutation entry points for dirty invalidation
                if (wgType != null)
                {
                    var markTilesSq = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkTilesSqPostfix));
                    var markTilesAny = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkTilesAnyPostfix));
                    var markTilesAnyPos = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkTilesAnyPosPostfix));
                    var markRangeFrame = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkRangeFramePostfix));
                    var markConvert = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkConvertPostfix));
                    var markWalls = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkWallsDirtyPostfix));
                    TryPostfix(harmony, wgType, "SquareTileFrame", markTilesSq);
                    TryPostfix(harmony, wgType, "PlaceTile", markTilesSq);
                    TryPostfix(harmony, wgType, "KillTile", markTilesAny);
                    TryPostfixAll(harmony, wgType, "TileFrame", markTilesAnyPos, 2);
                    TryPostfixAll(harmony, wgType, "RangeFrame", markRangeFrame, 4);
                    TryPostfixAll(harmony, wgType, "Convert", markConvert, 2);
                    TryPostfix(harmony, wgType, "SquareWallFrame", markWalls);
                    TryPostfix(harmony, wgType, "PlaceWall", markWalls);
                    TryPostfix(harmony, wgType, "KillWall", markWalls);
                }

                Type wiringType = terrariaAsm.GetType("Terraria.Wiring", false);
                if (wiringType != null)
                {
                    var markTilesAnyPos = new HarmonyMethod(typeof(GpuLightingHooks), nameof(MarkTilesAnyPosPostfix));
                    TryPostfixAll(harmony, wiringType, "Actuate", markTilesAnyPos, 2);
                    TryPostfixAll(harmony, wiringType, "ActuateForced", markTilesAnyPos, 2);
                }

                _installed = true;
                InstallTile2GpuLighting(harmony, mainType, wslType);
                InstallWaterGpuLighting(harmony, terrariaAsm, mainType, tdType, lightingType, wslType);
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

        private static void TryPostfixAll(Harmony harmony, Type type, string name, HarmonyMethod postfix, int minIntParams)
        {
            try
            {
                foreach (MethodInfo m in type.GetMethods(StaticAny))
                {
                    if (m.Name != name) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length < minIntParams) continue;
                    bool match = true;
                    for (int k = 0; k < minIntParams; k++)
                    {
                        if (ps[k].ParameterType != typeof(int)) { match = false; break; }
                    }
                    if (match) harmony.Patch(m, postfix: postfix);
                }
            }
            catch { }
        }

        private static void LightingPresentPostfix() => _lightMapDirty = true;

        private static void ScanAnimatedWallTypes(Type mainType)
        {
            try
            {
                Array.Clear(_animatedWallTypes, 0, _animatedWallTypes.Length);
                FieldInfo wfField = mainType.GetField("wallFrame", StaticAny);
                FieldInfo wfcField = mainType.GetField("wallFrameCounter", StaticAny);
                MethodInfo animateWalls = mainType.GetMethod("DoUpdate_AnimateWalls", StaticAny, null, Type.EmptyTypes, null)
                    ?? mainType.GetMethod("DoUpdate_AnimateWalls", InstAny, null, Type.EmptyTypes, null);
                if (animateWalls == null || (wfField == null && wfcField == null)) return;

                var il = PatchProcessor.GetOriginalInstructions(animateWalls);
                int count = 0;
                for (int i = 0; i < il.Count - 1; i++)
                {
                    if (il[i].opcode != OpCodes.Ldsfld) continue;
                    if (!Equals(il[i].operand, wfField) && !Equals(il[i].operand, wfcField)) continue;

                    int id = -1;
                    OpCode next = il[i + 1].opcode;
                    if (next == OpCodes.Ldc_I4 && il[i + 1].operand is int iv) id = iv;
                    else if (next == OpCodes.Ldc_I4_S && il[i + 1].operand is sbyte sb) id = sb;

                    if (id > 0 && id < _animatedWallTypes.Length && !_animatedWallTypes[id])
                    {
                        _animatedWallTypes[id] = true;
                        count++;
                    }
                }

                _hasAnimatedWallTable = count > 0;
                if (_hasAnimatedWallTable)
                    StubLogger.Info($"GpuLight: detected {count} animated wall type(s) for full-rate wall animation.");
            }
            catch { }
        }

        private static int TryReadIntConstant(CodeInstruction ins)
        {
            OpCode op = ins.opcode;
            if (op == OpCodes.Ldc_I4 && ins.operand is int iv) return iv;
            if (op == OpCodes.Ldc_I4_S && ins.operand is sbyte sb) return sb;
            if (op == OpCodes.Ldc_I4_0) return 0;
            if (op == OpCodes.Ldc_I4_1) return 1;
            if (op == OpCodes.Ldc_I4_2) return 2;
            if (op == OpCodes.Ldc_I4_3) return 3;
            if (op == OpCodes.Ldc_I4_4) return 4;
            if (op == OpCodes.Ldc_I4_5) return 5;
            if (op == OpCodes.Ldc_I4_6) return 6;
            if (op == OpCodes.Ldc_I4_7) return 7;
            if (op == OpCodes.Ldc_I4_8) return 8;
            return -1;
        }

        private static void ScanAnimatedTileTypes(Type mainType)
        {
            try
            {
                Array.Clear(_animatedTileTypes, 0, _animatedTileTypes.Length);
                FieldInfo tfField = mainType.GetField("tileFrame", StaticAny);
                FieldInfo tfcField = mainType.GetField("tileFrameCounter", StaticAny);
                if (tfField == null && tfcField == null) return;

                int count = 0;
                foreach (MethodInfo method in mainType.GetMethods(StaticAny | InstAny))
                {
                    if (method.Name != "AnimateTiles" && !method.Name.StartsWith("AnimateTiles_", StringComparison.Ordinal))
                        continue;
                    if (method.GetMethodBody() == null)
                        continue;

                    var il = PatchProcessor.GetOriginalInstructions(method);
                    for (int i = 0; i < il.Count - 1; i++)
                    {
                        if (il[i].opcode != OpCodes.Ldsfld) continue;
                        if (!Equals(il[i].operand, tfField) && !Equals(il[i].operand, tfcField)) continue;

                        int id = TryReadIntConstant(il[i + 1]);
                        if (id > 0 && id < _animatedTileTypes.Length && !_animatedTileTypes[id])
                        {
                            _animatedTileTypes[id] = true;
                            count++;
                        }
                    }
                }

                // RainbowBrick cycles color via Main.DiscoColor rather than Main.tileFrame
                Type tileIdType = mainType.Assembly.GetType("Terraria.ID.TileID", false);
                FieldInfo rainbowField = tileIdType?.GetField("RainbowBrick", StaticAny);
                if (rainbowField != null && rainbowField.IsLiteral)
                {
                    int rainbowId = Convert.ToInt32(rainbowField.GetRawConstantValue());
                    if (rainbowId > 0 && rainbowId < _animatedTileTypes.Length && !_animatedTileTypes[rainbowId])
                    {
                        _animatedTileTypes[rainbowId] = true;
                        count++;
                    }
                }

                _hasAnimatedTileTable = count > 0;
                if (_hasAnimatedTileTable)
                    StubLogger.Info($"GpuLight: detected {count} animated tile type(s) for full-rate solid tile animation.");
            }
            catch { }
        }

        private static void TilePaintReady()
        {
            _tilePaintPending = true;
            Tile2Dirty.Mark();
        }
        private static void WallPaintReady() => _wallPaintPending = true;

        private static void TilePaintChanged(int __0, int __1, bool __result)
        {
            if (__result && (!_hasTileBounds || (__0 >= _tileMinX && __0 <= _tileMaxX && __1 >= _tileMinY && __1 <= _tileMaxY)))
                TilePaintReady();
        }

        private static void WallPaintChanged(int __0, int __1, bool __result)
        {
            if (__result && (!_hasWallBounds || (__0 >= _wallMinX && __0 <= _wallMaxX && __1 >= _wallMinY && __1 <= _wallMaxY)))
                WallPaintReady();
        }

        private static void MarkTilesSqPostfix(int i, int j)
        {
            if (_hasTileBounds && (i < _tileMinX || i > _tileMaxX || j < _tileMinY || j > _tileMaxY))
                return;
            if (_isSolidLayerTile != null && !_isSolidLayerTile(i, j))
            {
                Tile2Dirty.Mark();
                return;
            }
            TileDirty.Mark();
        }

        private static void MarkTilesAnyPostfix(int i, int j)
        {
            if (!_hasTileBounds || (i >= _tileMinX && i <= _tileMaxX && j >= _tileMinY && j <= _tileMaxY))
            {
                TileDirty.Mark();
                Tile2Dirty.Mark();
            }
        }

        private static void MarkTilesAnyPosPostfix(int __0, int __1)
        {
            if (!_hasTileBounds || (__0 >= _tileMinX && __0 <= _tileMaxX && __1 >= _tileMinY && __1 <= _tileMaxY))
            {
                TileDirty.Mark();
                Tile2Dirty.Mark();
            }
        }

        private static void MarkRangeFramePostfix(int __0, int __1, int __2, int __3)
        {
            int minX = __0 <= __2 ? __0 : __2;
            int maxX = __0 <= __2 ? __2 : __0;
            int minY = __1 <= __3 ? __1 : __3;
            int maxY = __1 <= __3 ? __3 : __1;

            if (!_hasTileBounds || (maxX >= _tileMinX && minX <= _tileMaxX && maxY >= _tileMinY && minY <= _tileMaxY))
            {
                TileDirty.Mark();
                Tile2Dirty.Mark();
            }
            if (!_hasWallBounds || (maxX >= _wallMinX && minX <= _wallMaxX && maxY >= _wallMinY && minY <= _wallMaxY))
            {
                WallDirty.Mark();
            }
        }

        private static void MarkConvertPostfix(int __0, int __1)
        {
            const int ConvertPad = 12;
            if (!_hasTileBounds || (__0 + ConvertPad >= _tileMinX && __0 - ConvertPad <= _tileMaxX
                && __1 + ConvertPad >= _tileMinY && __1 - ConvertPad <= _tileMaxY))
            {
                TileDirty.Mark();
                Tile2Dirty.Mark();
            }
            if (!_hasWallBounds || (__0 + ConvertPad >= _wallMinX && __0 - ConvertPad <= _wallMaxX
                && __1 + ConvertPad >= _wallMinY && __1 - ConvertPad <= _wallMaxY))
            {
                WallDirty.Mark();
            }
        }

        private static void MarkWallsDirtyPostfix(int i, int j)
        {
            if (!_hasWallBounds || (i >= _wallMinX && i <= _wallMaxX && j >= _wallMinY && j <= _wallMaxY))
                WallDirty.Mark();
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
                bool visionChanged = visionMask != _lastVisionMask;
                if (visionChanged)
                {
                    _lastVisionMask = visionMask;
                    _lightMapDirty = true;
                }

                int tw = 0, th = 0;
                bool texHealthy = _lightTexture != null && _checkTexHealth(_lightTexture, out tw, out th) && tw > 0 && th > 0;
                if (_lightMapDirty || !_hasUploadedLightMap || !texHealthy)
                {
                    if (AsyncLightingHooks.IsActive)
                    {
                        int seq = (!texHealthy || !_hasUploadedLightMap || visionChanged) ? 0 : _lastAsyncLightSeq;
                        if (AsyncLightingHooks.TryGetPackedLightMap(ref seq, out uint[] asyncPixels, out int aax, out int aay, out int alw, out int alh))
                        {
                            uint[] uploadPixels = asyncPixels;
                            int pixelCount = alw * alh;
                            if (visionMask != 0 && _applySpecialVision != null)
                            {
                                // Apply special-vision overlays strictly on the main thread onto a
                                // scratch copy so Main.tile/LocalPlayer/IsTileDangerous are never read
                                // off-thread and the worker's clean packed buffer remains reusable.
                                if (_lightPixels == null || _lightPixels.Length < pixelCount)
                                    _lightPixels = new uint[pixelCount];
                                Buffer.BlockCopy(asyncPixels, 0, _lightPixels, 0, pixelCount * sizeof(uint));
                                _applySpecialVision(_lightPixels, aax, aay, alw, alh, visionMask);
                                uploadPixels = _lightPixels;
                            }

                            if (!texHealthy || tw != alw || th != alh)
                            {
                                try { (_lightTexture as IDisposable)?.Dispose(); } catch { }
                                _lightTexture = _createTexture(alw, alh);
                                if (_lightTexture == null) return false;
                            }

                            _uploadTexture(_lightTexture, uploadPixels, pixelCount);
                            _areaX = aax;
                            _areaY = aay;
                            _lightW = alw;
                            _lightH = alh;
                            _lastAsyncLightSeq = seq;
                            _lightMapDirty = false;
                            _hasUploadedLightMap = true;
                            LightUploads++;
                            return true;
                        }

                        if (!visionChanged && _hasUploadedLightMap && texHealthy)
                            return true;
                    }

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

        private static void DoDrawTilesSolidPostfix()
        {
            if (_tileTargetIsAlbedo && IsActiveNow)
                _restoreSamplerSlot1?.Invoke();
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
            _restoreSamplerSlot1?.Invoke();
            GpuWallComposites++;
            return true;
        }

        /// <summary>
        /// Called by Main.DoDraw_Tiles_NonSolid transpiler before vanilla tile2Target draw.
        /// Returns true if tile2Target was drawn with GPU LightMap shader.
        /// </summary>
        public static bool TryDrawTile2TargetGpuLit()
        {
            if (!_tile2TargetIsAlbedo || !_tile2GpuLightReady || !IsActiveNow) return false;
            if (!EnsureShaderAndLightMap()) return false;

            object wsl = _getTile2Target();
            if (!_readWslBounds(wsl, out int tw, out int th, out float px, out float py))
                return false;

            GpuLightingMath.ComputeLightTransform(tw, th, px, py, _areaX, _areaY, _lightW, _lightH,
                out float sx, out float sy, out float ox, out float oy);
            _bindParams(_lightTexParam, _lightVecParam, _lightTexture, sx, sy, ox, oy);
            _drawTile2WithEffect(_lightEffect);
            _restoreSamplerSlot1?.Invoke();
            GpuTile2Composites++;
            return true;
        }

        /// <summary>
        /// Called by Main.DoDraw transpiler before vanilla waterTarget / backWaterTarget draw.
        /// Returns true if the target was drawn with GPU LightMap shader.
        /// </summary>
        public static bool TryDrawWaterTargetGpuLit(bool isBackWater)
        {
            bool isAlbedo = isBackWater ? _backWaterTargetIsAlbedo : _waterTargetIsAlbedo;
            if (!isAlbedo || !_waterGpuLightReady || !IsActiveNow) return false;
            if (!EnsureShaderAndLightMap()) return false;

            object wsl = isBackWater ? _getBackWaterTarget() : _getWaterTarget();
            if (!_readWslBounds(wsl, out int tw, out int th, out float px, out float py))
                return false;

            GpuLightingMath.ComputeLightTransform(tw, th, px, py, _areaX, _areaY, _lightW, _lightH,
                out float sx, out float sy, out float ox, out float oy);
            _bindParams(_lightTexParam, _lightVecParam, _lightTexture, sx, sy, ox, oy);
            if (isBackWater)
            {
                _drawBackWaterWithEffect(_lightEffect);
                GpuBackWaterComposites++;
            }
            else
            {
                _drawWaterWithEffect(_lightEffect);
                GpuWaterComposites++;
            }
            _restoreSamplerSlot1?.Invoke();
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
            if (isWall && _wallPaintPending)
            {
                _wallPaintPending = false;
                WallDirty.Mark();
            }
            else if (!isWall && _tilePaintPending)
            {
                _tilePaintPending = false;
                TileDirty.Mark();
            }
            bool isDirty = isWall ? WallDirty.IsDirty : TileDirty.IsDirty;
            bool hasAnimated = isWall ? _wallTargetHasAnimatedWall : _tileTargetHasAnimatedTile;
            if (!isAlbedo || isDirty)
            {
                if (!isWall && isDirty) FullTileDirty++;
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
                // When standing still with animated walls or solid tiles on screen, rebuild at full
                // 15 Hz so animations run at vanilla speed instead of freezing.
                if (hasAnimated)
                    return AlbedoUpdateAction.FullRebuild;

                // Periodic stationary refresh fallback (~1.5s tiles / ~2.0s walls) so unhooked
                // multiplayer, door, wiring, or direct Main.tile edits never remain frozen indefinitely.
                long now = Stopwatch.GetTimestamp();
                long lastStamp = isWall ? _lastWallFullRefreshStamp : _lastTileFullRefreshStamp;
                long maxAge = isWall ? StationaryWallRefreshTicks : StationaryTileRefreshTicks;
                int stationaryCycles = isWall ? ++_wallCleanCycles : ++_tileCleanCycles;
                int maxStationaryCycles = isWall ? StationaryWallRefreshCycles : StationaryTileRefreshCycles;
                if (stationaryCycles >= maxStationaryCycles || (lastStamp != 0 && now - lastStamp >= maxAge))
                {
                    if (!isWall) FullTilePeriodic++;
                    return AlbedoUpdateAction.FullRebuild;
                }

                if (isWall) SkippedWallRebuilds++; else SkippedTileRebuilds++;
                return AlbedoUpdateAction.None;
            }

            int cycles = isWall ? ++_wallCleanCycles : ++_tileCleanCycles;
            int maxCycles = hasAnimated ? 6 : (isWall ? WallPeriodicRefreshCycles : TilePeriodicRefreshCycles);
            if (cycles >= maxCycles)
            {
                if (!isWall) FullTilePeriodic++;
                return AlbedoUpdateAction.FullRebuild;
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

        private static void InstallTile2GpuLighting(Harmony harmony, Type mainType, Type wslType)
        {
            try
            {
                FieldInfo tile2Field = mainType.GetField("tile2Target", StaticAny);
                MethodInfo doDrawNonSolid = mainType.GetMethod("DoDraw_Tiles_NonSolid", InstAny);
                if (tile2Field == null || doDrawNonSolid == null)
                {
                    StubLogger.Warn("GpuLight.Tile2: missing tile2Target or DoDraw_Tiles_NonSolid; skipped.");
                    return;
                }

                _drawTile2WithEffect = GpuLightingDelegates.BuildDrawLayerTargetWithEffect(mainType, wslType, "tile2Target");
                _getTile2Target = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(tile2Field);
                if (_drawTile2WithEffect == null || _getTile2Target == null)
                {
                    StubLogger.Warn("GpuLight.Tile2: failed to compile tile2Target composite delegate; skipped.");
                    return;
                }

                _doDrawTile2SitesPatched = 0;
                harmony.Patch(doDrawNonSolid, transpiler: new HarmonyMethod(typeof(GpuLightingHooks), nameof(DoDrawTilesNonSolidTranspiler)));

                if (_doDrawTile2SitesPatched == 1)
                {
                    _tile2GpuLightReady = true;
                    StubLogger.Info("GpuLight.Tile2: enabled GPU LightMap compositing for tile2Target (non-solid tiles).");
                }
                else
                {
                    StubLogger.Warn($"GpuLight.Tile2: incomplete patch (sites={_doDrawTile2SitesPatched}); staying CPU-lit.");
                }
            }
            catch (Exception ex)
            {
                StubLogger.Warn("GpuLight.Tile2: failed to install; staying CPU-lit: " + ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> DoDrawTilesNonSolidTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            MethodInfo tryDrawTile2 = typeof(GpuLightingHooks).GetMethod(nameof(TryDrawTile2TargetGpuLit), StaticAny);
            var list = new List<CodeInstruction>(instructions);
            int patched = 0;

            for (int i = 0; i < list.Count - 10; i++)
            {
                if (list[i].opcode == OpCodes.Ldsfld && list[i].operand is FieldInfo sbFi && sbFi.Name == "spriteBatch"
                    && list[i + 1].opcode == OpCodes.Ldsfld && list[i + 1].operand is FieldInfo t2Fi && t2Fi.Name == "tile2Target")
                {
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
                        Label afterDraw = ilGen.DefineLabel();
                        list[afterDrawIdx].labels.Add(afterDraw);

                        var callTry = new CodeInstruction(OpCodes.Call, tryDrawTile2);
                        callTry.labels.AddRange(list[i].labels);
                        callTry.blocks.AddRange(list[i].blocks);
                        list[i].labels.Clear();
                        list[i].blocks.Clear();

                        list.Insert(i, new CodeInstruction(OpCodes.Brtrue_S, afterDraw));
                        list.Insert(i, callTry);
                        patched++;
                        break;
                    }
                }
            }

            _doDrawTile2SitesPatched = patched;
            StubLogger.Info($"GpuLight.Tile2: DoDraw_Tiles_NonSolid transpiler patched {patched} site(s).");
            return list;
        }

        private static void InstallWaterGpuLighting(
            Harmony harmony,
            Assembly terrariaAsm,
            Type mainType,
            Type tdType,
            Type lightingType,
            Type wslType)
        {
            try
            {
                FieldInfo waterField = mainType.GetField("waterTarget", StaticAny);
                FieldInfo backWaterField = mainType.GetField("backWaterTarget", StaticAny);
                Type lrType = terrariaAsm.GetType("Terraria.GameContent.Liquid.LiquidRenderer", false);
                if (waterField == null || backWaterField == null || lrType == null)
                {
                    StubLogger.Warn("GpuLight.Water: missing waterTarget/backWaterTarget/LiquidRenderer; skipped.");
                    return;
                }

                foreach (MethodInfo m in lightingType.GetMethods(StaticAny))
                {
                    if (m.Name == "GetCornerColors" && m.GetParameters().Length == 4)
                    {
                        _lightingGetCornerColors = m;
                        break;
                    }
                }
                _vertexColorsType = _lightingGetCornerColors?.GetParameters()[2].ParameterType.GetElementType();
                _vcTopLeft = _vertexColorsType?.GetField("TopLeftColor", InstAny);
                _vcTopRight = _vertexColorsType?.GetField("TopRightColor", InstAny);
                _vcBottomLeft = _vertexColorsType?.GetField("BottomLeftColor", InstAny);
                _vcBottomRight = _vertexColorsType?.GetField("BottomRightColor", InstAny);
                _colorMultiplyFloat = _colorType?.GetMethod("op_Multiply", StaticAny, null, new[] { _colorType, typeof(float) }, null);

                MethodInfo drawNormal = lrType.GetMethod("DrawNormalLiquids", InstAny);
                MethodInfo drawBehindTile = tdType.GetMethod("DrawTile_LiquidBehindTile", InstAny);
                MethodInfo doDraw = mainType.GetMethod("DoDraw", InstAny);

                if (_lightingGetCornerColors == null || _vertexColorsType == null
                    || _vcTopLeft == null || _vcTopRight == null || _vcBottomLeft == null || _vcBottomRight == null
                    || _colorMultiplyFloat == null || drawNormal == null || drawBehindTile == null || doDraw == null)
                {
                    StubLogger.Warn("GpuLight.Water: missing GetCornerColors/VertexColors/draw methods; skipped.");
                    return;
                }

                _drawWaterWithEffect = GpuLightingDelegates.BuildDrawLayerTargetWithEffect(mainType, wslType, "waterTarget");
                _drawBackWaterWithEffect = GpuLightingDelegates.BuildDrawLayerTargetWithEffect(mainType, wslType, "backWaterTarget");
                _getWaterTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(waterField);
                _getBackWaterTarget = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(backWaterField);

                if (_drawWaterWithEffect == null || _drawBackWaterWithEffect == null
                    || _getWaterTarget == null || _getBackWaterTarget == null)
                {
                    StubLogger.Warn("GpuLight.Water: failed to compile water composite delegates; skipped.");
                    return;
                }

                _cornerColorsSitesPatched = 0;
                _doDrawWaterSitesPatched = 0;

                harmony.Patch(drawNormal, transpiler: new HarmonyMethod(typeof(GpuLightingHooks), nameof(DrawNormalLiquidsTranspiler)));
                harmony.Patch(drawBehindTile, transpiler: new HarmonyMethod(typeof(GpuLightingHooks), nameof(DrawTileLiquidBehindTranspiler)));
                harmony.Patch(doDraw, transpiler: new HarmonyMethod(typeof(GpuLightingHooks), nameof(DoDrawWaterTargetsTranspiler)));

                if (_doDrawWaterSitesPatched == 2 && _cornerColorsSitesPatched >= 2)
                {
                    _waterGpuLightReady = true;
                    StubLogger.Info($"GpuLight.Water: enabled GPU LightMap compositing for waterTarget + backWaterTarget (cornerSites={_cornerColorsSitesPatched}, drawSites={_doDrawWaterSitesPatched}).");
                }
                else
                {
                    StubLogger.Warn($"GpuLight.Water: incomplete patch (cornerSites={_cornerColorsSitesPatched}, drawSites={_doDrawWaterSitesPatched}); staying CPU-lit.");
                }
            }
            catch (Exception ex)
            {
                StubLogger.Warn("GpuLight.Water: failed to install; staying CPU-lit: " + ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> DrawNormalLiquidsTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
            => ReplaceGetCornerColorsCalls(instructions, ilGen, "DrawNormalLiquids");

        private static IEnumerable<CodeInstruction> DrawTileLiquidBehindTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
            => ReplaceGetCornerColorsCalls(instructions, ilGen, "DrawTile_LiquidBehindTile");

        private static IEnumerable<CodeInstruction> ReplaceGetCornerColorsCalls(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen, string tag)
        {
            MethodInfo isAlbedoGetter = typeof(GpuLightingHooks).GetProperty(nameof(IsRenderingAlbedo), StaticAny).GetGetMethod(true);
            LocalBuilder locScale = ilGen.DeclareLocal(typeof(float));
            LocalBuilder locAddr = ilGen.DeclareLocal(_vertexColorsType.MakeByRefType());
            LocalBuilder locColor = ilGen.DeclareLocal(_colorType);

            var list = new List<CodeInstruction>();
            int patched = 0;

            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Call && Equals(ins.operand, _lightingGetCornerColors))
                {
                    Label callOrigLabel = ilGen.DefineLabel();
                    Label doneLabel = ilGen.DefineLabel();

                    var check = new CodeInstruction(OpCodes.Call, isAlbedoGetter);
                    check.labels.AddRange(ins.labels);
                    ins.labels.Clear();

                    list.Add(check);
                    list.Add(new CodeInstruction(OpCodes.Brfalse, callOrigLabel));
                    // Stack: centerX (int), centerY (int), &vertices (VertexColors&), scale (float)
                    list.Add(new CodeInstruction(OpCodes.Stloc, locScale));
                    list.Add(new CodeInstruction(OpCodes.Stloc, locAddr));
                    list.Add(new CodeInstruction(OpCodes.Pop)); // pop centerY
                    list.Add(new CodeInstruction(OpCodes.Pop)); // pop centerX
                    list.Add(new CodeInstruction(OpCodes.Call, _colorWhiteGetter));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locScale));
                    list.Add(new CodeInstruction(OpCodes.Call, _colorMultiplyFloat));
                    list.Add(new CodeInstruction(OpCodes.Stloc, locColor));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locAddr));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locColor));
                    list.Add(new CodeInstruction(OpCodes.Stfld, _vcTopLeft));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locAddr));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locColor));
                    list.Add(new CodeInstruction(OpCodes.Stfld, _vcTopRight));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locAddr));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locColor));
                    list.Add(new CodeInstruction(OpCodes.Stfld, _vcBottomLeft));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locAddr));
                    list.Add(new CodeInstruction(OpCodes.Ldloc, locColor));
                    list.Add(new CodeInstruction(OpCodes.Stfld, _vcBottomRight));
                    list.Add(new CodeInstruction(OpCodes.Br, doneLabel));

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

            _cornerColorsSitesPatched += patched;
            StubLogger.Info($"GpuLight.Water: {tag} GetCornerColors transpiler patched {patched} call(s).");
            return list;
        }

        private static IEnumerable<CodeInstruction> DoDrawWaterTargetsTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            MethodInfo tryDrawWater = typeof(GpuLightingHooks).GetMethod(nameof(TryDrawWaterTargetGpuLit), StaticAny);
            var list = new List<CodeInstruction>(instructions);
            int patched = 0;

            for (int i = 0; i < list.Count - 10; i++)
            {
                if (list[i].opcode == OpCodes.Ldsfld && list[i].operand is FieldInfo sbFi && sbFi.Name == "spriteBatch"
                    && list[i + 1].opcode == OpCodes.Ldsfld && list[i + 1].operand is FieldInfo wtFi
                    && (wtFi.Name == "waterTarget" || wtFi.Name == "backWaterTarget"))
                {
                    bool isBackWater = wtFi.Name == "backWaterTarget";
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
                        Label afterWaterDraw = ilGen.DefineLabel();
                        list[afterDrawIdx].labels.Add(afterWaterDraw);

                        var loadFlag = new CodeInstruction(isBackWater ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                        loadFlag.labels.AddRange(list[i].labels);
                        loadFlag.blocks.AddRange(list[i].blocks);
                        list[i].labels.Clear();
                        list[i].blocks.Clear();

                        list.Insert(i, new CodeInstruction(OpCodes.Brtrue, afterWaterDraw));
                        list.Insert(i, new CodeInstruction(OpCodes.Call, tryDrawWater));
                        list.Insert(i, loadFlag);
                        patched++;
                        i += 3;
                    }
                }
            }

            _doDrawWaterSitesPatched = patched;
            StubLogger.Info($"GpuLight.Water: DoDraw transpiler patched {patched} site(s).");
            return list;
        }
    }
}
