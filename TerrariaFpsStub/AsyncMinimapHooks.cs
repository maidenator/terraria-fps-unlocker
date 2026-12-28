using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Harmony hooks for asynchronous minimap color preparation (Roadmap Task #21):
    /// - Compiles zero-allocation DynamicMethod delegates to snapshot Terraria.Map.MapHelper.colorLookup
    ///   (Color[] -> packed uint[]) once on map/palette initialization and to read MapTile fields
    ///   (Type, Light, Color) from WorldMap._tiles[x, y].
    /// - Installs lightweight postfixes on WorldMap.Update(int, int, byte),
    ///   WorldMap.UpdateLighting(int, int, byte), and WorldMap.Clear() that enqueue dirty tile updates
    ///   into AsyncMinimapWorker with zero allocations and reset on map clear.
    /// - Exposes SyncPaletteIfReady() and DrainOnFrame(...) for main-thread budgeted upload without
    ///   ever calling XNA/D3D9 APIs off the main thread.
    /// </summary>
    internal static class AsyncMinimapHooks
    {
        public const int DefaultMaxPixelsPerFrame = 2048;

        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private delegate bool ReadMapTileDelegate(
            object worldMap,
            int x,
            int y,
            out ushort type,
            out byte light,
            out byte colorPaint);

        private delegate int CopyPaletteDelegate(
            ref uint[] buffer,
            out object sourceRef,
            out int nonZeroCount);

        private static bool _installed;
        private static volatile bool _faulted;
        private static AsyncMinimapWorker _worker;

        // Compiled zero-allocation delegates
        private static ReadMapTileDelegate _readMapTile;
        private static CopyPaletteDelegate _copyPalette;
        private static Func<object> _getColorLookupRef;
        private static Func<bool> _getMapEnabled;
        private static Func<bool> _getMapReady;

        // Main-thread palette sync state
        private static uint[] _paletteScratch;
        private static object _lastPaletteRef;
        private static bool _paletteSynced;
        private static bool _syncedWhenMapReady;

        // Optional default main-thread consumer callback
        private static Action<PreparedMinimapPixel[], int> _defaultUploadBatch;

        // Diagnostic counters
        private static long _paletteSyncs;
        private static long _updateHookCalls;
        private static long _updateLightingHookCalls;
        private static long _clearHookCalls;
        private static long _drainFrames;

        public static bool Installed => _installed;
        public static bool Faulted => _faulted;
        public static AsyncMinimapWorker Worker => _worker;

        public static long EnqueuedTiles => _worker != null ? _worker.EnqueuedTiles : 0;
        public static long DroppedTiles => _worker != null ? _worker.DroppedTiles : 0;
        public static long PreparedPixels => _worker != null ? _worker.PreparedPixels : 0;
        public static long DrainedPixels => _worker != null ? _worker.DrainedPixels : 0;
        public static long BatchesCompleted => _worker != null ? _worker.BatchesCompleted : 0;
        public static long PaletteSyncs => Interlocked.Read(ref _paletteSyncs);
        public static long UpdateHookCalls => Interlocked.Read(ref _updateHookCalls);
        public static long UpdateLightingHookCalls => Interlocked.Read(ref _updateLightingHookCalls);
        public static long ClearHookCalls => Interlocked.Read(ref _clearHookCalls);
        public static long DrainFrames => Interlocked.Read(ref _drainFrames);

        /// <summary>
        /// Registers an optional default main-thread batch consumer invoked by DrainOnFrame()
        /// when no explicit uploadBatch delegate is supplied.
        /// </summary>
        public static void SetDefaultUploadHandler(Action<PreparedMinimapPixel[], int> uploadBatch)
        {
            _defaultUploadBatch = uploadBatch;
        }

        public static void Install(Harmony harmony, Assembly terrariaAssembly)
        {
            if (_installed || harmony == null || terrariaAssembly == null)
            {
                return;
            }

            try
            {
                Type mainType = terrariaAssembly.GetType("Terraria.Main", throwOnError: false);
                Type worldMapType = terrariaAssembly.GetType("Terraria.Map.WorldMap", throwOnError: false);
                Type mapHelperType = terrariaAssembly.GetType("Terraria.Map.MapHelper", throwOnError: false);

                if (mainType == null || worldMapType == null || mapHelperType == null)
                {
                    StubLogger.Warn("AsyncMinimap: Terraria.Main, WorldMap, or MapHelper not found; skipped.");
                    return;
                }

                MethodInfo updateMethod = worldMapType.GetMethod(
                    "Update",
                    InstAny,
                    null,
                    new[] { typeof(int), typeof(int), typeof(byte) },
                    null);
                MethodInfo updateLightingMethod = worldMapType.GetMethod(
                    "UpdateLighting",
                    InstAny,
                    null,
                    new[] { typeof(int), typeof(int), typeof(byte) },
                    null);
                MethodInfo clearMethod = worldMapType.GetMethod(
                    "Clear",
                    InstAny,
                    null,
                    Type.EmptyTypes,
                    null);

                if (updateMethod == null && updateLightingMethod == null)
                {
                    StubLogger.Warn("AsyncMinimap: WorldMap.Update and WorldMap.UpdateLighting not found; skipped.");
                    return;
                }

                ReadMapTileDelegate readTile = BuildReadMapTileDelegate(worldMapType);
                if (readTile == null)
                {
                    StubLogger.Warn("AsyncMinimap: failed to bind WorldMap._tiles/MapTile reader; skipped.");
                    return;
                }

                CopyPaletteDelegate copyPalette = BuildCopyPaletteDelegate(mapHelperType, out Func<object> getColorLookupRef);
                if (copyPalette == null)
                {
                    StubLogger.Warn("AsyncMinimap: failed to bind MapHelper.colorLookup reader; skipped.");
                    return;
                }

                FieldInfo mapEnabledField = mainType.GetField("mapEnabled", StaticAny);
                FieldInfo mapReadyField = mainType.GetField("mapReady", StaticAny);

                _readMapTile = readTile;
                _copyPalette = copyPalette;
                _getColorLookupRef = getColorLookupRef;
                _getMapEnabled = mapEnabledField != null && mapEnabledField.FieldType == typeof(bool)
                    ? BuildStaticFieldGetter<bool>(mapEnabledField)
                    : null;
                _getMapReady = mapReadyField != null && mapReadyField.FieldType == typeof(bool)
                    ? BuildStaticFieldGetter<bool>(mapReadyField)
                    : null;

                _faulted = false;
                _paletteSynced = false;
                _syncedWhenMapReady = false;
                _lastPaletteRef = null;

                var worker = new AsyncMinimapWorker(autoStart: true);
                _worker = worker;

                bool updatePatched = false;
                bool updateLightingPatched = false;
                bool clearPatched = false;

                if (updateMethod != null)
                {
                    harmony.Patch(
                        updateMethod,
                        postfix: new HarmonyMethod(typeof(AsyncMinimapHooks), nameof(WorldMapUpdatePostfix)));
                    updatePatched = true;
                }

                if (updateLightingMethod != null)
                {
                    harmony.Patch(
                        updateLightingMethod,
                        postfix: new HarmonyMethod(typeof(AsyncMinimapHooks), nameof(WorldMapUpdateLightingPostfix)));
                    updateLightingPatched = true;
                }

                if (clearMethod != null)
                {
                    harmony.Patch(
                        clearMethod,
                        postfix: new HarmonyMethod(typeof(AsyncMinimapHooks), nameof(WorldMapClearPostfix)));
                    clearPatched = true;
                }

                if (!updatePatched && !updateLightingPatched)
                {
                    worker.Shutdown();
                    _worker = null;
                    StubLogger.Warn("AsyncMinimap: no WorldMap update hooks patched; skipped.");
                    return;
                }

                _installed = true;

                StubLogger.Info(
                    $"AsyncMinimap: installed (update={updatePatched}, updateLighting={updateLightingPatched}, " +
                    $"clear={clearPatched}; palette will sync on world entry).");
            }
            catch (Exception ex)
            {
                AsyncMinimapWorker w = _worker;
                _worker = null;
                if (w != null)
                {
                    try { w.Shutdown(); } catch { }
                }

                _installed = false;
                StubLogger.Warn("AsyncMinimap: failed to install hooks: " + ex.Message);
            }
        }

        /// <summary>
        /// Copies MapHelper.colorLookup into AsyncMinimapWorker once when ready or when the
        /// underlying Color[] reference changes. Must be called on the main thread.
        /// </summary>
        public static bool SyncPaletteIfReady()
        {
            if (!_installed || _faulted || _worker == null || _copyPalette == null)
            {
                return false;
            }

            try
            {
                bool mapReady = _getMapReady != null && _getMapReady();
                if (_getColorLookupRef != null)
                {
                    object currentRef = _getColorLookupRef();
                    if (currentRef == null)
                    {
                        return false;
                    }

                    if (_paletteSynced &&
                        object.ReferenceEquals(currentRef, _lastPaletteRef) &&
                        (_syncedWhenMapReady || !mapReady))
                    {
                        return true;
                    }
                }

                int length = _copyPalette(ref _paletteScratch, out object sourceRef, out int nonZeroCount);
                if (length <= 0 || nonZeroCount <= 0 || _paletteScratch == null)
                {
                    return false;
                }

                _worker.SetPalette(_paletteScratch);
                _lastPaletteRef = sourceRef;
                _paletteSynced = true;
                _syncedWhenMapReady = mapReady;
                Interlocked.Increment(ref _paletteSyncs);
                return true;
            }
            catch (Exception ex)
            {
                Fault("SyncPaletteIfReady", ex);
                return false;
            }
        }

        /// <summary>
        /// Main-thread per-frame helper: ensures the minimap palette is synced and drains prepared
        /// minimap pixels up to maxPixelsPerFrame. Never invokes XNA/D3D9 APIs off-thread.
        /// </summary>
        public static int DrainOnFrame(
            int maxPixelsPerFrame = DefaultMaxPixelsPerFrame,
            Action<PreparedMinimapPixel[], int> uploadBatch = null)
        {
            if (!_installed || _faulted || _worker == null || maxPixelsPerFrame <= 0)
            {
                return 0;
            }

            try
            {
                if (_getMapEnabled != null && !_getMapEnabled())
                {
                    return 0;
                }

                SyncPaletteIfReady();

                Action<PreparedMinimapPixel[], int> handler = uploadBatch ?? _defaultUploadBatch;
                int drained = _worker.DrainPrepared(maxPixelsPerFrame, handler);
                if (drained > 0)
                {
                    Interlocked.Increment(ref _drainFrames);
                }

                return drained;
            }
            catch (Exception ex)
            {
                Fault("DrainOnFrame", ex);
                return 0;
            }
        }

        /// <summary>
        /// Clears queued, in-flight, and prepared minimap entries (safe on world unload/reset).
        /// </summary>
        public static void Reset()
        {
            AsyncMinimapWorker w = _worker;
            if (w != null)
            {
                try
                {
                    w.Reset();
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Cleanly stops the background worker thread.
        /// </summary>
        public static void Shutdown(int timeoutMs = 200)
        {
            AsyncMinimapWorker w = _worker;
            if (w != null)
            {
                try
                {
                    w.Shutdown(timeoutMs);
                }
                catch
                {
                }
            }
        }

        public static string FormatDiagnostics()
        {
            if (!_installed)
            {
                return "AsyncMinimap: installed=False";
            }

            string workerInfo = _worker != null ? _worker.FormatDiagnostics() : "worker=null";
            return $"AsyncMinimap: installed=True faulted={_faulted} paletteSyncs={PaletteSyncs} " +
                   $"updateCalls={UpdateHookCalls} lightCalls={UpdateLightingHookCalls} " +
                   $"clears={ClearHookCalls} drainFrames={DrainFrames} | {workerInfo}";
        }

        private static void WorldMapUpdatePostfix(object __instance, int __0, int __1)
        {
            if (_faulted || !_installed)
            {
                return;
            }

            try
            {
                Interlocked.Increment(ref _updateHookCalls);
                EnqueueMapTile(__instance, __0, __1);
            }
            catch (Exception ex)
            {
                Fault("WorldMap.Update", ex);
            }
        }

        private static void WorldMapUpdateLightingPostfix(object __instance, int __0, int __1)
        {
            if (_faulted || !_installed)
            {
                return;
            }

            try
            {
                Interlocked.Increment(ref _updateLightingHookCalls);
                EnqueueMapTile(__instance, __0, __1);
            }
            catch (Exception ex)
            {
                Fault("WorldMap.UpdateLighting", ex);
            }
        }

        private static void WorldMapClearPostfix()
        {
            if (_faulted || !_installed)
            {
                return;
            }

            try
            {
                Interlocked.Increment(ref _clearHookCalls);
                _worker?.Reset();
            }
            catch (Exception ex)
            {
                Fault("WorldMap.Clear", ex);
            }
        }

        private static void EnqueueMapTile(object worldMap, int x, int y)
        {
            AsyncMinimapWorker worker = _worker;
            ReadMapTileDelegate reader = _readMapTile;
            if (worker == null || reader == null || worldMap == null)
            {
                return;
            }

            if ((uint)x > (uint)short.MaxValue || (uint)y > (uint)short.MaxValue)
            {
                return;
            }

            if (!reader(worldMap, x, y, out ushort type, out byte actualLight, out byte colorPaint))
            {
                return;
            }

            if (type == 0 && actualLight == 0)
            {
                return;
            }

            worker.Enqueue((short)x, (short)y, type, actualLight, colorPaint);
        }

        private static void Fault(string context, Exception ex)
        {
            if (_faulted)
            {
                return;
            }

            _faulted = true;
            StubLogger.Warn($"AsyncMinimap: degraded after error in {context}: {ex.Message}");
        }

        private static ReadMapTileDelegate BuildReadMapTileDelegate(Type worldMapType)
        {
            FieldInfo tilesField = worldMapType.GetField("_tiles", InstAny);
            if (tilesField == null || !tilesField.FieldType.IsArray || tilesField.FieldType.GetArrayRank() != 2)
            {
                return null;
            }

            Type tilesArrayType = tilesField.FieldType;
            Type mapTileType = tilesArrayType.GetElementType();
            if (mapTileType == null)
            {
                return null;
            }

            MethodInfo tilesGetMethod = tilesArrayType.GetMethod("Get", new[] { typeof(int), typeof(int) });
            MethodInfo arrayGetLength = typeof(Array).GetMethod("GetLength", new[] { typeof(int) });
            if (tilesGetMethod == null || arrayGetLength == null)
            {
                return null;
            }

            FieldInfo maxWidthField = worldMapType.GetField("MaxWidth", InstAny);
            if (maxWidthField != null && maxWidthField.FieldType != typeof(int))
            {
                maxWidthField = null;
            }

            FieldInfo maxHeightField = worldMapType.GetField("MaxHeight", InstAny);
            if (maxHeightField != null && maxHeightField.FieldType != typeof(int))
            {
                maxHeightField = null;
            }

            FieldInfo typeField = mapTileType.GetField("Type", InstAny);
            MethodInfo typeGetter = typeField == null
                ? mapTileType.GetProperty("Type", InstAny)?.GetGetMethod(true)
                : null;
            if (typeField == null && typeGetter == null)
            {
                return null;
            }

            FieldInfo lightField = mapTileType.GetField("Light", InstAny);
            MethodInfo lightGetter = lightField == null
                ? mapTileType.GetProperty("Light", InstAny)?.GetGetMethod(true)
                : null;
            if (lightField == null && lightGetter == null)
            {
                return null;
            }

            FieldInfo colorField = mapTileType.GetField("Color", InstAny);
            MethodInfo colorGetter = colorField == null
                ? mapTileType.GetProperty("Color", InstAny)?.GetGetMethod(true)
                : null;
            FieldInfo extraDataField = (colorField == null && colorGetter == null)
                ? mapTileType.GetField("_extraData", InstAny)
                : null;

            var dm = new DynamicMethod(
                "AsyncMinimap_ReadMapTile",
                typeof(bool),
                new[]
                {
                    typeof(object),
                    typeof(int),
                    typeof(int),
                    typeof(ushort).MakeByRefType(),
                    typeof(byte).MakeByRefType(),
                    typeof(byte).MakeByRefType()
                },
                worldMapType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locMap = il.DeclareLocal(worldMapType);
            LocalBuilder locTiles = il.DeclareLocal(tilesArrayType);
            LocalBuilder locTile = il.DeclareLocal(mapTileType);

            System.Reflection.Emit.Label fail = il.DefineLabel();

            // Zero out parameters upfront
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I2);

            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I1);

            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I1);

            // Validate worldMap != null and x, y >= 0
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, fail);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, fail);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, worldMapType);
            il.Emit(OpCodes.Stloc, locMap);

            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Ldfld, tilesField);
            il.Emit(OpCodes.Stloc, locTiles);

            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Brfalse, fail);

            if (maxWidthField != null)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, locMap);
                il.Emit(OpCodes.Ldfld, maxWidthField);
                il.Emit(OpCodes.Bge, fail);
            }

            if (maxHeightField != null)
            {
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, locMap);
                il.Emit(OpCodes.Ldfld, maxHeightField);
                il.Emit(OpCodes.Bge, fail);
            }

            // Always verify actual 2D array bounds to prevent IndexOutOfRangeException
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, arrayGetLength);
            il.Emit(OpCodes.Bge, fail);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Callvirt, arrayGetLength);
            il.Emit(OpCodes.Bge, fail);

            // Load _tiles[x, y]
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, tilesGetMethod);
            il.Emit(OpCodes.Stloc, locTile);

            if (!mapTileType.IsValueType)
            {
                il.Emit(OpCodes.Ldloc, locTile);
                il.Emit(OpCodes.Brfalse, fail);
            }

            // out ushort type (arg 3)
            il.Emit(OpCodes.Ldarg_3);
            EmitReadTileMember(il, locTile, mapTileType.IsValueType, typeField, typeGetter);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(OpCodes.Stind_I2);

            // out byte light (arg 4)
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            EmitReadTileMember(il, locTile, mapTileType.IsValueType, lightField, lightGetter);
            il.Emit(OpCodes.Conv_U1);
            il.Emit(OpCodes.Stind_I1);

            // out byte colorPaint (arg 5)
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            if (colorField != null || colorGetter != null)
            {
                EmitReadTileMember(il, locTile, mapTileType.IsValueType, colorField, colorGetter);
                il.Emit(OpCodes.Conv_U1);
            }
            else if (extraDataField != null)
            {
                EmitReadTileMember(il, locTile, mapTileType.IsValueType, extraDataField, null);
                il.Emit(OpCodes.Ldc_I4, 0x7F);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Conv_U1);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4_0);
            }
            il.Emit(OpCodes.Stind_I1);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(fail);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (ReadMapTileDelegate)dm.CreateDelegate(typeof(ReadMapTileDelegate));
        }

        private static void EmitReadTileMember(
            ILGenerator il,
            LocalBuilder locTile,
            bool isValueType,
            FieldInfo field,
            MethodInfo getter)
        {
            if (isValueType)
            {
                il.Emit(OpCodes.Ldloca, locTile);
                if (field != null)
                {
                    il.Emit(OpCodes.Ldfld, field);
                }
                else
                {
                    il.Emit(OpCodes.Call, getter);
                }
            }
            else
            {
                il.Emit(OpCodes.Ldloc, locTile);
                if (field != null)
                {
                    il.Emit(OpCodes.Ldfld, field);
                }
                else
                {
                    il.Emit(OpCodes.Callvirt, getter);
                }
            }
        }

        private static CopyPaletteDelegate BuildCopyPaletteDelegate(
            Type mapHelperType,
            out Func<object> getColorLookupRef)
        {
            getColorLookupRef = null;

            FieldInfo lookupField = mapHelperType.GetField("colorLookup", StaticAny);
            if (lookupField == null || !lookupField.FieldType.IsArray || lookupField.FieldType.GetArrayRank() != 1)
            {
                return null;
            }

            Type colorArrayType = lookupField.FieldType;
            Type colorType = colorArrayType.GetElementType();
            if (colorType == null)
            {
                return null;
            }

            MethodInfo getPackedProp = colorType.GetProperty("PackedValue", InstAny)?.GetGetMethod(true);
            if (getPackedProp != null && getPackedProp.ReturnType != typeof(uint))
            {
                getPackedProp = null;
            }

            FieldInfo packedField = getPackedProp == null ? colorType.GetField("_packedValue", InstAny) : null;
            if (packedField != null && packedField.FieldType != typeof(uint))
            {
                packedField = null;
            }

            MethodInfo getR = null, getG = null, getB = null, getA = null;
            FieldInfo fieldR = null, fieldG = null, fieldB = null, fieldA = null;
            if (getPackedProp == null && packedField == null)
            {
                ResolveChannelMember(colorType, "R", out fieldR, out getR);
                ResolveChannelMember(colorType, "G", out fieldG, out getG);
                ResolveChannelMember(colorType, "B", out fieldB, out getB);
                ResolveChannelMember(colorType, "A", out fieldA, out getA);
                if ((fieldR == null && getR == null) ||
                    (fieldG == null && getG == null) ||
                    (fieldB == null && getB == null) ||
                    (fieldA == null && getA == null))
                {
                    return null;
                }
            }

            getColorLookupRef = BuildStaticFieldGetter<object>(lookupField);

            var dm = new DynamicMethod(
                "AsyncMinimap_CopyPalette",
                typeof(int),
                new[]
                {
                    typeof(uint[]).MakeByRefType(),
                    typeof(object).MakeByRefType(),
                    typeof(int).MakeByRefType()
                },
                mapHelperType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locArr = il.DeclareLocal(colorArrayType);
            LocalBuilder locLen = il.DeclareLocal(typeof(int));
            LocalBuilder locBuf = il.DeclareLocal(typeof(uint[]));
            LocalBuilder locI = il.DeclareLocal(typeof(int));
            LocalBuilder locNonZero = il.DeclareLocal(typeof(int));
            LocalBuilder locPacked = il.DeclareLocal(typeof(uint));
            LocalBuilder locColor = il.DeclareLocal(colorType);

            System.Reflection.Emit.Label fail = il.DefineLabel();
            System.Reflection.Emit.Label allocBuf = il.DefineLabel();
            System.Reflection.Emit.Label bufReady = il.DefineLabel();
            System.Reflection.Emit.Label loopCond = il.DefineLabel();
            System.Reflection.Emit.Label loopBody = il.DefineLabel();
            System.Reflection.Emit.Label skipNonZero = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldsfld, lookupField);
            il.Emit(OpCodes.Stloc, locArr);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locLen);

            il.Emit(OpCodes.Ldloc, locLen);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble, fail);

            // Ensure ref uint[] buffer matches exact palette length
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Stloc, locBuf);

            il.Emit(OpCodes.Ldloc, locBuf);
            il.Emit(OpCodes.Brfalse, allocBuf);

            il.Emit(OpCodes.Ldloc, locBuf);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locLen);
            il.Emit(OpCodes.Beq, bufReady);

            il.MarkLabel(allocBuf);
            il.Emit(OpCodes.Ldloc, locLen);
            il.Emit(OpCodes.Newarr, typeof(uint));
            il.Emit(OpCodes.Stloc, locBuf);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locBuf);
            il.Emit(OpCodes.Stind_Ref);

            il.MarkLabel(bufReady);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locNonZero);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locI);
            il.Emit(OpCodes.Br, loopCond);

            il.MarkLabel(loopBody);
            if (colorType.IsValueType && (getPackedProp != null || packedField != null))
            {
                il.Emit(OpCodes.Ldloc, locArr);
                il.Emit(OpCodes.Ldloc, locI);
                il.Emit(OpCodes.Ldelema, colorType);
                if (getPackedProp != null)
                {
                    il.Emit(OpCodes.Call, getPackedProp);
                }
                else
                {
                    il.Emit(OpCodes.Ldfld, packedField);
                }
                il.Emit(OpCodes.Stloc, locPacked);
            }
            else if (colorType.IsValueType)
            {
                il.Emit(OpCodes.Ldloc, locArr);
                il.Emit(OpCodes.Ldloc, locI);
                il.Emit(OpCodes.Ldelem, colorType);
                il.Emit(OpCodes.Stloc, locColor);
                EmitPackRgbaChannels(il, locColor, true, fieldR, getR, fieldG, getG, fieldB, getB, fieldA, getA);
                il.Emit(OpCodes.Stloc, locPacked);
            }
            else
            {
                System.Reflection.Emit.Label elemNull = il.DefineLabel();
                System.Reflection.Emit.Label elemDone = il.DefineLabel();

                il.Emit(OpCodes.Ldloc, locArr);
                il.Emit(OpCodes.Ldloc, locI);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Stloc, locColor);
                il.Emit(OpCodes.Ldloc, locColor);
                il.Emit(OpCodes.Brfalse, elemNull);

                if (getPackedProp != null)
                {
                    il.Emit(OpCodes.Ldloc, locColor);
                    il.Emit(OpCodes.Callvirt, getPackedProp);
                }
                else if (packedField != null)
                {
                    il.Emit(OpCodes.Ldloc, locColor);
                    il.Emit(OpCodes.Ldfld, packedField);
                }
                else
                {
                    EmitPackRgbaChannels(il, locColor, false, fieldR, getR, fieldG, getG, fieldB, getB, fieldA, getA);
                }

                il.Emit(OpCodes.Stloc, locPacked);
                il.Emit(OpCodes.Br, elemDone);

                il.MarkLabel(elemNull);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, locPacked);

                il.MarkLabel(elemDone);
            }

            il.Emit(OpCodes.Ldloc, locBuf);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldloc, locPacked);
            il.Emit(OpCodes.Stelem_I4);

            il.Emit(OpCodes.Ldloc, locPacked);
            il.Emit(OpCodes.Brfalse, skipNonZero);
            il.Emit(OpCodes.Ldloc, locNonZero);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locNonZero);

            il.MarkLabel(skipNonZero);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locI);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldloc, locLen);
            il.Emit(OpCodes.Blt, loopBody);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, locNonZero);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldloc, locLen);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(fail);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (CopyPaletteDelegate)dm.CreateDelegate(typeof(CopyPaletteDelegate));
        }

        private static void ResolveChannelMember(Type colorType, string name, out FieldInfo field, out MethodInfo getter)
        {
            field = colorType.GetField(name, InstAny);
            getter = field == null ? colorType.GetProperty(name, InstAny)?.GetGetMethod(true) : null;
        }

        private static void EmitPackRgbaChannels(
            ILGenerator il,
            LocalBuilder locColor,
            bool isValueType,
            FieldInfo fieldR, MethodInfo getR,
            FieldInfo fieldG, MethodInfo getG,
            FieldInfo fieldB, MethodInfo getB,
            FieldInfo fieldA, MethodInfo getA)
        {
            EmitReadTileMember(il, locColor, isValueType, fieldR, getR);
            il.Emit(OpCodes.Conv_U4);

            EmitReadTileMember(il, locColor, isValueType, fieldG, getG);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Ldc_I4_8);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);

            EmitReadTileMember(il, locColor, isValueType, fieldB, getB);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)16);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);

            EmitReadTileMember(il, locColor, isValueType, fieldA, getA);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)24);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);
        }

        private static Func<T> BuildStaticFieldGetter<T>(FieldInfo field)
        {
            try
            {
                var dm = new DynamicMethod(
                    "AsyncMinimap_GetStatic_" + field.Name,
                    typeof(T),
                    Type.EmptyTypes,
                    field.DeclaringType.Module,
                    true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
            }
            catch
            {
                return null;
            }
        }
    }
}
