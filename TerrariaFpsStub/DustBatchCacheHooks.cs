using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Caches the XNA 4 SpriteBatch queue produced by Main.DrawDust on the first render of each
    /// 60 Hz simulation tick and replays it on subsequent high-FPS renders of the same tick using
    /// a world-space camera translation matrix (cachedScreenPos - curScreenPos) * Main.Transform.
    ///
    /// Eliminates redundant 6,000-slot Main.dust[] scans, Lighting.GetColor, Dust.GetAlpha, and
    /// per-particle SpriteBatch.Draw calls across same-tick frames while preserving exact visuals
    /// for all dust types, zoom levels, and gravity inversions. Automatically bypasses caching on
    /// ticks with dyed dust (ArmorShaderData mid-loop flushes) or >8192 sprites.
    /// </summary>
    internal static class DustBatchCacheHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private delegate void ReadFrameStateDelegate(
            out uint updateCount,
            out bool gameMenu,
            out int screenW,
            out int screenH,
            out float screenX,
            out float screenY);

        private delegate void ReadQueueStateDelegate(
            out Array sprites,
            out Array textures,
            out int count,
            out int sortMode);

        private delegate bool ReplayBatchDelegate(
            float dx,
            float dy,
            Array srcSprites,
            Array srcTextures,
            int count);

        private static bool _installed;
        public static bool Installed => _installed;
        public static bool IsCacheValidForReplay => _installed && _cachedValid;

        // Whether a capture works is only known after drawing, so predict it from the previous attempt.
        // Ticks with dyed dust bypass the cache and keep interpolating every frame.
        private static bool _lastCaptureSucceeded = true;
        public static bool ExpectsCapture => _installed && _lastCaptureSucceeded;

        private static ReadFrameStateDelegate _readFrameState;
        private static ReadQueueStateDelegate _readQueueState;
        private static ReplayBatchDelegate _replayBatch;

        private static Array _cachedSprites;
        private static Array _cachedTextures;
        private static GpuSpriteVertexCache _gpuCache;
        private static bool _cachedValid;
        private static bool _cachedUsesGpu;
        private static int _cachedCount;
        private static int _prevCachedCount;
        private static uint _cachedTick;
        private static int _cachedW, _cachedH, _cachedGen;
        private static float _cachedScreenX, _cachedScreenY;

        private static bool _inDrawDust;
        private static int _endCount;
        private static int _capturedCount;
        private static bool _captureUsesGpu;
        private static uint _captureTick;
        private static int _captureW, _captureH, _captureGen;
        private static float _captureScreenX, _captureScreenY;

        // Diagnostics
        public static long DustCaptures;
        public static long DustReplays;
        public static long DustBypassed;

        public static void Reset(bool disposeGpu = false)
        {
            _cachedValid = false;
            _cachedUsesGpu = false;
            _inDrawDust = false;
            _gpuCache?.Clear(disposeGpu);
            if (_cachedTextures != null && _prevCachedCount > 0)
            {
                Array.Clear(_cachedTextures, 0, Math.Min(_prevCachedCount, _cachedTextures.Length));
            }
            _cachedCount = 0;
            _prevCachedCount = 0;
        }

        public static void ResetStats()
        {
            DustCaptures = 0;
            DustReplays = 0;
            DustBypassed = 0;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (_installed || harmony == null || terrariaAsm == null) return;

            try
            {
                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                MethodInfo drawDust = mainType?.GetMethod("DrawDust", InstAny, null, Type.EmptyTypes, null);
                FieldInfo sbField = mainType?.GetField("spriteBatch", StaticAny);
                if (mainType == null || drawDust == null || sbField == null)
                {
                    StubLogger.Warn("DustCache: Main.DrawDust or spriteBatch not found; skipped.");
                    return;
                }

                Type sbType = sbField.FieldType;
                FieldInfo queueField = sbType.GetField("spriteQueue", InstAny);
                FieldInfo texField = sbType.GetField("spriteTextures", InstAny);
                FieldInfo countField = sbType.GetField("spriteQueueCount", InstAny);
                FieldInfo sortModeField = sbType.GetField("spriteSortMode", InstAny);
                MethodInfo sbEnd = sbType.GetMethod("End", InstAny, null, Type.EmptyTypes, null);
                if (queueField == null || texField == null || countField == null || sortModeField == null || sbEnd == null)
                {
                    StubLogger.Warn("DustCache: XNA SpriteBatch queue fields not found; skipped.");
                    return;
                }

                _readFrameState = BuildReadFrameState(mainType);
                _readQueueState = BuildReadQueueState(mainType, sbField, queueField, texField, countField, sortModeField);
                _replayBatch = BuildReplayBatch(mainType, sbField, queueField, texField, countField);

                if (_readFrameState == null || _readQueueState == null || _replayBatch == null)
                {
                    StubLogger.Warn($"DustCache: failed to compile delegates (frame={_readFrameState != null}, queue={_readQueueState != null}, replay={_replayBatch != null}); skipped.");
                    return;
                }

                _cachedSprites = Array.CreateInstance(queueField.FieldType.GetElementType(), DustCachePolicy.MaxCachedSprites);
                _cachedTextures = Array.CreateInstance(texField.FieldType.GetElementType(), DustCachePolicy.MaxCachedSprites);

                bool gpuReady = GpuSpriteVertexCache.EnsureInitialized(mainType, sbField, queueField, texField);
                if (gpuReady)
                {
                    _gpuCache = new GpuSpriteVertexCache();
                }

                harmony.Patch(
                    drawDust,
                    prefix: new HarmonyMethod(typeof(DustBatchCacheHooks), nameof(DrawDustPrefix)),
                    finalizer: new HarmonyMethod(typeof(DustBatchCacheHooks), nameof(DrawDustFinalizer)));

                harmony.Patch(
                    sbEnd,
                    prefix: new HarmonyMethod(typeof(DustBatchCacheHooks), nameof(SpriteBatchEndPrefix)));

                _installed = true;
                StubLogger.Info($"DustCache: installed same-tick dust replay (capacity={DustCachePolicy.MaxCachedSprites}, gpuVertexCache={gpuReady}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("DustCache: failed to install hooks: " + ex.Message);
            }
        }

        private static bool DrawDustPrefix()
        {
            if (GraphicsDeviceHooks.Recovery.IsRecovering) return true;
            try
            {
                _readFrameState(out uint tick, out bool menu, out int w, out int h, out float sx, out float sy);
                int gen = GraphicsDeviceHooks.Recovery.Generation;

                if (gen != _cachedGen && (_prevCachedCount > 0 || (_gpuCache != null && _gpuCache.HasData)))
                {
                    _gpuCache?.Clear(disposeGpu: true);
                    Reset();
                }

                if (DustCachePolicy.CanReplay(
                    _cachedValid, menu,
                    _cachedTick, tick,
                    _cachedW, _cachedH, w, h,
                    _cachedGen, gen,
                    _cachedScreenX, _cachedScreenY, sx, sy))
                {
                    if (_cachedCount == 0)
                    {
                        DustReplays++;
                        return false;
                    }

                    float dx = _cachedScreenX - sx;
                    float dy = _cachedScreenY - sy;
                    bool replayed = _cachedUsesGpu && _gpuCache != null
                        ? _gpuCache.Replay(dx, dy, gen)
                        : _replayBatch(dx, dy, _cachedSprites, _cachedTextures, _cachedCount);

                    if (replayed)
                    {
                        DustReplays++;
                        return false;
                    }

                    _cachedValid = false;
                }

                _inDrawDust = true;
                _endCount = 0;
                _capturedCount = -1;
                _captureUsesGpu = false;
                _captureTick = tick;
                _captureW = w;
                _captureH = h;
                _captureGen = gen;
                _captureScreenX = sx;
                _captureScreenY = sy;
                return true;
            }
            catch
            {
                _inDrawDust = false;
                _cachedValid = false;
                return true;
            }
        }

        private static void SpriteBatchEndPrefix()
        {
            if (!_inDrawDust) return;

            try
            {
                if (_endCount == 0)
                {
                    _readQueueState(out Array sprites, out Array textures, out int count, out int sortMode);
                    if (sortMode == 0 && count >= 0 && count <= DustCachePolicy.MaxCachedSprites
                        && sprites != null && textures != null
                        && sprites.Length >= count && textures.Length >= count)
                    {
                        if (count == 0)
                        {
                            _gpuCache?.Clear(disposeGpu: false);
                            if (_prevCachedCount > 0)
                            {
                                Array.Clear(_cachedTextures, 0, Math.Min(_prevCachedCount, _cachedTextures.Length));
                                _prevCachedCount = 0;
                            }
                            _captureUsesGpu = _gpuCache != null && GpuSpriteVertexCache.IsAvailable;
                            _capturedCount = 0;
                        }
                        else if (_gpuCache != null && GpuSpriteVertexCache.IsAvailable
                            && _gpuCache.Capture(sprites, textures, count, _captureGen))
                        {
                            if (_prevCachedCount > 0)
                            {
                                Array.Clear(_cachedTextures, 0, Math.Min(_prevCachedCount, _cachedTextures.Length));
                                _prevCachedCount = 0;
                            }
                            _captureUsesGpu = true;
                            _capturedCount = count;
                        }
                        else
                        {
                            _gpuCache?.Clear(disposeGpu: false);
                            _captureUsesGpu = false;
                            Array.Copy(sprites, 0, _cachedSprites, 0, count);
                            Array.Copy(textures, 0, _cachedTextures, 0, count);
                            if (_prevCachedCount > count)
                            {
                                Array.Clear(_cachedTextures, count, _prevCachedCount - count);
                            }
                            _capturedCount = count;
                        }
                    }
                }
                _endCount++;
            }
            catch
            {
                _capturedCount = -1;
                _endCount = 2;
            }
        }

        private static Exception DrawDustFinalizer(Exception __exception)
        {
            if (!_inDrawDust) return __exception;
            _inDrawDust = false;

            _lastCaptureSucceeded = __exception == null && _endCount == 1 && _capturedCount >= 0;
            if (_lastCaptureSucceeded)
            {
                _cachedValid = true;
                _cachedUsesGpu = _captureUsesGpu;
                _cachedCount = _capturedCount;
                if (!_captureUsesGpu)
                {
                    _prevCachedCount = _capturedCount;
                }
                _cachedTick = _captureTick;
                _cachedW = _captureW;
                _cachedH = _captureH;
                _cachedGen = _captureGen;
                _cachedScreenX = _captureScreenX;
                _cachedScreenY = _captureScreenY;
                DustCaptures++;
            }
            else
            {
                _cachedValid = false;
                _cachedUsesGpu = false;
                _gpuCache?.Clear(disposeGpu: false);
                DustBypassed++;
            }

            return __exception;
        }

        private static ReadFrameStateDelegate BuildReadFrameState(Type mainType)
        {
            MethodInfo updGetter = mainType.GetProperty("GameUpdateCount", StaticAny)?.GetGetMethod(true);
            FieldInfo updField = updGetter == null ? mainType.GetField("GameUpdateCount", StaticAny) : null;
            FieldInfo menuField = mainType.GetField("gameMenu", StaticAny);
            FieldInfo swField = mainType.GetField("screenWidth", StaticAny);
            FieldInfo shField = mainType.GetField("screenHeight", StaticAny);
            FieldInfo spField = mainType.GetField("screenPosition", StaticAny);
            FieldInfo vxField = spField?.FieldType.GetField("X", InstAny);
            FieldInfo vyField = spField?.FieldType.GetField("Y", InstAny);
            if ((updGetter == null && updField == null) || menuField == null || swField == null || shField == null
                || spField == null || vxField == null || vyField == null)
                return null;

            var dm = new DynamicMethod(
                "DustCache_ReadFrameState",
                typeof(void),
                new[]
                {
                    typeof(uint).MakeByRefType(),
                    typeof(bool).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType()
                },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            if (updGetter != null) il.Emit(OpCodes.Call, updGetter);
            else il.Emit(OpCodes.Ldsfld, updField);
            il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldsfld, menuField); il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldsfld, swField); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldsfld, shField); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldsflda, spField); il.Emit(OpCodes.Ldfld, vxField); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldsflda, spField); il.Emit(OpCodes.Ldfld, vyField); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ret);

            return (ReadFrameStateDelegate)dm.CreateDelegate(typeof(ReadFrameStateDelegate));
        }

        private static ReadQueueStateDelegate BuildReadQueueState(
            Type mainType,
            FieldInfo sbField,
            FieldInfo queueField,
            FieldInfo texField,
            FieldInfo countField,
            FieldInfo sortModeField)
        {
            var dm = new DynamicMethod(
                "DustCache_ReadQueueState",
                typeof(void),
                new[]
                {
                    typeof(Array).MakeByRefType(),
                    typeof(Array).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType()
                },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locSb = il.DeclareLocal(sbField.FieldType);
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Stloc, locSb);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, queueField); il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, texField); il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, countField); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, sortModeField); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ret);

            return (ReadQueueStateDelegate)dm.CreateDelegate(typeof(ReadQueueStateDelegate));
        }

        private static ReplayBatchDelegate BuildReplayBatch(
            Type mainType,
            FieldInfo sbField,
            FieldInfo queueField,
            FieldInfo texField,
            FieldInfo countField)
        {
            FieldInfo rastField = mainType.GetField("Rasterizer", StaticAny);
            MethodInfo getDefaultSampler = mainType.GetProperty("DefaultSamplerState", StaticAny)?.GetGetMethod(true);
            MethodInfo getTransform = mainType.GetProperty("Transform", StaticAny)?.GetGetMethod(true);
            if (rastField == null || getDefaultSampler == null || getTransform == null)
                return null;

            Type sbType = sbField.FieldType;
            Assembly xnaGfx = sbType.Assembly;
            Assembly xnaCore = getTransform.ReturnType.Assembly;
            Type sortModeType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SpriteSortMode", false);
            Type blendType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BlendState", false);
            Type samplerType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SamplerState", false);
            Type depthType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.DepthStencilState", false);
            Type rastType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.RasterizerState", false);
            Type effectType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Effect", false);
            Type matrixType = getTransform.ReturnType;

            MethodInfo sbBegin = sbType.GetMethod("Begin", InstAny, null,
                new[] { sortModeType, blendType, samplerType, depthType, rastType, effectType, matrixType }, null);
            MethodInfo sbEnd = sbType.GetMethod("End", InstAny, null, Type.EmptyTypes, null);
            FieldInfo alphaBlend = blendType?.GetField("AlphaBlend", StaticAny);
            FieldInfo depthNone = depthType?.GetField("None", StaticAny);
            MethodInfo createTranslation = matrixType.GetMethod("CreateTranslation", StaticAny, null,
                new[] { typeof(float), typeof(float), typeof(float) }, null);
            MethodInfo matMul = matrixType.GetMethod("op_Multiply", StaticAny, null,
                new[] { matrixType, matrixType }, null);
            MethodInfo arrayCopy = typeof(Array).GetMethod("Copy", StaticAny, null,
                new[] { typeof(Array), typeof(int), typeof(Array), typeof(int), typeof(int) }, null);

            if (sbBegin == null || sbEnd == null || alphaBlend == null || depthNone == null
                || createTranslation == null || matMul == null || arrayCopy == null)
                return null;

            // bool Replay(float dx, float dy, Array srcSprites, Array srcTextures, int count)
            var dm = new DynamicMethod(
                "DustCache_ReplayBatch",
                typeof(bool),
                new[] { typeof(float), typeof(float), typeof(Array), typeof(Array), typeof(int) },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locSb = il.DeclareLocal(sbType);
            LocalBuilder locDstSprites = il.DeclareLocal(queueField.FieldType);
            LocalBuilder locDstTextures = il.DeclareLocal(texField.FieldType);
            LocalBuilder locOk = il.DeclareLocal(typeof(bool));

            Label tooSmall = il.DefineLabel();
            Label done = il.DefineLabel();

            // var sb = Main.spriteBatch;
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Stloc, locSb);

            // Check capacity BEFORE Begin so we never Begin/End an empty batch on fallback
            il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, queueField); il.Emit(OpCodes.Stloc, locDstSprites);
            il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, texField); il.Emit(OpCodes.Stloc, locDstTextures);

            il.Emit(OpCodes.Ldloc, locDstSprites); il.Emit(OpCodes.Brfalse, tooSmall);
            il.Emit(OpCodes.Ldloc, locDstTextures); il.Emit(OpCodes.Brfalse, tooSmall);
            il.Emit(OpCodes.Ldloc, locDstSprites); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Blt, tooSmall);
            il.Emit(OpCodes.Ldloc, locDstTextures); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Blt, tooSmall);

            // sb.Begin(Deferred, AlphaBlend, DefaultSamplerState, None, Rasterizer, null, CreateTranslation(dx, dy, 0) * Transform);
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldsfld, alphaBlend);
            il.Emit(OpCodes.Call, getDefaultSampler);
            il.Emit(OpCodes.Ldsfld, depthNone);
            il.Emit(OpCodes.Ldsfld, rastField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Call, createTranslation);
            il.Emit(OpCodes.Call, getTransform);
            il.Emit(OpCodes.Call, matMul);
            il.Emit(OpCodes.Callvirt, sbBegin);

            il.BeginExceptionBlock();
            // Array.Copy(srcSprites, 0, dstSprites, 0, count);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, locDstSprites); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Call, arrayCopy);

            // Array.Copy(srcTextures, 0, dstTextures, 0, count);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, locDstTextures); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Call, arrayCopy);

            // sb.spriteQueueCount = count;
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Stfld, countField);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, locOk);

            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Callvirt, sbEnd);
            il.EndExceptionBlock();

            il.Emit(OpCodes.Ldloc, locOk);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(tooSmall);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (ReplayBatchDelegate)dm.CreateDelegate(typeof(ReplayBatchDelegate));
        }
    }
}
