using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Label = System.Reflection.Emit.Label;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Caches the XNA 4 SpriteBatch queue(s) produced by TileDrawing.PostDrawTiles(bool solidLayer)
    /// on the first render of each 60 Hz simulation tick and replays them on subsequent high-FPS
    /// renders of the same tick with a world-space camera translation matrix.
    ///
    /// Covers swaying grass, vines, trees, banners, multi-tiles, pylons, trophies, and unshaded
    /// nature passes while automatically bypassing caching whenever custom shaders (painted nature,
    /// dyed display dolls/hat racks), tile/tile2 target commits, or >8192 sprites occur.
    ///
    /// While the sun is low, NextNatureRenderer draws trees, grass and sunflowers through
    /// Main.spriteBuffer (DrawWithLitNatureShader) instead of SpriteBatch. The queue capture cannot
    /// see those draws, so such a pass is never cached; replaying it would drop the foliage.
    /// </summary>
    internal static class PostDrawTilesCacheHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const int MaxBatchesPerSlot = 2;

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
            out int sortMode,
            out object customEffect);

        private delegate bool ReplayBatchDelegate(
            float dx,
            float dy,
            Array srcSprites,
            Array srcTextures,
            int count);

        private sealed class BatchBuffer
        {
            public readonly Array Sprites;
            public readonly Array Textures;
            public readonly GpuSpriteVertexCache GpuCache;
            public bool UsesGpu;
            public int Count;
            public int PrevCount;

            public BatchBuffer(Type spriteElem, Type texElem, bool enableGpu)
            {
                Sprites = Array.CreateInstance(spriteElem, DustCachePolicy.MaxCachedSprites);
                Textures = Array.CreateInstance(texElem, DustCachePolicy.MaxCachedSprites);
                GpuCache = enableGpu ? new GpuSpriteVertexCache() : null;
            }

            public void ClearTextures(bool disposeGpu = false)
            {
                if (PrevCount > 0)
                {
                    Array.Clear(Textures, 0, Math.Min(PrevCount, Textures.Length));
                }
                GpuCache?.Clear(disposeGpu);
                UsesGpu = false;
                Count = 0;
                PrevCount = 0;
            }
        }

        private sealed class LayerSlot
        {
            public readonly BatchBuffer[] Batches;
            public bool Valid;
            public int BatchCount;
            public uint Tick;
            public int W, H, Gen, DeviceGen;
            public float ScreenX, ScreenY;

            public LayerSlot(Type spriteElem, Type texElem, bool enableGpu)
            {
                Batches = new BatchBuffer[MaxBatchesPerSlot];
                for (int i = 0; i < MaxBatchesPerSlot; i++)
                    Batches[i] = new BatchBuffer(spriteElem, texElem, enableGpu);
                DeviceGen = -1;
            }

            public void Clear(bool disposeGpu = false)
            {
                Valid = false;
                BatchCount = 0;
                for (int i = 0; i < Batches.Length; i++)
                    Batches[i].ClearTextures(disposeGpu);
            }
        }

        private static bool _installed;
        public static bool Installed => _installed;

        private static ReadFrameStateDelegate _readFrameState;
        private static ReadQueueStateDelegate _readQueueState;
        private static ReplayBatchDelegate _replayBatch;

        private static LayerSlot _nonSolidSlot;

        private static bool _inPostDraw;
        private static LayerSlot _activeSlot;
        private static int _captureBatchCount;
        private static bool _captureAborted;
        private static uint _captureTick;
        private static int _captureW, _captureH, _captureGen, _captureDeviceGen;
        private static float _captureScreenX, _captureScreenY;

        private static int _invalidateVersion;

        // Diagnostics
        public static long Captures;
        public static long Replays;
        public static long Bypassed;

        public static void Invalidate()
        {
            _invalidateVersion++;
            if (_nonSolidSlot != null) _nonSolidSlot.Valid = false;
        }

        public static void Reset(bool disposeGpu = false)
        {
            _invalidateVersion++;
            _inPostDraw = false;
            _activeSlot = null;
            _nonSolidSlot?.Clear(disposeGpu);
        }

        public static void ResetStats()
        {
            Captures = 0;
            Replays = 0;
            Bypassed = 0;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (_installed || harmony == null || terrariaAsm == null) return;

            try
            {
                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                Type tdType = terrariaAsm.GetType("Terraria.GameContent.Drawing.TileDrawing", false);
                MethodInfo postDraw = tdType?.GetMethod("PostDrawTiles", InstAny, null, new[] { typeof(bool) }, null);
                FieldInfo sbField = mainType?.GetField("spriteBatch", StaticAny);
                if (mainType == null || tdType == null || postDraw == null || sbField == null)
                {
                    StubLogger.Warn("PostDrawCache: TileDrawing.PostDrawTiles(bool) or spriteBatch not found; skipped.");
                    return;
                }

                Type sbType = sbField.FieldType;
                FieldInfo queueField = sbType.GetField("spriteQueue", InstAny);
                FieldInfo texField = sbType.GetField("spriteTextures", InstAny);
                FieldInfo countField = sbType.GetField("spriteQueueCount", InstAny);
                FieldInfo sortModeField = sbType.GetField("spriteSortMode", InstAny);
                FieldInfo effectField = sbType.GetField("customEffect", InstAny);
                MethodInfo sbEnd = sbType.GetMethod("End", InstAny, null, Type.EmptyTypes, null);
                if (queueField == null || texField == null || countField == null || sortModeField == null || sbEnd == null)
                {
                    StubLogger.Warn("PostDrawCache: XNA SpriteBatch queue fields not found; skipped.");
                    return;
                }

                // Without this hook a lit-shader pass would be cached with its foliage missing.
                MethodInfo drawLitNature = terrariaAsm.GetType("Terraria.GameContent.Drawing.NextNatureRenderer", false)
                    ?.GetMethod("DrawWithLitNatureShader", InstAny);
                if (drawLitNature == null)
                {
                    StubLogger.Warn("PostDrawCache: NextNatureRenderer.DrawWithLitNatureShader not found; skipped.");
                    return;
                }

                _readFrameState = BuildReadFrameState(mainType);
                _readQueueState = BuildReadQueueState(mainType, sbField, queueField, texField, countField, sortModeField, effectField);
                _replayBatch = BuildReplayBatch(mainType, sbField, queueField, texField, countField);

                if (_readFrameState == null || _readQueueState == null || _replayBatch == null)
                {
                    StubLogger.Warn($"PostDrawCache: failed to compile delegates (frame={_readFrameState != null}, queue={_readQueueState != null}, replay={_replayBatch != null}); skipped.");
                    return;
                }

                Type spriteElem = queueField.FieldType.GetElementType();
                Type texElem = texField.FieldType.GetElementType();
                bool gpuReady = GpuSpriteVertexCache.EnsureInitialized(mainType, sbField, queueField, texField);
                _nonSolidSlot = new LayerSlot(spriteElem, texElem, gpuReady);

                // Patched first: if this fails, no caching hook is left active without it.
                harmony.Patch(
                    drawLitNature,
                    prefix: new HarmonyMethod(typeof(PostDrawTilesCacheHooks), nameof(DrawWithLitNatureShaderPrefix)));

                harmony.Patch(
                    postDraw,
                    prefix: new HarmonyMethod(typeof(PostDrawTilesCacheHooks), nameof(PostDrawTilesPrefix)),
                    finalizer: new HarmonyMethod(typeof(PostDrawTilesCacheHooks), nameof(PostDrawTilesFinalizer)));

                harmony.Patch(
                    sbEnd,
                    prefix: new HarmonyMethod(typeof(PostDrawTilesCacheHooks), nameof(SpriteBatchEndPrefix)));

                _installed = true;
                StubLogger.Info($"PostDrawCache: installed same-tick PostDrawTiles replay (effectGuard={effectField != null}, maxBatches={MaxBatchesPerSlot}, gpuVertexCache={gpuReady}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("PostDrawCache: failed to install hooks: " + ex.Message);
            }
        }

        private static bool PostDrawTilesPrefix(bool solidLayer)
        {
            // Only cache the non-solid pass (grass/vines/trees/banners/multi-tiles).
            // The solid pass draws Display Dolls & Hat Racks (which can use Strange Dyes) and is <0.06ms.
            if (solidLayer || GraphicsDeviceHooks.Recovery.IsRecovering) return true;

            try
            {
                LayerSlot slot = _nonSolidSlot;
                if (slot == null) return true;

                _readFrameState(out uint tick, out bool menu, out int w, out int h, out float sx, out float sy);
                int deviceGen = GraphicsDeviceHooks.Recovery.Generation;
                int gen = deviceGen ^ (_invalidateVersion << 16);

                if (slot.DeviceGen != deviceGen)
                {
                    slot.Clear(disposeGpu: true);
                    slot.DeviceGen = deviceGen;
                }

                if (DustCachePolicy.CanReplay(
                    slot.Valid, menu,
                    slot.Tick, tick,
                    slot.W, slot.H, w, h,
                    slot.Gen, gen,
                    slot.ScreenX, slot.ScreenY, sx, sy))
                {
                    float dx = slot.ScreenX - sx;
                    float dy = slot.ScreenY - sy;
                    bool allOk = true;
                    for (int i = 0; i < slot.BatchCount; i++)
                    {
                        BatchBuffer buf = slot.Batches[i];
                        if (buf.Count <= 0) continue;
                        bool ok = buf.UsesGpu && buf.GpuCache != null
                            ? buf.GpuCache.Replay(dx, dy, deviceGen)
                            : _replayBatch(dx, dy, buf.Sprites, buf.Textures, buf.Count);
                        if (!ok)
                        {
                            allOk = false;
                            break;
                        }
                    }

                    if (allOk)
                    {
                        Replays++;
                        return false;
                    }
                    slot.Valid = false;
                }

                _activeSlot = slot;
                _inPostDraw = true;
                _captureBatchCount = 0;
                _captureAborted = false;
                _captureTick = tick;
                _captureW = w;
                _captureH = h;
                _captureGen = gen;
                _captureDeviceGen = deviceGen;
                _captureScreenX = sx;
                _captureScreenY = sy;
                return true;
            }
            catch
            {
                _inPostDraw = false;
                _activeSlot = null;
                return true;
            }
        }

        /// <summary>The lit nature shader draws outside SpriteBatch, so this pass cannot be replayed.</summary>
        private static void DrawWithLitNatureShaderPrefix()
        {
            if (_inPostDraw) _captureAborted = true;
        }

        private static void SpriteBatchEndPrefix()
        {
            if (!_inPostDraw || _captureAborted) return;

            try
            {
                _readQueueState(out Array sprites, out Array textures, out int count, out int sortMode, out object customEffect);
                if (sortMode != 0 || customEffect != null || count < 0 || count > DustCachePolicy.MaxCachedSprites
                    || _captureBatchCount >= MaxBatchesPerSlot
                    || sprites == null || textures == null
                    || sprites.Length < count || textures.Length < count)
                {
                    _captureAborted = true;
                    return;
                }

                BatchBuffer buf = _activeSlot.Batches[_captureBatchCount];
                if (count == 0)
                {
                    buf.ClearTextures(disposeGpu: false);
                    buf.Count = 0;
                }
                else if (buf.GpuCache != null && GpuSpriteVertexCache.IsAvailable
                    && buf.GpuCache.Capture(sprites, textures, count, _captureDeviceGen))
                {
                    if (buf.PrevCount > 0)
                    {
                        Array.Clear(buf.Textures, 0, Math.Min(buf.PrevCount, buf.Textures.Length));
                        buf.PrevCount = 0;
                    }
                    buf.UsesGpu = true;
                    buf.Count = count;
                }
                else
                {
                    buf.GpuCache?.Clear(disposeGpu: false);
                    buf.UsesGpu = false;
                    Array.Copy(sprites, 0, buf.Sprites, 0, count);
                    Array.Copy(textures, 0, buf.Textures, 0, count);
                    if (buf.PrevCount > count)
                    {
                        Array.Clear(buf.Textures, count, buf.PrevCount - count);
                    }
                    buf.Count = count;
                    buf.PrevCount = count;
                }
                _captureBatchCount++;
            }
            catch
            {
                _captureAborted = true;
            }
        }

        private static Exception PostDrawTilesFinalizer(Exception __exception)
        {
            if (!_inPostDraw) return __exception;
            _inPostDraw = false;
            LayerSlot slot = _activeSlot;
            _activeSlot = null;

            if (slot == null) return __exception;

            if (__exception == null && !_captureAborted && _captureBatchCount > 0)
            {
                slot.Valid = true;
                slot.BatchCount = _captureBatchCount;
                slot.Tick = _captureTick;
                slot.W = _captureW;
                slot.H = _captureH;
                slot.Gen = _captureGen;
                slot.DeviceGen = _captureDeviceGen;
                slot.ScreenX = _captureScreenX;
                slot.ScreenY = _captureScreenY;
                Captures++;
            }
            else
            {
                slot.Valid = false;
                Bypassed++;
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
                "PostDrawCache_ReadFrameState",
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
            FieldInfo sortModeField,
            FieldInfo effectField)
        {
            var dm = new DynamicMethod(
                "PostDrawCache_ReadQueueState",
                typeof(void),
                new[]
                {
                    typeof(Array).MakeByRefType(),
                    typeof(Array).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(object).MakeByRefType()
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
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            if (effectField != null)
            {
                il.Emit(OpCodes.Ldloc, locSb);
                il.Emit(OpCodes.Ldfld, effectField);
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
            }
            il.Emit(OpCodes.Stind_Ref);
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

            var dm = new DynamicMethod(
                "PostDrawCache_ReplayBatch",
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

            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Stloc, locSb);

            il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, queueField); il.Emit(OpCodes.Stloc, locDstSprites);
            il.Emit(OpCodes.Ldloc, locSb); il.Emit(OpCodes.Ldfld, texField); il.Emit(OpCodes.Stloc, locDstTextures);

            il.Emit(OpCodes.Ldloc, locDstSprites); il.Emit(OpCodes.Brfalse, tooSmall);
            il.Emit(OpCodes.Ldloc, locDstTextures); il.Emit(OpCodes.Brfalse, tooSmall);
            il.Emit(OpCodes.Ldloc, locDstSprites); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Blt, tooSmall);
            il.Emit(OpCodes.Ldloc, locDstTextures); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Blt, tooSmall);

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
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, locDstSprites); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Call, arrayCopy);

            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, locDstTextures); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Call, arrayCopy);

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
