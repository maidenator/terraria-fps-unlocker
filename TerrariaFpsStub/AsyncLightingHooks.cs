using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Hooks Terraria.Graphics.Light.LightingEngine.Present() to copy raw LightMap RGB floats
    /// into AsyncLightPackWorker's pre-allocated double-buffered staging slot on the main thread,
    /// offloading PackRgb conversion and special-vision overlays onto the background worker thread.
    /// Degrades gracefully to synchronous packing if any Terraria type/field is missing or faults.
    /// </summary>
    internal static class AsyncLightingHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const int MaxSanityDimension = 16384;

        internal delegate bool ReadLightMapDimsDelegate(
            object lightingEngine,
            out int width,
            out int height);

        internal delegate bool CopyLightMapRgbDelegate(
            object lightingEngine,
            float[] dstRgb,
            int maxWidth,
            int maxHeight,
            out int areaX,
            out int areaY,
            out int width,
            out int height,
            out float globalBrightness);

        private static bool _installed;
        private static volatile bool _faulted;
        private static AsyncLightPackWorker _worker;
        private static ReadLightMapDimsDelegate _readDims;
        private static CopyLightMapRgbDelegate _copyRgb;

        private static int _visionMask;
        private static GpuLightingDelegates.ApplySpecialVisionOverlayDelegate _rawVisionOverlay;
        private static AsyncLightPackWorker.VisionOverlayCallback _cachedVisionOverlay;

        private static long _presentCalls;
        private static long _submitFailures;

        public static bool Installed => _installed;
        public static bool Faulted => _faulted;
        public static bool IsActive => _installed && !_faulted && _worker != null && !_worker.IsShutdown;

        public static long PresentCalls => Interlocked.Read(ref _presentCalls);
        public static long SubmittedFrames => _worker != null ? _worker.SubmittedFrames : 0L;
        public static long CompletedFrames => _worker != null ? _worker.CompletedFrames : 0L;
        public static long DroppedSubmissions => _worker != null ? _worker.DroppedSubmissions : 0L;
        public static long ConsumedFrames => _worker != null ? _worker.ConsumedFrames : 0L;
        public static long SubmitFailures => Interlocked.Read(ref _submitFailures);
        public static long OverlayErrors => _worker != null ? _worker.OverlayErrors : 0L;
        public static long WorkerErrors => _worker != null ? _worker.WorkerErrors : 0L;

        public static string GetDiagnosticState()
        {
            return $"installed={_installed} faulted={_faulted} active={IsActive} present={PresentCalls} submitted={SubmittedFrames} completed={CompletedFrames} dropped={DroppedSubmissions} consumed={ConsumedFrames} submitFail={SubmitFailures} overlayErr={OverlayErrors} workerErr={WorkerErrors}";
        }

        public static void ResetStats()
        {
            Interlocked.Exchange(ref _presentCalls, 0L);
            Interlocked.Exchange(ref _submitFailures, 0L);
            _worker?.ResetStats();
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (_installed || harmony == null || terrariaAsm == null)
                return;

            try
            {
                Type leType = terrariaAsm.GetType("Terraria.Graphics.Light.LightingEngine", false);
                MethodInfo presentMethod = leType?.GetMethod("Present", InstAny, null, Type.EmptyTypes, null);
                if (leType == null || presentMethod == null)
                {
                    StubLogger.Warn("AsyncLight: LightingEngine.Present() not found; staying on synchronous LightMap packing.");
                    return;
                }

                ReadLightMapDimsDelegate readDims = BuildReadLightMapDims(terrariaAsm);
                CopyLightMapRgbDelegate copyRgb = BuildCopyLightMapRgb(terrariaAsm);
                if (readDims == null || copyRgb == null)
                {
                    StubLogger.Warn("AsyncLight: required Terraria.Lighting / LightMap internals not found; staying on synchronous LightMap packing.");
                    return;
                }

                _readDims = readDims;
                _copyRgb = copyRgb;
                _worker = new AsyncLightPackWorker();
                _faulted = false;

                harmony.Patch(
                    presentMethod,
                    postfix: new HarmonyMethod(typeof(AsyncLightingHooks), nameof(LightingPresentPostfix)));

                _installed = true;
                StubLogger.Info("AsyncLight: installed async double-buffered LightMap packing worker on LightingEngine.Present().");
            }
            catch (Exception ex)
            {
                _faulted = true;
                try { _worker?.Shutdown(); } catch { }
                _worker = null;
                StubLogger.Error("AsyncLight: failed to install async LightMap worker; falling back to synchronous packing.", ex);
            }
        }

        public static void NotifySpecialVision(int visionMask, GpuLightingDelegates.ApplySpecialVisionOverlayDelegate overlay)
        {
            if (!ReferenceEquals(_rawVisionOverlay, overlay))
            {
                _rawVisionOverlay = overlay;
                _cachedVisionOverlay = overlay != null
                    ? new AsyncLightPackWorker.VisionOverlayCallback(overlay.Invoke)
                    : null;
            }
            Volatile.Write(ref _visionMask, visionMask);
        }

        public static bool TrySubmitCurrent()
        {
            if (!_installed || _faulted)
                return false;

            AsyncLightPackWorker worker = _worker;
            if (worker == null || worker.IsShutdown)
                return false;

            try
            {
                return SubmitFromEngine(null, worker);
            }
            catch (Exception ex)
            {
                _faulted = true;
                StubLogger.Error("AsyncLight: runtime error submitting current LightMap; disabling async packing.", ex);
                return false;
            }
        }

        public static bool TryGetPackedLightMap(
            ref int lastConsumedSeq,
            out uint[] pixels,
            out int areaX,
            out int areaY,
            out int width,
            out int height)
        {
            pixels = null;
            areaX = 0;
            areaY = 0;
            width = 0;
            height = 0;

            if (!_installed || _faulted)
                return false;

            AsyncLightPackWorker worker = _worker;
            if (worker == null || worker.IsShutdown)
                return false;

            return worker.TryConsumePacked(ref lastConsumedSeq, out pixels, out areaX, out areaY, out width, out height);
        }

        public static void Invalidate()
        {
            _worker?.Reset();
        }

        public static void Shutdown(int timeoutMs = 200)
        {
            AsyncLightPackWorker worker = _worker;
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

        private static void LightingPresentPostfix(object __instance)
        {
            if (!_installed || _faulted)
                return;

            AsyncLightPackWorker worker = _worker;
            if (worker == null || worker.IsShutdown)
                return;

            Interlocked.Increment(ref _presentCalls);

            try
            {
                SubmitFromEngine(__instance, worker);
            }
            catch (Exception ex)
            {
                _faulted = true;
                StubLogger.Error("AsyncLight: runtime error in LightingEngine.Present postfix; disabling async packing.", ex);
            }
        }

        private static bool SubmitFromEngine(object engineInstance, AsyncLightPackWorker worker)
        {
            if (!_readDims(engineInstance, out int mapW, out int mapH))
            {
                Interlocked.Increment(ref _submitFailures);
                return false;
            }

            if (!worker.TryBeginSubmit(mapW, mapH, out float[] dstRgb, out int clampedW, out int clampedH))
                return false;

            try
            {
                if (!_copyRgb(engineInstance, dstRgb, clampedW, clampedH,
                        out int areaX, out int areaY, out int copiedW, out int copiedH, out float brightness))
                {
                    worker.AbortSubmit();
                    Interlocked.Increment(ref _submitFailures);
                    return false;
                }

                int mask = Volatile.Read(ref _visionMask);
                AsyncLightPackWorker.VisionOverlayCallback overlay = mask != 0 ? _cachedVisionOverlay : null;
                worker.CommitSubmit(areaX, areaY, copiedW, copiedH, brightness, mask, overlay);
                return true;
            }
            catch
            {
                worker.AbortSubmit();
                throw;
            }
        }

        internal static ReadLightMapDimsDelegate BuildReadLightMapDims(Assembly terrariaAsm)
        {
            Type lightingType = terrariaAsm.GetType("Terraria.Lighting", false);
            Type leType = terrariaAsm.GetType("Terraria.Graphics.Light.LightingEngine", false);
            Type lmType = terrariaAsm.GetType("Terraria.Graphics.Light.LightMap", false);
            if (lightingType == null || leType == null || lmType == null)
                return null;

            FieldInfo newEngineField = lightingType.GetField("NewEngine", StaticAny);
            FieldInfo activeMapField = leType.GetField("_activeLightMap", InstAny);
            FieldInfo colorsField = lmType.GetField("_colors", InstAny);
            MethodInfo getMapW = lmType.GetProperty("Width", InstAny)?.GetGetMethod(true);
            MethodInfo getMapH = lmType.GetProperty("Height", InstAny)?.GetGetMethod(true);

            if (newEngineField == null || activeMapField == null || colorsField == null
                || getMapW == null || getMapH == null)
                return null;

            var dm = new DynamicMethod(
                "AsyncReadLightMapDims",
                typeof(bool),
                new[]
                {
                    typeof(object),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType()
                },
                leType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locEngine = il.DeclareLocal(leType);
            LocalBuilder locMap = il.DeclareLocal(lmType);
            LocalBuilder locW = il.DeclareLocal(typeof(int));
            LocalBuilder locH = il.DeclareLocal(typeof(int));

            System.Reflection.Emit.Label useStaticEngine = il.DefineLabel();
            System.Reflection.Emit.Label haveEngine = il.DefineLabel();
            System.Reflection.Emit.Label fail = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, useStaticEngine);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, leType);
            il.Emit(OpCodes.Stloc, locEngine);
            il.Emit(OpCodes.Br, haveEngine);

            il.MarkLabel(useStaticEngine);
            il.Emit(OpCodes.Ldsfld, newEngineField);
            il.Emit(OpCodes.Stloc, locEngine);

            il.MarkLabel(haveEngine);
            il.Emit(OpCodes.Ldloc, locEngine);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locEngine);
            il.Emit(OpCodes.Ldfld, activeMapField);
            il.Emit(OpCodes.Stloc, locMap);
            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Ldfld, colorsField);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Callvirt, getMapW);
            il.Emit(OpCodes.Stloc, locW);
            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Callvirt, getMapH);
            il.Emit(OpCodes.Stloc, locH);

            il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);
            il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(fail);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (ReadLightMapDimsDelegate)dm.CreateDelegate(typeof(ReadLightMapDimsDelegate));
        }

        internal static CopyLightMapRgbDelegate BuildCopyLightMapRgb(Assembly terrariaAsm)
        {
            Type lightingType = terrariaAsm.GetType("Terraria.Lighting", false);
            Type leType = terrariaAsm.GetType("Terraria.Graphics.Light.LightingEngine", false);
            Type lmType = terrariaAsm.GetType("Terraria.Graphics.Light.LightMap", false);
            if (lightingType == null || leType == null || lmType == null)
                return null;

            FieldInfo newEngineField = lightingType.GetField("NewEngine", StaticAny);
            MethodInfo getGlobalBrightness = lightingType.GetProperty("GlobalBrightness", StaticAny)?.GetGetMethod(true);
            FieldInfo activeMapField = leType.GetField("_activeLightMap", InstAny);
            FieldInfo activeAreaField = leType.GetField("_activeProcessedArea", InstAny);
            FieldInfo colorsField = lmType.GetField("_colors", InstAny);
            MethodInfo getMapW = lmType.GetProperty("Width", InstAny)?.GetGetMethod(true);
            MethodInfo getMapH = lmType.GetProperty("Height", InstAny)?.GetGetMethod(true);

            if (newEngineField == null || getGlobalBrightness == null || activeMapField == null
                || activeAreaField == null || colorsField == null || getMapW == null || getMapH == null)
                return null;

            Type rectType = activeAreaField.FieldType;
            Type vec3ArrayType = colorsField.FieldType;
            Type vec3Type = vec3ArrayType.GetElementType();
            if (rectType == null || !rectType.IsValueType || vec3Type == null || !vec3Type.IsValueType)
                return null;

            FieldInfo rectX = rectType.GetField("X", InstAny);
            FieldInfo rectY = rectType.GetField("Y", InstAny);
            FieldInfo v3X = vec3Type.GetField("X", InstAny);
            FieldInfo v3Y = vec3Type.GetField("Y", InstAny);
            FieldInfo v3Z = vec3Type.GetField("Z", InstAny);
            if (rectX == null || rectY == null || v3X == null || v3Y == null || v3Z == null)
                return null;

            var dm = new DynamicMethod(
                "AsyncCopyLightMapRgb",
                typeof(bool),
                new[]
                {
                    typeof(object),
                    typeof(float[]),
                    typeof(int),
                    typeof(int),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(float).MakeByRefType()
                },
                leType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locEngine = il.DeclareLocal(leType);
            LocalBuilder locMap = il.DeclareLocal(lmType);
            LocalBuilder locColors = il.DeclareLocal(vec3ArrayType);
            LocalBuilder locMapW = il.DeclareLocal(typeof(int));
            LocalBuilder locMapH = il.DeclareLocal(typeof(int));
            LocalBuilder locCopyW = il.DeclareLocal(typeof(int));
            LocalBuilder locCopyH = il.DeclareLocal(typeof(int));
            LocalBuilder locTotalCells = il.DeclareLocal(typeof(int));
            LocalBuilder locIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locDstIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locY = il.DeclareLocal(typeof(int));
            LocalBuilder locColBase = il.DeclareLocal(typeof(int));
            LocalBuilder locVec = il.DeclareLocal(vec3Type);
            LocalBuilder locArea = il.DeclareLocal(rectType);

            System.Reflection.Emit.Label useStaticEngine = il.DefineLabel();
            System.Reflection.Emit.Label haveEngine = il.DefineLabel();
            System.Reflection.Emit.Label keepW = il.DefineLabel();
            System.Reflection.Emit.Label keepH = il.DefineLabel();
            System.Reflection.Emit.Label fastBody = il.DefineLabel();
            System.Reflection.Emit.Label fastCond = il.DefineLabel();
            System.Reflection.Emit.Label clampedLoop = il.DefineLabel();
            System.Reflection.Emit.Label xBody = il.DefineLabel();
            System.Reflection.Emit.Label xCond = il.DefineLabel();
            System.Reflection.Emit.Label yBody = il.DefineLabel();
            System.Reflection.Emit.Label yCond = il.DefineLabel();
            System.Reflection.Emit.Label copyDone = il.DefineLabel();
            System.Reflection.Emit.Label fail = il.DefineLabel();

            // Initialize out parameters
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)8); il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Stind_R4);

            // Validate dstRgb, maxWidth, maxHeight
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Brfalse, fail);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);

            // Resolve LightingEngine instance
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, useStaticEngine);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, leType);
            il.Emit(OpCodes.Stloc, locEngine);
            il.Emit(OpCodes.Br, haveEngine);

            il.MarkLabel(useStaticEngine);
            il.Emit(OpCodes.Ldsfld, newEngineField);
            il.Emit(OpCodes.Stloc, locEngine);

            il.MarkLabel(haveEngine);
            il.Emit(OpCodes.Ldloc, locEngine);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locEngine);
            il.Emit(OpCodes.Ldfld, activeMapField);
            il.Emit(OpCodes.Stloc, locMap);
            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locMap);
            il.Emit(OpCodes.Ldfld, colorsField);
            il.Emit(OpCodes.Stloc, locColors);
            il.Emit(OpCodes.Ldloc, locColors);
            il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locMap); il.Emit(OpCodes.Callvirt, getMapW); il.Emit(OpCodes.Stloc, locMapW);
            il.Emit(OpCodes.Ldloc, locMap); il.Emit(OpCodes.Callvirt, getMapH); il.Emit(OpCodes.Stloc, locMapH);

            il.Emit(OpCodes.Ldloc, locMapW); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);
            il.Emit(OpCodes.Ldloc, locMapH); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);
            il.Emit(OpCodes.Ldloc, locMapW); il.Emit(OpCodes.Ldc_I4, MaxSanityDimension); il.Emit(OpCodes.Bgt, fail);
            il.Emit(OpCodes.Ldloc, locMapH); il.Emit(OpCodes.Ldc_I4, MaxSanityDimension); il.Emit(OpCodes.Bgt, fail);

            // Verify source colors array length >= mapW * mapH
            il.Emit(OpCodes.Ldloc, locColors); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locMapW); il.Emit(OpCodes.Ldloc, locMapH); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Blt, fail);

            // copyW = min(mapW, maxWidth), copyH = min(mapH, maxHeight)
            il.Emit(OpCodes.Ldloc, locMapW); il.Emit(OpCodes.Stloc, locCopyW);
            il.Emit(OpCodes.Ldloc, locCopyW); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ble, keepW);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stloc, locCopyW);
            il.MarkLabel(keepW);

            il.Emit(OpCodes.Ldloc, locMapH); il.Emit(OpCodes.Stloc, locCopyH);
            il.Emit(OpCodes.Ldloc, locCopyH); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ble, keepH);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Stloc, locCopyH);
            il.MarkLabel(keepH);

            // totalCells = copyW * copyH; verify dstRgb.Length >= totalCells * 3
            il.Emit(OpCodes.Ldloc, locCopyW); il.Emit(OpCodes.Ldloc, locCopyH); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, locTotalCells);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locTotalCells); il.Emit(OpCodes.Ldc_I4_3); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Blt, fail);

            // Fast contiguous copy when copyH == mapH (normal path)
            il.Emit(OpCodes.Ldloc, locCopyH);
            il.Emit(OpCodes.Ldloc, locMapH);
            il.Emit(OpCodes.Bne_Un, clampedLoop);

            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locIdx);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locDstIdx);
            il.Emit(OpCodes.Br, fastCond);

            il.MarkLabel(fastBody);
            il.Emit(OpCodes.Ldloc, locColors);
            il.Emit(OpCodes.Ldloc, locIdx);
            il.Emit(OpCodes.Ldelema, vec3Type);
            il.Emit(OpCodes.Ldobj, vec3Type);
            il.Emit(OpCodes.Stloc, locVec);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldloca, locVec);
            il.Emit(OpCodes.Ldfld, v3X);
            il.Emit(OpCodes.Stelem_R4);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloca, locVec);
            il.Emit(OpCodes.Ldfld, v3Y);
            il.Emit(OpCodes.Stelem_R4);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloca, locVec);
            il.Emit(OpCodes.Ldfld, v3Z);
            il.Emit(OpCodes.Stelem_R4);

            il.Emit(OpCodes.Ldloc, locDstIdx); il.Emit(OpCodes.Ldc_I4_3); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locDstIdx);
            il.Emit(OpCodes.Ldloc, locIdx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locIdx);

            il.MarkLabel(fastCond);
            il.Emit(OpCodes.Ldloc, locIdx);
            il.Emit(OpCodes.Ldloc, locTotalCells);
            il.Emit(OpCodes.Blt, fastBody);
            il.Emit(OpCodes.Br, copyDone);

            // Clamped-height column-by-column copy when mapH > maxHeight
            il.MarkLabel(clampedLoop);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locDstIdx);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Br, xCond);

            il.MarkLabel(xBody);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locMapH); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locColBase);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locY);
            il.Emit(OpCodes.Br, yCond);

            il.MarkLabel(yBody);
            il.Emit(OpCodes.Ldloc, locColors);
            il.Emit(OpCodes.Ldloc, locColBase);
            il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldelema, vec3Type);
            il.Emit(OpCodes.Ldobj, vec3Type);
            il.Emit(OpCodes.Stloc, locVec);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldloca, locVec);
            il.Emit(OpCodes.Ldfld, v3X);
            il.Emit(OpCodes.Stelem_R4);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloca, locVec);
            il.Emit(OpCodes.Ldfld, v3Y);
            il.Emit(OpCodes.Stelem_R4);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDstIdx);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloca, locVec);
            il.Emit(OpCodes.Ldfld, v3Z);
            il.Emit(OpCodes.Stelem_R4);

            il.Emit(OpCodes.Ldloc, locDstIdx); il.Emit(OpCodes.Ldc_I4_3); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locDstIdx);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);

            il.MarkLabel(yCond);
            il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Ldloc, locCopyH);
            il.Emit(OpCodes.Blt, yBody);

            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);
            il.MarkLabel(xCond);
            il.Emit(OpCodes.Ldloc, locX);
            il.Emit(OpCodes.Ldloc, locCopyW);
            il.Emit(OpCodes.Blt, xBody);

            // Publish area metadata + GlobalBrightness
            il.MarkLabel(copyDone);
            il.Emit(OpCodes.Ldloc, locEngine);
            il.Emit(OpCodes.Ldfld, activeAreaField);
            il.Emit(OpCodes.Stloc, locArea);

            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloca, locArea); il.Emit(OpCodes.Ldfld, rectX); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldloca, locArea); il.Emit(OpCodes.Ldfld, rectY); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldloc, locCopyW); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Ldloc, locCopyH); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)8); il.Emit(OpCodes.Call, getGlobalBrightness); il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(fail);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (CopyLightMapRgbDelegate)dm.CreateDelegate(typeof(CopyLightMapRgbDelegate));
        }
    }
}
