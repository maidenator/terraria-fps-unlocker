using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Off-thread liquid draw preparation hooks for Terraria's LiquidRenderer.InternalPrepareDraw.
    /// Integrates downstream of WaterOptimizationHooks (tight liquid bounding-box shrinking and
    /// PrepareDraw deduplication): snapshots the padded liquid rectangle into a pre-allocated flat
    /// buffer via a compiled DynamicMethod on the main thread, runs pure-CPU liquid preparation on
    /// <see cref="AsyncLiquidPrepWorker"/>, and copies matching completed results into
    /// LiquidRenderer._drawCache strictly on the main thread with automatic vanilla fallback whenever
    /// WaveQuality != 0, shimmer is present, the rect exceeds the x86 cell budget, or no exact match is ready.
    /// </summary>
    internal static class AsyncLiquidPrepHooks
    {
        private delegate bool SnapshotLiquidRectDelegate(
            int x0, int y0, int w, int h, LiquidTileCell[] dest);

        private delegate bool ApplyDrawCacheDelegate(
            object renderer, int x, int y, int w, int h, int pad, int animFrame, PreparedLiquidCell[] cells);

        private static bool _installed;
        private static volatile bool _faulted;

        private static AsyncLiquidPrepWorker _worker;
        private static SnapshotLiquidRectDelegate _snapshotRect;
        private static ApplyDrawCacheDelegate _applyDrawCache;
        private static Func<int> _getWaveQuality;
        private static Func<uint> _getUpdateCount;
        private static Func<int> _getNumLiquid;
        private static Func<object, int> _getAnimFrame;
        private static FieldInfo _rectXField;
        private static FieldInfo _rectYField;
        private static FieldInfo _rectWField;
        private static FieldInfo _rectHField;
        private static int _cachePadding = AsyncLiquidPrepWorker.CachePadding;

        private static long _fastPathApplied;
        private static long _guardFallbacks;
        private static long _shimmerFallbacks;
        private static long _waveQualityFallbacks;
        private static long _oversizedFallbacks;

        public static bool Installed => _installed;
        public static bool Faulted => _faulted;
        public static long SnapshotsSubmitted => _worker != null ? _worker.SnapshotsSubmitted : 0;
        public static long ComputationsCompleted => _worker != null ? _worker.ComputationsCompleted : 0;
        public static long CacheHits => _worker != null ? _worker.CacheHits : 0;
        public static long SyncFallbacks => (_worker != null ? _worker.SyncFallbacks : 0) + Interlocked.Read(ref _guardFallbacks);
        public static long FastPathApplied => Interlocked.Read(ref _fastPathApplied);
        public static long ShimmerFallbacks => Interlocked.Read(ref _shimmerFallbacks);
        public static long WaveQualityFallbacks => Interlocked.Read(ref _waveQualityFallbacks);
        public static long OversizedFallbacks => Interlocked.Read(ref _oversizedFallbacks);

        public static string DescribeStats()
        {
            return $"AsyncLiquidPrep: installed={_installed} faulted={_faulted} " +
                   $"submitted={SnapshotsSubmitted} completed={ComputationsCompleted} " +
                   $"hits={CacheHits} applied={FastPathApplied} fallbacks={SyncFallbacks} " +
                   $"(wave={WaveQualityFallbacks} shimmer={ShimmerFallbacks} oversized={OversizedFallbacks})";
        }

        public static void Reset()
        {
            _worker?.Reset();
        }

        public static void Shutdown(int timeoutMs = 200)
        {
            AsyncLiquidPrepWorker worker = Interlocked.Exchange(ref _worker, null);
            if (worker != null)
            {
                try
                {
                    worker.Shutdown(timeoutMs);
                }
                catch
                {
                }
            }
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
                Type liquidType = terrariaAsm.GetType("Terraria.Liquid", false);
                if (mainType == null || lrType == null)
                {
                    StubLogger.Warn("AsyncLiquidPrep: Terraria.Main or LiquidRenderer not found; skipped.");
                    return;
                }

                MethodInfo internalPrepareDraw = null;
                foreach (MethodInfo m in lrType.GetMethods(InstAny))
                {
                    if (m.Name == "InternalPrepareDraw" && m.GetParameters().Length == 1)
                    {
                        internalPrepareDraw = m;
                        break;
                    }
                }
                if (internalPrepareDraw == null)
                {
                    StubLogger.Warn("AsyncLiquidPrep: LiquidRenderer.InternalPrepareDraw not found; skipped.");
                    return;
                }

                Type rectType = internalPrepareDraw.GetParameters()[0].ParameterType;
                _rectXField = rectType.GetField("X", InstAny);
                _rectYField = rectType.GetField("Y", InstAny);
                _rectWField = rectType.GetField("Width", InstAny);
                _rectHField = rectType.GetField("Height", InstAny);
                if (_rectXField == null || _rectYField == null || _rectWField == null || _rectHField == null)
                {
                    StubLogger.Warn("AsyncLiquidPrep: Rectangle fields not found; skipped.");
                    return;
                }

                FieldInfo animField = lrType.GetField("_animationFrame", InstAny);
                FieldInfo drawAreaField = lrType.GetField("_drawArea", InstAny);
                FieldInfo drawCacheField = lrType.GetField("_drawCache", InstAny);
                if (animField == null || drawAreaField == null || drawCacheField == null)
                {
                    StubLogger.Warn("AsyncLiquidPrep: LiquidRenderer cache fields not found; skipped.");
                    return;
                }

                _snapshotRect = BuildSnapshotLiquidRect(mainType);
                if (_snapshotRect == null)
                {
                    StubLogger.Warn("AsyncLiquidPrep: failed to compile liquid tile snapshot delegate; skipped.");
                    return;
                }

                _getWaveQuality = RenderTargetSliceDelegates.BuildStaticFieldGetter<int>(mainType.GetField("WaveQuality", StaticAny));
                _getUpdateCount = BuildUpdateCountGetter(mainType);
                _getNumLiquid = RenderTargetSliceDelegates.BuildStaticFieldGetter<int>(liquidType?.GetField("numLiquid", StaticAny));
                _getAnimFrame = BuildInstanceIntGetter(lrType, animField);
                _applyDrawCache = BuildApplyDrawCache(lrType, rectType, drawAreaField, drawCacheField);

                if (_getWaveQuality == null || _getAnimFrame == null)
                {
                    StubLogger.Warn("AsyncLiquidPrep: WaveQuality or _animationFrame accessor unavailable; skipped.");
                    return;
                }

                int pad = AsyncLiquidPrepWorker.CachePadding;
                try
                {
                    FieldInfo padField = lrType.GetField("CACHE_PADDING", StaticAny);
                    if (padField != null && padField.FieldType == typeof(int))
                    {
                        int v = (int)padField.GetValue(null);
                        if (v >= 0 && v <= 4) pad = v;
                    }
                }
                catch
                {
                }
                _cachePadding = pad;

                float[] defaultOpacities = null;
                try
                {
                    FieldInfo opacityField = lrType.GetField("DEFAULT_OPACITY", StaticAny);
                    if (opacityField != null && opacityField.FieldType == typeof(float[]))
                    {
                        defaultOpacities = opacityField.GetValue(null) as float[];
                    }
                }
                catch
                {
                }

                _worker = new AsyncLiquidPrepWorker(
                    AsyncLiquidPrepWorker.MaxWidth,
                    AsyncLiquidPrepWorker.MaxHeight,
                    AsyncLiquidPrepWorker.MaxCells,
                    defaultOpacities,
                    startImmediately: true);

                harmony.Patch(
                    internalPrepareDraw,
                    transpiler: new HarmonyMethod(typeof(AsyncLiquidPrepHooks), nameof(InternalPrepareDrawTranspiler)));

                _faulted = false;
                _installed = true;
                StubLogger.Info(
                    $"AsyncLiquidPrep: installed off-thread LiquidRenderer.InternalPrepareDraw worker " +
                    $"(pad={_cachePadding}, max={_worker.MaxWidthLimit}x{_worker.MaxHeightLimit}, applyFastPath={_applyDrawCache != null}).");
            }
            catch (Exception ex)
            {
                _faulted = true;
                Shutdown(50);
                StubLogger.Warn("AsyncLiquidPrep: failed to install hooks: " + ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> InternalPrepareDrawTranspiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator il)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo hook = typeof(AsyncLiquidPrepHooks).GetMethod(
                nameof(TryApplyOrSubmitAsync),
                BindingFlags.Static | BindingFlags.NonPublic);

            System.Reflection.Emit.Label runOriginal = il.DefineLabel();
            if (code.Count > 0)
            {
                code[0].labels.Add(runOriginal);
            }

            var prefix = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectXField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectYField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectWField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectHField),
                new CodeInstruction(OpCodes.Call, hook),
                new CodeInstruction(OpCodes.Brfalse, runOriginal),
                new CodeInstruction(OpCodes.Ret)
            };

            code.InsertRange(0, prefix);
            return code;
        }

        /// <summary>
        /// Main-thread entry point injected at the start of LiquidRenderer.InternalPrepareDraw.
        /// Returns true when a matching off-thread result was copied into LiquidRenderer._drawCache
        /// on the main thread (skipping vanilla InternalPrepareDraw); returns false to run vanilla.
        /// </summary>
        private static bool TryApplyOrSubmitAsync(object renderer, int x, int y, int w, int h)
        {
            if (!_installed || _faulted || renderer == null)
            {
                return false;
            }

            AsyncLiquidPrepWorker worker = _worker;
            if (worker == null || worker.IsShutdown)
            {
                return false;
            }

            try
            {
                // When WaveQuality > 0, vanilla InternalPrepareDraw also fills _waveMask for GPU water waves.
                if (_getWaveQuality() != 0)
                {
                    Interlocked.Increment(ref _waveQualityFallbacks);
                    Interlocked.Increment(ref _guardFallbacks);
                    return false;
                }

                if (w <= 0 || h <= 0)
                {
                    return false;
                }

                int pad = _cachePadding;
                int px = x - pad;
                int py = y - pad;
                int pw = w + pad * 2;
                int ph = h + pad * 2;

                if (!worker.CanFitExact(pw, ph))
                {
                    Interlocked.Increment(ref _oversizedFallbacks);
                    Interlocked.Increment(ref _guardFallbacks);
                    return false;
                }

                int animFrame = _getAnimFrame(renderer);
                uint tick = _getUpdateCount != null ? _getUpdateCount() : 0u;
                bool staticLiquid = _getNumLiquid != null && _getNumLiquid() == 0;
                uint maxTickDrift = staticLiquid ? 1u : 0u;

                if (worker.TryBeginConsumeMatching(px, py, pw, ph, animFrame, tick, out PreparedLiquidResult ready, maxTickDrift))
                {
                    bool applied = false;
                    bool hasShimmer = false;
                    uint readyTick = ready.Key.Tick;
                    try
                    {
                        hasShimmer = ready.HasShimmer;
                        if (!hasShimmer && _applyDrawCache != null)
                        {
                            applied = _applyDrawCache(renderer, x, y, w, h, pad, animFrame, ready.Cells);
                        }
                    }
                    finally
                    {
                        worker.EndConsume();
                    }

                    if (applied)
                    {
                        Interlocked.Increment(ref _fastPathApplied);
                        if (readyTick != tick)
                        {
                            SubmitPaddedSnapshot(worker, px, py, pw, ph, animFrame, tick);
                        }
                        return true;
                    }

                    if (hasShimmer)
                    {
                        Interlocked.Increment(ref _shimmerFallbacks);
                        Interlocked.Increment(ref _guardFallbacks);
                    }
                }

                // Queue the padded snapshot for off-thread computation and fall back cleanly to vanilla this call.
                SubmitPaddedSnapshot(worker, px, py, pw, ph, animFrame, tick);
                return false;
            }
            catch (Exception ex)
            {
                _faulted = true;
                StubLogger.Warn("AsyncLiquidPrep: runtime fault; reverting to vanilla InternalPrepareDraw: " + ex.Message);
                return false;
            }
        }

        private static void SubmitPaddedSnapshot(
            AsyncLiquidPrepWorker worker,
            int px, int py, int pw, int ph,
            int animFrame, uint tick)
        {
            if (worker.TryAcquireInputBuffer(pw, ph, out LiquidTileCell[] inputBuf, out int cw, out int ch))
            {
                if (cw == pw && ch == ph && _snapshotRect(px, py, cw, ch, inputBuf))
                {
                    worker.CommitInputBuffer(px, py, cw, ch, animFrame, tick);
                }
            }
        }

        /// <summary>
        /// Converts normalized visible liquid wall fractions into Terraria sprite-sheet source
        /// rectangle coordinates and pixel offset (main-thread helper called by compiled ApplyDrawCache).
        /// </summary>
        private static bool ComputeDrawCoords(
            float visL, float visR, float visT, float visB,
            bool isSurface, int animFrame,
            out int srcX, out int srcY, out int srcW, out int srcH,
            out float offX, out float offY)
        {
            int leftPx = (int)(visL * 16f + 0.5f);
            int rightPx = (int)(visR * 16f + 0.5f);
            int topPx = (int)(visT * 16f + 0.5f);
            int bottomPx = (int)(visB * 16f + 0.5f);

            if (leftPx < 0) leftPx = 0;
            else if (leftPx > 16) leftPx = 16;

            if (rightPx < leftPx) rightPx = leftPx;
            else if (rightPx > 16) rightPx = 16;

            if (topPx < 0) topPx = 0;
            else if (topPx > 16) topPx = 16;

            if (bottomPx < topPx) bottomPx = topPx;
            else if (bottomPx > 16) bottomPx = 16;

            srcW = rightPx - leftPx;
            srcH = bottomPx - topPx;
            if (srcW <= 0 || srcH <= 0)
            {
                srcX = 0;
                srcY = 0;
                offX = 0f;
                offY = 0f;
                return false;
            }

            int frameCol = (animFrame & 15) * 16;
            int frameRow = isSurface ? 0 : 16;
            srcX = frameCol + leftPx;
            srcY = frameRow + topPx;
            offX = leftPx;
            offY = topPx;
            return true;
        }

        private static SnapshotLiquidRectDelegate BuildSnapshotLiquidRect(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo tileField = mainType.GetField("tile", StaticAny);
            FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
            FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
            FieldInfo tileSolidField = mainType.GetField("tileSolid", StaticAny);
            FieldInfo tileSolidTopField = mainType.GetField("tileSolidTop", StaticAny);

            MethodInfo arrGet = tileField?.FieldType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
            Type tileType = arrGet?.ReturnType;
            if (tileField == null || maxXField == null || maxYField == null || arrGet == null || tileType == null || tileType.IsValueType)
            {
                return null;
            }

            FieldInfo liquidField = tileType.GetField("liquid", InstAny);
            FieldInfo typeField = tileType.GetField("type", InstAny);
            FieldInfo wallField = tileType.GetField("wall", InstAny);
            MethodInfo liquidTypeMethod = tileType.GetMethod("liquidType", InstAny, null, Type.EmptyTypes, null);
            MethodInfo activeMethod = tileType.GetMethod("active", InstAny, null, Type.EmptyTypes, null);
            MethodInfo halfBrickMethod = tileType.GetMethod("halfBrick", InstAny, null, Type.EmptyTypes, null);
            MethodInfo slopeMethod = tileType.GetMethod("slope", InstAny, null, Type.EmptyTypes, null);

            if (liquidField == null || typeField == null || wallField == null || liquidTypeMethod == null || activeMethod == null)
            {
                return null;
            }

            if (tileSolidField != null && tileSolidField.FieldType != typeof(bool[])) tileSolidField = null;
            if (tileSolidTopField != null && tileSolidTopField.FieldType != typeof(bool[])) tileSolidTopField = null;

            Type cellType = typeof(LiquidTileCell);
            FieldInfo cellLiquidField = cellType.GetField(nameof(LiquidTileCell.Liquid));
            FieldInfo cellLiquidTypeField = cellType.GetField(nameof(LiquidTileCell.LiquidType));
            FieldInfo cellFlagsField = cellType.GetField(nameof(LiquidTileCell.Flags));

            var dm = new DynamicMethod(
                "AsyncLiquidPrep_SnapshotRect",
                typeof(bool),
                new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(LiquidTileCell[]) },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locTiles = il.DeclareLocal(tileField.FieldType);
            LocalBuilder locSolidArr = il.DeclareLocal(typeof(bool[]));
            LocalBuilder locSolidTopArr = il.DeclareLocal(typeof(bool[]));
            LocalBuilder locMaxX = il.DeclareLocal(typeof(int));
            LocalBuilder locMaxY = il.DeclareLocal(typeof(int));
            LocalBuilder locLx = il.DeclareLocal(typeof(int));
            LocalBuilder locLy = il.DeclareLocal(typeof(int));
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locY = il.DeclareLocal(typeof(int));
            LocalBuilder locIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locTile = il.DeclareLocal(tileType);
            LocalBuilder locFlags = il.DeclareLocal(typeof(int));
            LocalBuilder locTileType = il.DeclareLocal(typeof(int));
            LocalBuilder locCell = il.DeclareLocal(cellType);

            System.Reflection.Emit.Label retFalse = il.DefineLabel();
            System.Reflection.Emit.Label loopXCond = il.DefineLabel();
            System.Reflection.Emit.Label loopXBody = il.DefineLabel();
            System.Reflection.Emit.Label loopYCond = il.DefineLabel();
            System.Reflection.Emit.Label loopYBody = il.DefineLabel();
            System.Reflection.Emit.Label storeCell = il.DefineLabel();
            System.Reflection.Emit.Label skipWall = il.DefineLabel();
            System.Reflection.Emit.Label skipActive = il.DefineLabel();
            System.Reflection.Emit.Label skipSolid = il.DefineLabel();
            System.Reflection.Emit.Label skipHalfBrick = il.DefineLabel();
            System.Reflection.Emit.Label skipSlope = il.DefineLabel();

            // Validate w > 0, h > 0, dest != null, (long)w * h <= dest.Length
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, retFalse);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Brfalse, retFalse);

            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Bgt, retFalse);

            il.Emit(OpCodes.Ldsfld, tileField);
            il.Emit(OpCodes.Stloc, locTiles);
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Brfalse, retFalse);

            if (tileSolidField != null)
            {
                il.Emit(OpCodes.Ldsfld, tileSolidField);
                il.Emit(OpCodes.Stloc, locSolidArr);
            }
            if (tileSolidTopField != null)
            {
                il.Emit(OpCodes.Ldsfld, tileSolidTopField);
                il.Emit(OpCodes.Stloc, locSolidTopArr);
            }

            il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Stloc, locMaxX);
            il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Stloc, locMaxY);

            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locIdx);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locLx);
            il.Emit(OpCodes.Br, loopXCond);

            // Outer column loop (lx = 0 .. w - 1)
            il.MarkLabel(loopXBody);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locLx); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locLy);
            il.Emit(OpCodes.Br, loopYCond);

            // Inner row loop (ly = 0 .. h - 1)
            il.MarkLabel(loopYBody);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locLy); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);

            // Zero locCell
            il.Emit(OpCodes.Ldloca, locCell);
            il.Emit(OpCodes.Initobj, cellType);

            // World bounds check
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt, storeCell);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locMaxX); il.Emit(OpCodes.Bge, storeCell);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt, storeCell);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locMaxY); il.Emit(OpCodes.Bge, storeCell);

            // locTile = Main.tile[x, y]
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Ldloc, locX);
            il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Callvirt, arrGet);
            il.Emit(OpCodes.Stloc, locTile);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Brfalse, storeCell);

            // locCell.Liquid = locTile.liquid
            il.Emit(OpCodes.Ldloca, locCell);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Ldfld, liquidField);
            il.Emit(OpCodes.Stfld, cellLiquidField);

            // locCell.LiquidType = locTile.liquidType()
            il.Emit(OpCodes.Ldloca, locCell);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Callvirt, liquidTypeMethod);
            il.Emit(OpCodes.Stfld, cellLiquidTypeField);

            // locFlags = 0
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locFlags);

            // Wall flag
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Ldfld, wallField);
            il.Emit(OpCodes.Brfalse, skipWall);
            il.Emit(OpCodes.Ldloc, locFlags);
            il.Emit(OpCodes.Ldc_I4, (int)LiquidTileCell.FlagHasWall);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, locFlags);
            il.MarkLabel(skipWall);

            // Active + solid/halfBrick/slope flags
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Callvirt, activeMethod);
            il.Emit(OpCodes.Brfalse, skipActive);

            il.Emit(OpCodes.Ldloc, locFlags);
            il.Emit(OpCodes.Ldc_I4, (int)LiquidTileCell.FlagActive);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, locFlags);

            if (tileSolidField != null)
            {
                il.Emit(OpCodes.Ldloc, locSolidArr);
                il.Emit(OpCodes.Brfalse, skipSolid);

                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Ldfld, typeField);
                il.Emit(OpCodes.Stloc, locTileType);

                il.Emit(OpCodes.Ldloc, locTileType);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Blt, skipSolid);

                il.Emit(OpCodes.Ldloc, locTileType);
                il.Emit(OpCodes.Ldloc, locSolidArr);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Bge, skipSolid);

                il.Emit(OpCodes.Ldloc, locSolidArr);
                il.Emit(OpCodes.Ldloc, locTileType);
                il.Emit(OpCodes.Ldelem_U1);
                il.Emit(OpCodes.Brfalse, skipSolid);

                if (tileSolidTopField != null)
                {
                    System.Reflection.Emit.Label notSolidTop = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, locSolidTopArr);
                    il.Emit(OpCodes.Brfalse, notSolidTop);
                    il.Emit(OpCodes.Ldloc, locTileType);
                    il.Emit(OpCodes.Ldloc, locSolidTopArr);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Bge, notSolidTop);
                    il.Emit(OpCodes.Ldloc, locSolidTopArr);
                    il.Emit(OpCodes.Ldloc, locTileType);
                    il.Emit(OpCodes.Ldelem_U1);
                    il.Emit(OpCodes.Brtrue, skipSolid);
                    il.MarkLabel(notSolidTop);
                }

                il.Emit(OpCodes.Ldloc, locFlags);
                il.Emit(OpCodes.Ldc_I4, (int)LiquidTileCell.FlagSolid);
                il.Emit(OpCodes.Or);
                il.Emit(OpCodes.Stloc, locFlags);
                il.MarkLabel(skipSolid);
            }

            if (halfBrickMethod != null)
            {
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Callvirt, halfBrickMethod);
                il.Emit(OpCodes.Brfalse, skipHalfBrick);
                il.Emit(OpCodes.Ldloc, locFlags);
                il.Emit(OpCodes.Ldc_I4, (int)LiquidTileCell.FlagHalfBrick);
                il.Emit(OpCodes.Or);
                il.Emit(OpCodes.Stloc, locFlags);
                il.MarkLabel(skipHalfBrick);
            }

            if (slopeMethod != null)
            {
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Callvirt, slopeMethod);
                il.Emit(OpCodes.Brfalse, skipSlope);
                il.Emit(OpCodes.Ldloc, locFlags);
                il.Emit(OpCodes.Ldc_I4, (int)LiquidTileCell.FlagSlope);
                il.Emit(OpCodes.Or);
                il.Emit(OpCodes.Stloc, locFlags);
                il.MarkLabel(skipSlope);
            }

            il.MarkLabel(skipActive);

            // locCell.Flags = (byte)locFlags
            il.Emit(OpCodes.Ldloca, locCell);
            il.Emit(OpCodes.Ldloc, locFlags);
            il.Emit(OpCodes.Conv_U1);
            il.Emit(OpCodes.Stfld, cellFlagsField);

            // dest[locIdx] = locCell
            il.MarkLabel(storeCell);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldloc, locIdx);
            il.Emit(OpCodes.Ldloc, locCell);
            il.Emit(OpCodes.Stelem, cellType);

            il.Emit(OpCodes.Ldloc, locIdx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locIdx);
            il.Emit(OpCodes.Ldloc, locLy); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locLy);
            il.MarkLabel(loopYCond);
            il.Emit(OpCodes.Ldloc, locLy); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Blt, loopYBody);

            il.Emit(OpCodes.Ldloc, locLx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locLx);
            il.MarkLabel(loopXCond);
            il.Emit(OpCodes.Ldloc, locLx); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Blt, loopXBody);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (SnapshotLiquidRectDelegate)dm.CreateDelegate(typeof(SnapshotLiquidRectDelegate));
        }

        private static ApplyDrawCacheDelegate BuildApplyDrawCache(
            Type lrType,
            Type rectType,
            FieldInfo drawAreaField,
            FieldInfo drawCacheField)
        {
            const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            Type cacheArrayType = drawCacheField.FieldType;
            if (!cacheArrayType.IsArray) return null;

            Type cacheElemType = cacheArrayType.GetElementType();
            if (cacheElemType == null || !cacheElemType.IsValueType) return null;

            FieldInfo dcSourceRect = cacheElemType.GetField("SourceRectangle", InstAny);
            FieldInfo dcOffset = cacheElemType.GetField("LiquidOffset", InstAny);
            FieldInfo dcIsVisible = cacheElemType.GetField("IsVisible", InstAny);
            FieldInfo dcIsSurface = cacheElemType.GetField("IsSurfaceLiquid", InstAny);
            FieldInfo dcType = cacheElemType.GetField("Type", InstAny);
            FieldInfo dcOpacity = cacheElemType.GetField("Opacity", InstAny);
            FieldInfo dcHasWall = cacheElemType.GetField("HasWall", InstAny);

            if (dcSourceRect == null || dcOffset == null || dcIsVisible == null
                || dcIsSurface == null || dcType == null || dcOpacity == null || dcHasWall == null)
            {
                return null;
            }

            if (dcSourceRect.FieldType != rectType || dcIsVisible.FieldType != typeof(bool)
                || dcIsSurface.FieldType != typeof(bool) || dcType.FieldType != typeof(byte)
                || dcOpacity.FieldType != typeof(float) || dcHasWall.FieldType != typeof(bool))
            {
                return null;
            }

            ConstructorInfo rectCtor = rectType.GetConstructor(new[] { typeof(int), typeof(int), typeof(int), typeof(int) });
            ConstructorInfo vec2Ctor = dcOffset.FieldType.GetConstructor(new[] { typeof(float), typeof(float) });
            MethodInfo coordsHelper = typeof(AsyncLiquidPrepHooks).GetMethod(
                nameof(ComputeDrawCoords),
                BindingFlags.Static | BindingFlags.NonPublic);

            if (rectCtor == null || vec2Ctor == null || coordsHelper == null)
            {
                return null;
            }

            Type prepCellType = typeof(PreparedLiquidCell);
            FieldInfo pcVisible = prepCellType.GetField(nameof(PreparedLiquidCell.IsVisible));
            FieldInfo pcSurface = prepCellType.GetField(nameof(PreparedLiquidCell.IsSurfaceLiquid));
            FieldInfo pcType = prepCellType.GetField(nameof(PreparedLiquidCell.Type));
            FieldInfo pcOpacity = prepCellType.GetField(nameof(PreparedLiquidCell.Opacity));
            FieldInfo pcHasWall = prepCellType.GetField(nameof(PreparedLiquidCell.HasWall));
            FieldInfo pcVisL = prepCellType.GetField(nameof(PreparedLiquidCell.VisibleLeftWall));
            FieldInfo pcVisR = prepCellType.GetField(nameof(PreparedLiquidCell.VisibleRightWall));
            FieldInfo pcVisT = prepCellType.GetField(nameof(PreparedLiquidCell.VisibleTopWall));
            FieldInfo pcVisB = prepCellType.GetField(nameof(PreparedLiquidCell.VisibleBottomWall));

            // bool ApplyDrawCache(object renderer, int x, int y, int w, int h, int pad, int animFrame, PreparedLiquidCell[] cells)
            var dm = new DynamicMethod(
                "AsyncLiquidPrep_ApplyDrawCache",
                typeof(bool),
                new[]
                {
                    typeof(object), typeof(int), typeof(int), typeof(int),
                    typeof(int), typeof(int), typeof(int), typeof(PreparedLiquidCell[])
                },
                lrType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locLr = il.DeclareLocal(lrType);
            LocalBuilder locCache = il.DeclareLocal(cacheArrayType);
            LocalBuilder locNeeded = il.DeclareLocal(typeof(int));
            LocalBuilder locPadW = il.DeclareLocal(typeof(int));
            LocalBuilder locPadH = il.DeclareLocal(typeof(int));
            LocalBuilder locLx = il.DeclareLocal(typeof(int));
            LocalBuilder locLy = il.DeclareLocal(typeof(int));
            LocalBuilder locSrcCol = il.DeclareLocal(typeof(int));
            LocalBuilder locDstIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locSrc = il.DeclareLocal(prepCellType);
            LocalBuilder locDst = il.DeclareLocal(cacheElemType);
            LocalBuilder locSrcX = il.DeclareLocal(typeof(int));
            LocalBuilder locSrcY = il.DeclareLocal(typeof(int));
            LocalBuilder locSrcW = il.DeclareLocal(typeof(int));
            LocalBuilder locSrcH = il.DeclareLocal(typeof(int));
            LocalBuilder locOffX = il.DeclareLocal(typeof(float));
            LocalBuilder locOffY = il.DeclareLocal(typeof(float));

            System.Reflection.Emit.Label retFalse = il.DefineLabel();
            System.Reflection.Emit.Label cacheReady = il.DefineLabel();
            System.Reflection.Emit.Label loopXCond = il.DefineLabel();
            System.Reflection.Emit.Label loopXBody = il.DefineLabel();
            System.Reflection.Emit.Label loopYCond = il.DefineLabel();
            System.Reflection.Emit.Label loopYBody = il.DefineLabel();
            System.Reflection.Emit.Label writeDst = il.DefineLabel();

            // Basic guards
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, retFalse);

            // padW = w + pad * 2; padH = h + pad * 2; verify (long)padW * padH <= cells.Length
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locPadW);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locPadH);

            il.Emit(OpCodes.Ldloc, locPadW); il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldloc, locPadH); il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Bgt, retFalse);

            // Validate lr._drawCache is initialized BEFORE mutating lr._drawArea
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, lrType); il.Emit(OpCodes.Stloc, locLr);
            il.Emit(OpCodes.Ldloc, locLr); il.Emit(OpCodes.Ldfld, drawCacheField); il.Emit(OpCodes.Stloc, locCache);
            il.Emit(OpCodes.Ldloc, locCache); il.Emit(OpCodes.Brfalse, retFalse);

            // lr._drawArea = new Rectangle(x, y, w, h)
            il.Emit(OpCodes.Ldloc, locLr);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Newobj, rectCtor);
            il.Emit(OpCodes.Stfld, drawAreaField);

            // Ensure lr._drawCache length >= w * h
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locNeeded);
            il.Emit(OpCodes.Ldloc, locCache); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locNeeded);
            il.Emit(OpCodes.Bge, cacheReady);

            il.Emit(OpCodes.Ldloc, locNeeded);
            il.Emit(OpCodes.Newarr, cacheElemType);
            il.Emit(OpCodes.Stloc, locCache);
            il.Emit(OpCodes.Ldloc, locLr);
            il.Emit(OpCodes.Ldloc, locCache);
            il.Emit(OpCodes.Stfld, drawCacheField);

            il.MarkLabel(cacheReady);

            // Column-major copy from padded PreparedLiquidCell[] into unpadded _drawCache[]
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locDstIdx);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locLx);
            il.Emit(OpCodes.Br, loopXCond);

            il.MarkLabel(loopXBody);
            // srcCol = (lx + pad) * padH + pad
            il.Emit(OpCodes.Ldloc, locLx); il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, locPadH); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locSrcCol);

            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locLy);
            il.Emit(OpCodes.Br, loopYCond);

            il.MarkLabel(loopYBody);
            // locSrc = cells[srcCol + ly]
            il.Emit(OpCodes.Ldarg_S, (byte)7);
            il.Emit(OpCodes.Ldloc, locSrcCol); il.Emit(OpCodes.Ldloc, locLy); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldelem, prepCellType);
            il.Emit(OpCodes.Stloc, locSrc);

            // Zero locDst
            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Initobj, cacheElemType);

            // If !locSrc.IsVisible -> write zeroed locDst
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcVisible);
            il.Emit(OpCodes.Brfalse, writeDst);

            // ComputeDrawCoords(visL, visR, visT, visB, isSurface, animFrame, out srcX, out srcY, out srcW, out srcH, out offX, out offY)
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcVisL);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcVisR);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcVisT);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcVisB);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcSurface);
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Ldloca, locSrcX);
            il.Emit(OpCodes.Ldloca, locSrcY);
            il.Emit(OpCodes.Ldloca, locSrcW);
            il.Emit(OpCodes.Ldloca, locSrcH);
            il.Emit(OpCodes.Ldloca, locOffX);
            il.Emit(OpCodes.Ldloca, locOffY);
            il.Emit(OpCodes.Call, coordsHelper);
            il.Emit(OpCodes.Brfalse, writeDst);

            // Populate locDst
            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldloc, locSrcX);
            il.Emit(OpCodes.Ldloc, locSrcY);
            il.Emit(OpCodes.Ldloc, locSrcW);
            il.Emit(OpCodes.Ldloc, locSrcH);
            il.Emit(OpCodes.Newobj, rectCtor);
            il.Emit(OpCodes.Stfld, dcSourceRect);

            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldloc, locOffX);
            il.Emit(OpCodes.Ldloc, locOffY);
            il.Emit(OpCodes.Newobj, vec2Ctor);
            il.Emit(OpCodes.Stfld, dcOffset);

            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, dcIsVisible);

            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcSurface);
            il.Emit(OpCodes.Stfld, dcIsSurface);

            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcType);
            il.Emit(OpCodes.Stfld, dcType);

            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcOpacity);
            il.Emit(OpCodes.Stfld, dcOpacity);

            il.Emit(OpCodes.Ldloca, locDst);
            il.Emit(OpCodes.Ldloca, locSrc); il.Emit(OpCodes.Ldfld, pcHasWall);
            il.Emit(OpCodes.Stfld, dcHasWall);

            // cache[dstIdx] = locDst
            il.MarkLabel(writeDst);
            il.Emit(OpCodes.Ldloc, locCache);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldloc, locDst);
            il.Emit(OpCodes.Stelem, cacheElemType);

            il.Emit(OpCodes.Ldloc, locDstIdx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locDstIdx);
            il.Emit(OpCodes.Ldloc, locLy); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locLy);
            il.MarkLabel(loopYCond);
            il.Emit(OpCodes.Ldloc, locLy); il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Blt, loopYBody);

            il.Emit(OpCodes.Ldloc, locLx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locLx);
            il.MarkLabel(loopXCond);
            il.Emit(OpCodes.Ldloc, locLx); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Blt, loopXBody);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (ApplyDrawCacheDelegate)dm.CreateDelegate(typeof(ApplyDrawCacheDelegate));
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
            var dm = new DynamicMethod("AsyncLiquidPrep_Get_" + field.Name, typeof(int), new[] { typeof(object) }, owner, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
        }
    }
}
