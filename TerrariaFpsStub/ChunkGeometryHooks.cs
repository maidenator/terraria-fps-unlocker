using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Harmony mutation hooks and compiled DynamicMethod 16x16 tile snapshot reader
    /// feeding the off-thread ChunkGeometryWorker foundation.
    ///
    /// - Hooks Terraria.WorldGen tile mutation entry points (SquareTileFrame, PlaceTile,
    ///   KillTile, paintTile, paintCoatTile) to mark dirty chunks (and immediate border
    ///   neighbors for framing) with zero heap allocations.
    /// - Compiles a zero-allocation DynamicMethod reader (SnapshotChunkDelegate) that
    ///   copies a 16x16 window of Main.tile[x, y] into a flat 256-entry FlatTileCell[]
    ///   buffer on the main thread so background workers never touch Terraria.Tile objects.
    /// - Degrades gracefully if any Terraria type or member is unavailable.
    /// </summary>
    internal static class ChunkGeometryHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        internal delegate bool SnapshotChunkDelegate(int chunkX, int chunkY, FlatTileCell[] destination);

        private static bool _installed;
        private static ChunkGeometryWorker _worker;
        private static SnapshotChunkDelegate _snapshotChunk;
        private static ChunkGeometryWorker.ChunkSnapshotFiller _snapshotFiller;
        private static int _patchedMutationHooks;

        public static bool Installed => _installed;
        public static ChunkGeometryWorker Worker => _worker;
        public static SnapshotChunkDelegate SnapshotChunk => _snapshotChunk;
        public static bool HasSnapshotReader => _snapshotChunk != null;
        public static int PatchedMutationHooks => _patchedMutationHooks;

        // Diagnostic counters
        public static long ChunksSubmitted => _worker != null ? _worker.ChunksSubmitted : 0;
        public static long ChunksBuilt => _worker != null ? _worker.ChunksBuilt : 0;
        public static long ChunksDiscardedStale => _worker != null ? _worker.ChunksDiscardedStale : 0;
        public static long ChunksUploaded => _worker != null ? _worker.ChunksUploaded : 0;
        public static long TotalQuadsBuilt => _worker != null ? _worker.TotalQuadsBuilt : 0;
        public static long TotalDrawRuns => _worker != null ? _worker.TotalDrawRuns : 0;
        public static int ResidentChunks => _worker != null ? _worker.DirtyTracker.ResidentCount : 0;
        public static int DirtyChunks => _worker != null ? _worker.DirtyTracker.DirtyCount : 0;
        public static long ChunkEvictions => _worker != null ? _worker.DirtyTracker.Evictions : 0;

        public static void Install(Harmony harmony, Assembly terrariaAsm, int workerCount = 1)
        {
            if (_installed || harmony == null || terrariaAsm == null)
                return;

            try
            {
                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                Type worldGenType = terrariaAsm.GetType("Terraria.WorldGen", false);
                if (mainType == null)
                {
                    StubLogger.Warn("ChunkGeom: Terraria.Main not found; off-thread chunk geometry disabled.");
                    return;
                }

                _snapshotChunk = BuildSnapshotChunkDelegate(mainType);
                if (_snapshotChunk == null)
                {
                    StubLogger.Warn("ChunkGeom: failed to compile Main.tile snapshot reader; chunk snapshots unavailable.");
                }
                else
                {
                    _snapshotFiller = InvokeSnapshotChunk;
                }

                _worker = new ChunkGeometryWorker(workerCount);
                _patchedMutationHooks = 0;

                if (worldGenType != null)
                {
                    var mutatedPostfix = new HarmonyMethod(typeof(ChunkGeometryHooks), nameof(OnTileMutatedPostfix));
                    var paintedPostfix = new HarmonyMethod(typeof(ChunkGeometryHooks), nameof(OnTilePaintedPostfix));

                    TryPatchMutation(harmony, worldGenType, "SquareTileFrame", mutatedPostfix, requireBoolReturn: false);
                    TryPatchMutation(harmony, worldGenType, "PlaceTile", mutatedPostfix, requireBoolReturn: false);
                    TryPatchMutation(harmony, worldGenType, "KillTile", mutatedPostfix, requireBoolReturn: false);
                    TryPatchMutation(harmony, worldGenType, "paintTile", paintedPostfix, requireBoolReturn: true);
                    TryPatchMutation(harmony, worldGenType, "paintCoatTile", paintedPostfix, requireBoolReturn: true);
                }
                else
                {
                    StubLogger.Warn("ChunkGeom: Terraria.WorldGen not found; tile mutation hooks skipped.");
                }

                if (_snapshotChunk == null && _patchedMutationHooks == 0)
                {
                    StubLogger.Warn("ChunkGeom: neither snapshot reader nor mutation hooks available; shutting down worker.");
                    Shutdown();
                    return;
                }

                _installed = true;
                StubLogger.Info(
                    $"ChunkGeom: installed off-thread chunk geometry foundation (workers={_worker.WorkerCount}, " +
                    $"maxResident={_worker.MaxResidentChunks}, snapshotReader={_snapshotChunk != null}, mutationHooks={_patchedMutationHooks}/5).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("ChunkGeom: installation failed; disabled: " + ex.Message);
                Shutdown();
            }
        }

        public static void InvalidateAll()
        {
            ChunkGeometryWorker worker = _worker;
            if (worker != null)
                worker.InvalidateAll();
        }

        public static void Shutdown(int timeoutMs = 200)
        {
            _installed = false;
            ChunkGeometryWorker worker = _worker;
            _worker = null;
            _snapshotChunk = null;
            _snapshotFiller = null;
            _patchedMutationHooks = 0;

            if (worker != null)
            {
                try { worker.Shutdown(timeoutMs); } catch { }
            }
        }

        public static void ResetStats()
        {
            ChunkGeometryWorker worker = _worker;
            if (worker != null)
                worker.ResetStats();
        }

        /// <summary>
        /// Main-thread entry point: snapshots up to maxToSubmit dirty chunks into pooled
        /// FlatTileCell[256] buffers and queues them for off-thread geometry building.
        /// </summary>
        public static int SubmitDirtyChunks(int maxToSubmit)
        {
            ChunkGeometryWorker worker = _worker;
            ChunkGeometryWorker.ChunkSnapshotFiller filler = _snapshotFiller;
            if (!_installed || worker == null || filler == null || maxToSubmit <= 0)
                return 0;

            return worker.SubmitDirtyChunks(maxToSubmit, filler);
        }

        /// <summary>
        /// Main-thread budgeted drain for completed chunk meshes.
        /// </summary>
        public static int DrainCompleted(int maxChunksPerFrame, Action<CompletedChunkMesh> onUpload)
        {
            ChunkGeometryWorker worker = _worker;
            if (!_installed || worker == null || maxChunksPerFrame <= 0)
                return 0;

            return worker.DrainCompleted(maxChunksPerFrame, onUpload);
        }

        public static string GetDiagnosticSummary()
        {
            ChunkGeometryWorker worker = _worker;
            if (!_installed || worker == null)
                return "installed=False";

            return $"installed=True workers={worker.WorkerCount} resident={worker.DirtyTracker.ResidentCount}/{worker.MaxResidentChunks} " +
                   $"dirty={worker.DirtyTracker.DirtyCount} submitted={worker.ChunksSubmitted} built={worker.ChunksBuilt} " +
                   $"stale={worker.ChunksDiscardedStale} uploaded={worker.ChunksUploaded} quads={worker.TotalQuadsBuilt} " +
                   $"runs={worker.TotalDrawRuns} evictions={worker.DirtyTracker.Evictions}";
        }

        private static bool InvokeSnapshotChunk(int chunkX, int chunkY, FlatTileCell[] destination)
        {
            SnapshotChunkDelegate reader = _snapshotChunk;
            return reader != null && reader(chunkX, chunkY, destination);
        }

        private static void TryPatchMutation(
            Harmony harmony,
            Type worldGenType,
            string methodName,
            HarmonyMethod postfix,
            bool requireBoolReturn)
        {
            try
            {
                MethodInfo target = FindWorldGenCoordMethod(worldGenType, methodName, requireBoolReturn);
                if (target == null)
                {
                    StubLogger.Warn($"ChunkGeom: Terraria.WorldGen.{methodName} not found with expected signature; skipped.");
                    return;
                }

                harmony.Patch(target, postfix: postfix);
                _patchedMutationHooks++;
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"ChunkGeom: failed to patch WorldGen.{methodName}: {ex.Message}");
            }
        }

        private static MethodInfo FindWorldGenCoordMethod(Type worldGenType, string methodName, bool requireBoolReturn)
        {
            MethodInfo[] methods = worldGenType.GetMethods(StaticAny);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != methodName)
                    continue;
                if (requireBoolReturn && m.ReturnType != typeof(bool))
                    continue;

                ParameterInfo[] p = m.GetParameters();
                if (p.Length >= 2 && p[0].ParameterType == typeof(int) && p[1].ParameterType == typeof(int))
                    return m;
            }
            return null;
        }

        // Zero-allocation Harmony postfixes on Terraria.WorldGen tile mutations.
        private static void OnTileMutatedPostfix(int __0, int __1)
        {
            ChunkGeometryWorker worker = _worker;
            if (worker == null)
                return;

            worker.MarkTileDirty(__0, __1, includeBorderNeighbors: true);
        }

        private static void OnTilePaintedPostfix(int __0, int __1, bool __result)
        {
            if (!__result)
                return;

            ChunkGeometryWorker worker = _worker;
            if (worker == null)
                return;

            worker.MarkTileDirty(__0, __1, includeBorderNeighbors: true);
        }

        /// <summary>
        /// Compiles a zero-allocation DynamicMethod that reads a 16x16 tile window from
        /// Main.tile[x, y] into a caller-supplied FlatTileCell[256] buffer on the main thread.
        /// </summary>
        internal static SnapshotChunkDelegate BuildSnapshotChunkDelegate(Type mainType)
        {
            try
            {
                FieldInfo tileField = mainType.GetField("tile", StaticAny);
                FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
                FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
                FieldInfo tileSolidField = mainType.GetField("tileSolid", StaticAny);

                if (tileField == null || maxXField == null || maxYField == null)
                    return null;

                if (tileSolidField != null && tileSolidField.FieldType != typeof(bool[]))
                    tileSolidField = null;

                Type tileArrType = tileField.FieldType;
                MethodInfo arrGet = tileArrType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
                Type tileType = arrGet != null ? arrGet.ReturnType : null;
                if (arrGet == null || tileType == null || tileType.IsValueType)
                    return null;

                MethodInfo activeMethod = tileType.GetMethod("active", InstAny, null, Type.EmptyTypes, null);
                FieldInfo typeField = tileType.GetField("type", InstAny);
                FieldInfo frameXField = tileType.GetField("frameX", InstAny);
                FieldInfo frameYField = tileType.GetField("frameY", InstAny);
                if (activeMethod == null || activeMethod.ReturnType != typeof(bool)
                    || typeField == null || frameXField == null || frameYField == null)
                    return null;

                // Optional per-tile metadata methods (graceful degradation if missing in older builds)
                MethodInfo colorMethod = GetZeroArgMethod(tileType, "color", typeof(byte));
                MethodInfo halfBrickMethod = GetZeroArgMethod(tileType, "halfBrick", typeof(bool));
                MethodInfo slopeMethod = GetZeroArgMethod(tileType, "slope", typeof(byte));
                MethodInfo invisibleMethod = GetZeroArgMethod(tileType, "invisibleBlock", typeof(bool));
                MethodInfo fullbrightMethod = GetZeroArgMethod(tileType, "fullbrightBlock", typeof(bool));

                FieldInfo flatTypeField = typeof(FlatTileCell).GetField(nameof(FlatTileCell.Type));
                FieldInfo flatFrameXField = typeof(FlatTileCell).GetField(nameof(FlatTileCell.FrameX));
                FieldInfo flatFrameYField = typeof(FlatTileCell).GetField(nameof(FlatTileCell.FrameY));
                FieldInfo flatPaintField = typeof(FlatTileCell).GetField(nameof(FlatTileCell.Paint));
                FieldInfo flatFlagsField = typeof(FlatTileCell).GetField(nameof(FlatTileCell.Flags));
                MethodInfo arrayClear = typeof(Array).GetMethod(
                    "Clear",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(Array), typeof(int), typeof(int) },
                    null);

                if (flatTypeField == null || flatFrameXField == null || flatFrameYField == null
                    || flatPaintField == null || flatFlagsField == null || arrayClear == null)
                    return null;

                var dm = new DynamicMethod(
                    "ChunkGeom_SnapshotChunk16x16",
                    typeof(bool),
                    new[] { typeof(int), typeof(int), typeof(FlatTileCell[]) },
                    mainType,
                    true);

                ILGenerator il = dm.GetILGenerator();

                LocalBuilder locTiles = il.DeclareLocal(tileArrType);
                LocalBuilder locMaxX = il.DeclareLocal(typeof(int));
                LocalBuilder locMaxY = il.DeclareLocal(typeof(int));
                LocalBuilder locBaseX = il.DeclareLocal(typeof(int));
                LocalBuilder locBaseY = il.DeclareLocal(typeof(int));
                LocalBuilder locSolid = il.DeclareLocal(typeof(bool[]));
                LocalBuilder locSolidLen = il.DeclareLocal(typeof(int));
                LocalBuilder locDstIdx = il.DeclareLocal(typeof(int));
                LocalBuilder locLy = il.DeclareLocal(typeof(int));
                LocalBuilder locLx = il.DeclareLocal(typeof(int));
                LocalBuilder locWy = il.DeclareLocal(typeof(int));
                LocalBuilder locWx = il.DeclareLocal(typeof(int));
                LocalBuilder locYValid = il.DeclareLocal(typeof(bool));
                LocalBuilder locTile = il.DeclareLocal(tileType);
                LocalBuilder locType = il.DeclareLocal(typeof(int));
                LocalBuilder locFlags = il.DeclareLocal(typeof(int));
                LocalBuilder locPaint = il.DeclareLocal(typeof(int));
                LocalBuilder locCellRef = il.DeclareLocal(typeof(FlatTileCell).MakeByRefType());

                System.Reflection.Emit.Label retFalse = il.DefineLabel();
                System.Reflection.Emit.Label clearAndRetFalse = il.DefineLabel();
                System.Reflection.Emit.Label solidLenDone = il.DefineLabel();
                System.Reflection.Emit.Label yCond = il.DefineLabel();
                System.Reflection.Emit.Label yBody = il.DefineLabel();
                System.Reflection.Emit.Label yOutOfBounds = il.DefineLabel();
                System.Reflection.Emit.Label yCheckDone = il.DefineLabel();
                System.Reflection.Emit.Label xCond = il.DefineLabel();
                System.Reflection.Emit.Label xBody = il.DefineLabel();
                System.Reflection.Emit.Label writeEmpty = il.DefineLabel();
                System.Reflection.Emit.Label xNext = il.DefineLabel();
                System.Reflection.Emit.Label afterSolid = il.DefineLabel();
                System.Reflection.Emit.Label afterHalfBrick = il.DefineLabel();
                System.Reflection.Emit.Label afterInvisible = il.DefineLabel();
                System.Reflection.Emit.Label afterFullbright = il.DefineLabel();

                // Validate destination != null && destination.Length >= 256
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Brfalse, retFalse);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.TilesPerChunk);
                il.Emit(OpCodes.Blt, retFalse);

                // tiles = Main.tile; if (tiles == null) return false;
                il.Emit(OpCodes.Ldsfld, tileField);
                il.Emit(OpCodes.Stloc, locTiles);
                il.Emit(OpCodes.Ldloc, locTiles);
                il.Emit(OpCodes.Brfalse, retFalse);

                // maxX = Main.maxTilesX; maxY = Main.maxTilesY;
                il.Emit(OpCodes.Ldsfld, maxXField);
                il.Emit(OpCodes.Stloc, locMaxX);
                il.Emit(OpCodes.Ldsfld, maxYField);
                il.Emit(OpCodes.Stloc, locMaxY);

                // baseX = chunkX << 4; baseY = chunkY << 4;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.ChunkShift);
                il.Emit(OpCodes.Shl);
                il.Emit(OpCodes.Stloc, locBaseX);

                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.ChunkShift);
                il.Emit(OpCodes.Shl);
                il.Emit(OpCodes.Stloc, locBaseY);

                // Completely outside world bounds check
                il.Emit(OpCodes.Ldloc, locBaseX);
                il.Emit(OpCodes.Ldloc, locMaxX);
                il.Emit(OpCodes.Bge, clearAndRetFalse);

                il.Emit(OpCodes.Ldloc, locBaseY);
                il.Emit(OpCodes.Ldloc, locMaxY);
                il.Emit(OpCodes.Bge, clearAndRetFalse);

                il.Emit(OpCodes.Ldloc, locBaseX);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.ChunkSize);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ble, clearAndRetFalse);

                il.Emit(OpCodes.Ldloc, locBaseY);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.ChunkSize);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ble, clearAndRetFalse);

                // Cache Main.tileSolid and its length once per chunk
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, locSolidLen);
                if (tileSolidField != null)
                {
                    il.Emit(OpCodes.Ldsfld, tileSolidField);
                    il.Emit(OpCodes.Stloc, locSolid);
                    il.Emit(OpCodes.Ldloc, locSolid);
                    il.Emit(OpCodes.Brfalse, solidLenDone);
                    il.Emit(OpCodes.Ldloc, locSolid);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Stloc, locSolidLen);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stloc, locSolid);
                }
                il.MarkLabel(solidLenDone);

                // dstIdx = 0; for (ly = 0; ly < 16; ly++)
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, locDstIdx);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, locLy);
                il.Emit(OpCodes.Br, yCond);

                il.MarkLabel(yBody);
                // wy = baseY + ly; yValid = (wy >= 0 && wy < maxY);
                il.Emit(OpCodes.Ldloc, locBaseY);
                il.Emit(OpCodes.Ldloc, locLy);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locWy);

                il.Emit(OpCodes.Ldloc, locWy);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Blt, yOutOfBounds);
                il.Emit(OpCodes.Ldloc, locWy);
                il.Emit(OpCodes.Ldloc, locMaxY);
                il.Emit(OpCodes.Bge, yOutOfBounds);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stloc, locYValid);
                il.Emit(OpCodes.Br, yCheckDone);

                il.MarkLabel(yOutOfBounds);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, locYValid);

                il.MarkLabel(yCheckDone);
                // for (lx = 0; lx < 16; lx++)
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, locLx);
                il.Emit(OpCodes.Br, xCond);

                il.MarkLabel(xBody);
                il.Emit(OpCodes.Ldloc, locYValid);
                il.Emit(OpCodes.Brfalse, writeEmpty);

                il.Emit(OpCodes.Ldloc, locBaseX);
                il.Emit(OpCodes.Ldloc, locLx);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locWx);

                il.Emit(OpCodes.Ldloc, locWx);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Blt, writeEmpty);
                il.Emit(OpCodes.Ldloc, locWx);
                il.Emit(OpCodes.Ldloc, locMaxX);
                il.Emit(OpCodes.Bge, writeEmpty);

                // Tile t = tiles[wx, wy]; if (t == null || !t.active()) goto writeEmpty;
                il.Emit(OpCodes.Ldloc, locTiles);
                il.Emit(OpCodes.Ldloc, locWx);
                il.Emit(OpCodes.Ldloc, locWy);
                il.Emit(OpCodes.Callvirt, arrGet);
                il.Emit(OpCodes.Stloc, locTile);

                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Brfalse, writeEmpty);
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Callvirt, activeMethod);
                il.Emit(OpCodes.Brfalse, writeEmpty);

                // tileType = t.type; flags = FlagActive;
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Ldfld, typeField);
                il.Emit(OpCodes.Stloc, locType);

                il.Emit(OpCodes.Ldc_I4, (int)FlatTileCell.FlagActive);
                il.Emit(OpCodes.Stloc, locFlags);

                // if (locSolid != null && tileType < solidLen && locSolid[tileType]) flags |= FlagSolid;
                if (tileSolidField != null)
                {
                    il.Emit(OpCodes.Ldloc, locType);
                    il.Emit(OpCodes.Ldloc, locSolidLen);
                    il.Emit(OpCodes.Bge, afterSolid);
                    il.Emit(OpCodes.Ldloc, locSolid);
                    il.Emit(OpCodes.Ldloc, locType);
                    il.Emit(OpCodes.Ldelem_U1);
                    il.Emit(OpCodes.Brfalse, afterSolid);
                    il.Emit(OpCodes.Ldloc, locFlags);
                    il.Emit(OpCodes.Ldc_I4, (int)FlatTileCell.FlagSolid);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, locFlags);
                }
                il.MarkLabel(afterSolid);

                if (halfBrickMethod != null)
                {
                    il.Emit(OpCodes.Ldloc, locTile);
                    il.Emit(OpCodes.Callvirt, halfBrickMethod);
                    il.Emit(OpCodes.Brfalse, afterHalfBrick);
                    il.Emit(OpCodes.Ldloc, locFlags);
                    il.Emit(OpCodes.Ldc_I4, (int)FlatTileCell.FlagHalfBrick);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, locFlags);
                }
                il.MarkLabel(afterHalfBrick);

                if (invisibleMethod != null)
                {
                    il.Emit(OpCodes.Ldloc, locTile);
                    il.Emit(OpCodes.Callvirt, invisibleMethod);
                    il.Emit(OpCodes.Brfalse, afterInvisible);
                    il.Emit(OpCodes.Ldloc, locFlags);
                    il.Emit(OpCodes.Ldc_I4, (int)FlatTileCell.FlagInvisible);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, locFlags);
                }
                il.MarkLabel(afterInvisible);

                if (fullbrightMethod != null)
                {
                    il.Emit(OpCodes.Ldloc, locTile);
                    il.Emit(OpCodes.Callvirt, fullbrightMethod);
                    il.Emit(OpCodes.Brfalse, afterFullbright);
                    il.Emit(OpCodes.Ldloc, locFlags);
                    il.Emit(OpCodes.Ldc_I4, (int)FlatTileCell.FlagFullbright);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, locFlags);
                }
                il.MarkLabel(afterFullbright);

                if (slopeMethod != null)
                {
                    il.Emit(OpCodes.Ldloc, locTile);
                    il.Emit(OpCodes.Callvirt, slopeMethod);
                    il.Emit(OpCodes.Ldc_I4_7);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Ldc_I4, FlatTileCell.SlopeShift);
                    il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Ldloc, locFlags);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, locFlags);
                }

                if (colorMethod != null)
                {
                    il.Emit(OpCodes.Ldloc, locTile);
                    il.Emit(OpCodes.Callvirt, colorMethod);
                    il.Emit(OpCodes.Stloc, locPaint);
                }
                else
                {
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, locPaint);
                }

                // ref FlatTileCell cell = ref destination[dstIdx];
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, locDstIdx);
                il.Emit(OpCodes.Ldelema, typeof(FlatTileCell));
                il.Emit(OpCodes.Stloc, locCellRef);

                il.Emit(OpCodes.Ldloc, locCellRef);
                il.Emit(OpCodes.Ldloc, locType);
                il.Emit(OpCodes.Stfld, flatTypeField);

                il.Emit(OpCodes.Ldloc, locCellRef);
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Ldfld, frameXField);
                il.Emit(OpCodes.Stfld, flatFrameXField);

                il.Emit(OpCodes.Ldloc, locCellRef);
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Ldfld, frameYField);
                il.Emit(OpCodes.Stfld, flatFrameYField);

                il.Emit(OpCodes.Ldloc, locCellRef);
                il.Emit(OpCodes.Ldloc, locPaint);
                il.Emit(OpCodes.Stfld, flatPaintField);

                il.Emit(OpCodes.Ldloc, locCellRef);
                il.Emit(OpCodes.Ldloc, locFlags);
                il.Emit(OpCodes.Stfld, flatFlagsField);

                il.Emit(OpCodes.Br, xNext);

                il.MarkLabel(writeEmpty);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, locDstIdx);
                il.Emit(OpCodes.Ldelema, typeof(FlatTileCell));
                il.Emit(OpCodes.Initobj, typeof(FlatTileCell));

                il.MarkLabel(xNext);
                il.Emit(OpCodes.Ldloc, locDstIdx);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locDstIdx);

                il.Emit(OpCodes.Ldloc, locLx);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locLx);

                il.MarkLabel(xCond);
                il.Emit(OpCodes.Ldloc, locLx);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.ChunkSize);
                il.Emit(OpCodes.Blt, xBody);

                il.Emit(OpCodes.Ldloc, locLy);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locLy);

                il.MarkLabel(yCond);
                il.Emit(OpCodes.Ldloc, locLy);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.ChunkSize);
                il.Emit(OpCodes.Blt, yBody);

                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(clearAndRetFalse);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldc_I4, ChunkGeometryWorker.TilesPerChunk);
                il.Emit(OpCodes.Call, arrayClear);

                il.MarkLabel(retFalse);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                return (SnapshotChunkDelegate)dm.CreateDelegate(typeof(SnapshotChunkDelegate));
            }
            catch (Exception ex)
            {
                StubLogger.Warn("ChunkGeom: DynamicMethod snapshot builder error: " + ex.Message);
                return null;
            }
        }

        private static MethodInfo GetZeroArgMethod(Type type, string name, Type expectedReturn)
        {
            MethodInfo m = type.GetMethod(name, InstAny, null, Type.EmptyTypes, null);
            return m != null && m.ReturnType == expectedReturn ? m : null;
        }
    }
}
