using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Optimizes LiquidRenderer.PrepareDraw (5.4 KB, 5-pass tile scan) and TileDrawing.DrawLiquidBehindTiles:
    /// 1. Tight liquid bounding-box shrinking (when Main.WaveQuality == 0): scans Main.tile[x,y].liquid
    ///    via a zero-allocation compiled IL delegate and shrinks LiquidRenderer._drawArea to only the
    ///    padded bounding box containing actual liquid tiles, cutting PrepareDraw, DrawNormalLiquids,
    ///    DrawShimmer, and DrawLiquidBehindTiles proportionally.
    /// 2. HasFullWater guard: ensures tiles inside the viewport but outside the tight box accurately
    ///    return false instead of reading out-of-bounds _drawCache indices.
    /// 3. PrepareDraw deduplication: skips redundant InternalPrepareDraw when the prepared rectangle,
    ///    animation frame, and liquid simulation state are unchanged.
    /// </summary>
    internal static class WaterOptimizationHooks
    {
        private const int LiquidPadTiles = 4;

        private delegate bool ScanLiquidBoundsDelegate(
            int x0, int y0, int w, int h,
            out int minX, out int maxX, out int minY, out int maxY);

        private static bool _installed;
        public static bool Installed => _installed;

        private static ScanLiquidBoundsDelegate _scanBounds;
        private static Func<int> _getWaveQuality;
        private static Func<uint> _getUpdateCount;
        private static Func<int> _getNumLiquid;
        private static Func<object> _getLrInstance;
        private static Func<object, int> _getAnimFrame;
        private static FieldInfo _rectXField, _rectYField, _rectWField, _rectHField;

        private static bool _hasTightRect;
        private static int _fullX, _fullY, _fullW, _fullH;
        private static int _tightX, _tightY, _tightW, _tightH;

        private static bool _hasPreparedCache;
        private static int _lastPrepX, _lastPrepY, _lastPrepW, _lastPrepH;
        private static uint _lastPrepTick;
        private static int _lastPrepAnimFrame;

        private static bool _inLiquidBehindTiles;
        private static bool _scrollStripActive;
        private static int _stripX0, _stripX1, _stripY0, _stripY1;

        public static long PrepareCalls;
        public static long PrepareDedupHits;
        public static long TotalFullTiles;
        public static long TotalTightTiles;
        public static long BehindClamps;

        public static bool HasActiveLiquidFlow => _getNumLiquid != null && _getNumLiquid() > 0;
        public static int WaveQuality => _getWaveQuality != null ? _getWaveQuality() : -1;
        public static int CurrentAnimationFrame => (_getLrInstance != null && _getAnimFrame != null) ? ReadAnimFrameSafe() : -1;

        public static void SetScrollStrip(int x0, int x1, int y0, int y1)
        {
            _stripX0 = x0;
            _stripX1 = x1;
            _stripY0 = y0;
            _stripY1 = y1;
            _scrollStripActive = true;
        }

        public static void ClearScrollStrip() => _scrollStripActive = false;

        public static bool HasLiquidInRect(int x0, int y0, int w, int h)
        {
            if (w <= 0 || h <= 0) return false;
            if (_scanBounds == null) return true;
            return _scanBounds(x0, y0, w, h, out _, out _, out _, out _);
        }

        public static void Reset()
        {
            _hasTightRect = false;
            _hasPreparedCache = false;
            _inLiquidBehindTiles = false;
            _scrollStripActive = false;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (_installed || harmony == null || terrariaAsm == null) return;

            try
            {
                const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                Type lrType = terrariaAsm.GetType("Terraria.GameContent.Liquid.LiquidRenderer", false);
                Type tdType = terrariaAsm.GetType("Terraria.GameContent.Drawing.TileDrawing", false);
                Type liquidType = terrariaAsm.GetType("Terraria.Liquid", false);
                if (mainType == null || lrType == null)
                {
                    StubLogger.Warn("WaterOpt: Terraria.Main or LiquidRenderer not found; skipped.");
                    return;
                }

                MethodInfo prepareDraw = null;
                foreach (MethodInfo m in lrType.GetMethods(InstAny))
                {
                    if (m.Name == "PrepareDraw" && m.GetParameters().Length == 1)
                    {
                        prepareDraw = m;
                        break;
                    }
                }
                MethodInfo hasFullWater = lrType.GetMethod("HasFullWater", InstAny, null, new[] { typeof(int), typeof(int) }, null);
                if (prepareDraw == null || hasFullWater == null)
                {
                    StubLogger.Warn("WaterOpt: PrepareDraw or HasFullWater not found; skipped.");
                    return;
                }

                Type rectType = prepareDraw.GetParameters()[0].ParameterType;
                _rectXField = rectType.GetField("X", InstAny);
                _rectYField = rectType.GetField("Y", InstAny);
                _rectWField = rectType.GetField("Width", InstAny);
                _rectHField = rectType.GetField("Height", InstAny);
                if (_rectXField == null || _rectYField == null || _rectWField == null || _rectHField == null)
                {
                    StubLogger.Warn("WaterOpt: Rectangle fields not found; skipped.");
                    return;
                }

                _scanBounds = BuildScanLiquidBounds(mainType);
                _getWaveQuality = RenderTargetSliceDelegates.BuildStaticFieldGetter<int>(mainType.GetField("WaveQuality", StaticAny));
                _getUpdateCount = BuildUpdateCountGetter(mainType);
                _getNumLiquid = RenderTargetSliceDelegates.BuildStaticFieldGetter<int>(liquidType?.GetField("numLiquid", StaticAny));
                _getLrInstance = RenderTargetSliceDelegates.BuildStaticFieldGetter<object>(lrType.GetField("Instance", StaticAny));
                FieldInfo animField = lrType.GetField("_animationFrame", InstAny);
                if (animField != null)
                {
                    _getAnimFrame = BuildInstanceIntGetter(lrType, animField);
                }

                if (_scanBounds == null)
                {
                    StubLogger.Warn("WaterOpt: failed to compile liquid bounds scanner; skipped.");
                    return;
                }

                harmony.Patch(
                    prepareDraw,
                    transpiler: new HarmonyMethod(typeof(WaterOptimizationHooks), nameof(PrepareDrawTranspiler)));

                harmony.Patch(
                    hasFullWater,
                    prefix: new HarmonyMethod(typeof(WaterOptimizationHooks), nameof(HasFullWaterPrefix)));

                MethodInfo drawBehind = tdType?.GetMethod("DrawLiquidBehindTiles", InstAny, null, new[] { typeof(int) }, null)
                    ?? tdType?.GetMethod("DrawLiquidBehindTiles", InstAny, null, Type.EmptyTypes, null);
                if (drawBehind != null)
                {
                    harmony.Patch(
                        drawBehind,
                        prefix: new HarmonyMethod(typeof(WaterOptimizationHooks), nameof(BeginLiquidBehindTiles)),
                        finalizer: new HarmonyMethod(typeof(WaterOptimizationHooks), nameof(EndLiquidBehindTiles)));
                }

                _installed = true;
                StubLogger.Info($"WaterOpt: installed LiquidRenderer tight-bounds + PrepareDraw dedup (waveGuard={_getWaveQuality != null}, behindClamp={drawBehind != null}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("WaterOpt: failed to install hooks: " + ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> PrepareDrawTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo hook = typeof(WaterOptimizationHooks).GetMethod(
                nameof(BeforePrepareDraw),
                BindingFlags.Static | BindingFlags.NonPublic);

            Label skipRet = il.DefineLabel();
            var prefix = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldflda, _rectXField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldflda, _rectYField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldflda, _rectWField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldflda, _rectHField),
                new CodeInstruction(OpCodes.Call, hook),
                new CodeInstruction(OpCodes.Brfalse, skipRet)
            };

            code.InsertRange(0, prefix);
            var retInstr = new CodeInstruction(OpCodes.Ret);
            retInstr.labels.Add(skipRet);
            code.Add(retInstr);
            return code;
        }

        private static bool BeforePrepareDraw(ref int x, ref int y, ref int w, ref int h)
        {
            PrepareCalls++;
            int fullX = x, fullY = y, fullW = w, fullH = h;
            if (fullW > 0 && fullH > 0)
            {
                TotalFullTiles += (long)fullW * fullH;
            }

            // Only shrink _drawArea dimensions when WaveQuality == 0 so SetWaveMaskData
            // never recreates its GPU Texture2D due to changing width/height.
            bool canShrink = _getWaveQuality != null && _getWaveQuality() == 0;
            if (_scrollStripActive && canShrink && fullW > 0 && fullH > 0)
            {
                int ix0 = Math.Max(fullX, _stripX0);
                int iy0 = Math.Max(fullY, _stripY0);
                int ix1 = Math.Min(fullX + fullW, _stripX1);
                int iy1 = Math.Min(fullY + fullH, _stripY1);
                int sw = ix1 > ix0 ? ix1 - ix0 : 0;
                int sh = iy1 > iy0 ? iy1 - iy0 : 0;

                if (sw > 0 && sh > 0 && _scanBounds != null)
                {
                    bool found = _scanBounds(ix0, iy0, sw, sh, out int minX, out int maxX, out int minY, out int maxY);
                    if (found && LiquidBoundsMath.ComputeTightRect(
                        ix0, iy0, sw, sh, true, minX, maxX, minY, maxY, LiquidPadTiles,
                        out int tx, out int ty, out int tw, out int th))
                    {
                        x = tx;
                        y = ty;
                        w = tw;
                        h = th;
                    }
                    else
                    {
                        x = ix0;
                        y = iy0;
                        w = 0;
                        h = 0;
                    }
                }
                else
                {
                    x = ix0;
                    y = iy0;
                    w = 0;
                    h = 0;
                }

                _fullX = fullX; _fullY = fullY; _fullW = fullW; _fullH = fullH;
                _tightX = x; _tightY = y; _tightW = w; _tightH = h;
                _hasTightRect = true;
            }
            else if (canShrink && fullW > 0 && fullH > 0 && _scanBounds != null)
            {
                bool found = _scanBounds(fullX, fullY, fullW, fullH, out int minX, out int maxX, out int minY, out int maxY);
                if (found && LiquidBoundsMath.ComputeTightRect(
                    fullX, fullY, fullW, fullH, true, minX, maxX, minY, maxY, LiquidPadTiles,
                    out int tx, out int ty, out int tw, out int th))
                {
                    x = tx;
                    y = ty;
                    w = tw;
                    h = th;
                    _fullX = fullX; _fullY = fullY; _fullW = fullW; _fullH = fullH;
                    _tightX = tx; _tightY = ty; _tightW = tw; _tightH = th;
                    _hasTightRect = true;
                }
                else
                {
                    _hasTightRect = false;
                }
            }
            else
            {
                _hasTightRect = false;
            }

            if (w > 0 && h > 0)
            {
                TotalTightTiles += (long)w * h;
            }

            // Deduplicate PrepareDraw when the prepared rectangle, animation frame, and liquid state are unchanged.
            uint curTick = _getUpdateCount != null ? _getUpdateCount() : 0u;
            int curAnim = (_getLrInstance != null && _getAnimFrame != null)
                ? ReadAnimFrameSafe()
                : -1;

            if (_hasPreparedCache
                && _lastPrepX == x && _lastPrepY == y && _lastPrepW == w && _lastPrepH == h
                && _lastPrepAnimFrame == curAnim)
            {
                uint dt = curTick - _lastPrepTick;
                bool staticLiquid = _getNumLiquid != null && _getNumLiquid() == 0;
                if (dt == 0u || (dt <= 2u && staticLiquid))
                {
                    PrepareDedupHits++;
                    return false;
                }
            }

            _hasPreparedCache = true;
            _lastPrepX = x; _lastPrepY = y; _lastPrepW = w; _lastPrepH = h;
            _lastPrepTick = curTick;
            _lastPrepAnimFrame = curAnim;
            return true;
        }

        private static int ReadAnimFrameSafe()
        {
            object lr = _getLrInstance();
            return lr != null ? _getAnimFrame(lr) : -1;
        }

        private static bool HasFullWaterPrefix(int x, int y, ref bool __result)
        {
            if (_hasTightRect && LiquidBoundsMath.IsKnownDryOutsideTightBox(
                x, y, _fullX, _fullY, _fullW, _fullH, _tightX, _tightY, _tightW, _tightH))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static void BeginLiquidBehindTiles() => _inLiquidBehindTiles = true;
        private static Exception EndLiquidBehindTiles(Exception __exception) { _inLiquidBehindTiles = false; return __exception; }

        /// <summary>
        /// Called from RenderTargetPacerHooks.GetScreenDrawAreaPostfix when TileDrawing.DrawLiquidBehindTiles
        /// queries the screen tile bounds; clamps to the known tight liquid bounding box.
        /// </summary>
        public static bool ApplyLiquidBehindBounds(ref int firstTileX, ref int lastTileX, ref int firstTileY, ref int lastTileY)
        {
            if (!_inLiquidBehindTiles) return false;

            if (_scrollStripActive)
            {
                int sx0 = _stripX0;
                int sx1 = _stripX1;
                int sy0 = _stripY0;
                int sy1 = _stripY1;

                if (_hasTightRect && _tightW > 0 && _tightH > 0)
                {
                    int bx0 = _tightX - 1;
                    int bx1 = _tightX + _tightW + 1;
                    int by0 = _tightY - 1;
                    int by1 = _tightY + _tightH + 1;
                    if (bx0 > sx0) sx0 = bx0;
                    if (bx1 < sx1) sx1 = bx1;
                    if (by0 > sy0) sy0 = by0;
                    if (by1 < sy1) sy1 = by1;
                }

                if (sx0 > firstTileX) firstTileX = sx0;
                if (sx1 < lastTileX) lastTileX = sx1;
                if (sy0 > firstTileY) firstTileY = sy0;
                if (sy1 < lastTileY) lastTileY = sy1;

                if (firstTileX > lastTileX) lastTileX = firstTileX;
                if (firstTileY > lastTileY) lastTileY = firstTileY;

                BehindClamps++;
                return true;
            }

            if (!_hasTightRect) return false;

            int tx0 = _tightX;
            int tx1 = _tightX + _tightW;
            int ty0 = _tightY;
            int ty1 = _tightY + _tightH;

            if (tx0 > firstTileX) firstTileX = tx0;
            if (tx1 < lastTileX) lastTileX = tx1;
            if (ty0 > firstTileY) firstTileY = ty0;
            if (ty1 < lastTileY) lastTileY = ty1;

            if (firstTileX > lastTileX) lastTileX = firstTileX;
            if (firstTileY > lastTileY) lastTileY = firstTileY;

            BehindClamps++;
            return true;
        }

        private static ScanLiquidBoundsDelegate BuildScanLiquidBounds(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo tileField = mainType.GetField("tile", StaticAny);
            FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
            FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
            MethodInfo arrGet = tileField?.FieldType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
            Type tileType = arrGet?.ReturnType;
            FieldInfo liquidField = tileType?.GetField("liquid", InstAny);
            if (tileField == null || maxXField == null || maxYField == null || arrGet == null || tileType == null || liquidField == null)
                return null;

            // bool Scan(int x0, int y0, int w, int h, out int minX, out int maxX, out int minY, out int maxY)
            var dm = new DynamicMethod(
                "WaterOpt_ScanLiquidBounds",
                typeof(bool),
                new[]
                {
                    typeof(int), typeof(int), typeof(int), typeof(int),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType()
                },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locTiles = il.DeclareLocal(tileField.FieldType);
            LocalBuilder locX0 = il.DeclareLocal(typeof(int));
            LocalBuilder locX1 = il.DeclareLocal(typeof(int));
            LocalBuilder locY0 = il.DeclareLocal(typeof(int));
            LocalBuilder locY1 = il.DeclareLocal(typeof(int));
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locY = il.DeclareLocal(typeof(int));
            LocalBuilder locMinX = il.DeclareLocal(typeof(int));
            LocalBuilder locMaxX = il.DeclareLocal(typeof(int));
            LocalBuilder locMinY = il.DeclareLocal(typeof(int));
            LocalBuilder locMaxY = il.DeclareLocal(typeof(int));
            LocalBuilder locFound = il.DeclareLocal(typeof(bool));
            LocalBuilder locTile = il.DeclareLocal(tileType);
            LocalBuilder locMax = il.DeclareLocal(typeof(int));

            Label done = il.DefineLabel();
            Label x0Ok = il.DefineLabel(), x1Ok = il.DefineLabel(), y0Ok = il.DefineLabel(), y1Ok = il.DefineLabel();
            Label loopXCond = il.DefineLabel(), loopXBody = il.DefineLabel(), loopXNext = il.DefineLabel();
            Label loopYCond = il.DefineLabel(), loopYBody = il.DefineLabel(), loopYNext = il.DefineLabel();
            Label notFirst = il.DefineLabel(), skipMinY = il.DefineLabel(), skipMaxY = il.DefineLabel();

            // Initialize min/max/found
            il.Emit(OpCodes.Ldc_I4, int.MaxValue); il.Emit(OpCodes.Stloc, locMinX);
            il.Emit(OpCodes.Ldc_I4, int.MinValue); il.Emit(OpCodes.Stloc, locMaxX);
            il.Emit(OpCodes.Ldc_I4, int.MaxValue); il.Emit(OpCodes.Stloc, locMinY);
            il.Emit(OpCodes.Ldc_I4, int.MinValue); il.Emit(OpCodes.Stloc, locMaxY);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locFound);

            il.Emit(OpCodes.Ldsfld, tileField);
            il.Emit(OpCodes.Stloc, locTiles);
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Brfalse, done);

            // Clamp x0 = max(0, arg0), x1 = min(maxTilesX - 1, arg0 + arg2 - 1)
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, locX0);
            il.Emit(OpCodes.Ldloc, locX0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Bge_S, x0Ok);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locX0);
            il.MarkLabel(x0Ok);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locX1);
            il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locMax);
            il.Emit(OpCodes.Ldloc, locX1); il.Emit(OpCodes.Ldloc, locMax); il.Emit(OpCodes.Ble_S, x1Ok);
            il.Emit(OpCodes.Ldloc, locMax); il.Emit(OpCodes.Stloc, locX1);
            il.MarkLabel(x1Ok);

            // Clamp y0 = max(0, arg1), y1 = min(maxTilesY - 1, arg1 + arg3 - 1)
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stloc, locY0);
            il.Emit(OpCodes.Ldloc, locY0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Bge_S, y0Ok);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locY0);
            il.MarkLabel(y0Ok);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locY1);
            il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locMax);
            il.Emit(OpCodes.Ldloc, locY1); il.Emit(OpCodes.Ldloc, locMax); il.Emit(OpCodes.Ble_S, y1Ok);
            il.Emit(OpCodes.Ldloc, locMax); il.Emit(OpCodes.Stloc, locY1);
            il.MarkLabel(y1Ok);

            // Outer x loop (increasing x, so first hit sets minX and every hit updates maxX)
            il.Emit(OpCodes.Ldloc, locX0); il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Br, loopXCond);

            il.MarkLabel(loopXBody);
            il.Emit(OpCodes.Ldloc, locY0); il.Emit(OpCodes.Stloc, locY);
            il.Emit(OpCodes.Br, loopYCond);

            il.MarkLabel(loopYBody);
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Ldloc, locX);
            il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Callvirt, arrGet);
            il.Emit(OpCodes.Stloc, locTile);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Brfalse_S, loopYNext);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Ldfld, liquidField);
            il.Emit(OpCodes.Brfalse_S, loopYNext);

            // Found liquid at (x, y)
            il.Emit(OpCodes.Ldloc, locFound);
            il.Emit(OpCodes.Brtrue_S, notFirst);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stloc, locFound);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Stloc, locMinX);
            il.MarkLabel(notFirst);

            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Stloc, locMaxX);

            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locMinY); il.Emit(OpCodes.Bge_S, skipMinY);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Stloc, locMinY);
            il.MarkLabel(skipMinY);

            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locMaxY); il.Emit(OpCodes.Ble_S, skipMaxY);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Stloc, locMaxY);
            il.MarkLabel(skipMaxY);

            il.MarkLabel(loopYNext);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);
            il.MarkLabel(loopYCond);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locY1); il.Emit(OpCodes.Ble_S, loopYBody);

            il.MarkLabel(loopXNext);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);
            il.MarkLabel(loopXCond);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locX1); il.Emit(OpCodes.Ble, loopXBody);

            il.MarkLabel(done);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locMinX); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldloc, locMaxX); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldloc, locMinY); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Ldloc, locMaxY); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldloc, locFound);
            il.Emit(OpCodes.Ret);

            return (ScanLiquidBoundsDelegate)dm.CreateDelegate(typeof(ScanLiquidBoundsDelegate));
        }

        private static Func<uint> BuildUpdateCountGetter(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo prop = mainType.GetProperty("GameUpdateCount", StaticAny);
            MethodInfo getter = prop?.GetGetMethod(true);
            if (getter != null && getter.ReturnType == typeof(uint))
            {
                return (Func<uint>)Delegate.CreateDelegate(typeof(Func<uint>), getter);
            }
            FieldInfo field = mainType.GetField("GameUpdateCount", StaticAny);
            if (field != null && field.FieldType == typeof(uint))
            {
                return RenderTargetSliceDelegates.BuildStaticFieldGetter<uint>(field);
            }
            return null;
        }

        private static Func<object, int> BuildInstanceIntGetter(Type owner, FieldInfo field)
        {
            var dm = new DynamicMethod("WaterOpt_Get_" + field.Name, typeof(int), new[] { typeof(object) }, owner, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
        }
    }
}
