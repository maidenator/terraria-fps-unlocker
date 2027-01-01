using System;
using System.Reflection;
using System.Reflection.Emit;
using Label = System.Reflection.Emit.Label;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// True GPU VertexBuffer + IndexBuffer replay cache for captured XNA 4.0 SpriteBatch queues.
    ///
    /// On capture (once per 60 Hz simulation tick), expands SpriteBatch.SpriteInfo[0..count-1] into
    /// a pre-allocated VertexPositionColorTexture[] staging buffer using XNA 4.0's exact quad math,
    /// groups consecutive identical textures into draw runs, and uploads count * 4 vertices to a
    /// persistent GPU DynamicVertexBuffer ONCE (with SetDataOptions.Discard to avoid D3D9 stalls).
    ///
    /// On replay (subsequent high-FPS renders of the same tick), binds the GPU VertexBuffer + shared
    /// static quad IndexBuffer and draws each texture run directly via BasicEffect with
    /// World = Matrix.CreateTranslation(dx, dy, 0f) * Main.Transform and XNA SpriteBatch's exact
    /// -0.5f D3D9 half-pixel orthographic projection — zero per-frame vertex expansion and zero
    /// per-frame vertex uploads.
    /// </summary>
    internal sealed class GpuSpriteVertexCache
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const int MaxSprites = DustCachePolicy.MaxCachedSprites;
        private const int MaxVertices = MaxSprites * 4;
        private const int MaxIndices = MaxSprites * 6;

        private delegate object GetGraphicsDeviceDelegate();

        private delegate void CreateSharedResourcesDelegate(
            object gd,
            short[] indexData,
            out object indexBuffer,
            out object basicEffect,
            out object effectPass);

        private delegate object CreateVertexBufferDelegate(object gd, int vertexCount);

        private delegate bool IsBufferUsableDelegate(object dvb);

        private delegate bool IsResourceValidDelegate(object resource);

        private delegate int ExpandAndUploadDelegate(
            object gd,
            object dvb,
            Array srcSprites,
            Array srcTextures,
            int count,
            Array stagingVerts,
            object[] runTex,
            int[] runStartQuad,
            int[] runQuadCount);

        private delegate void ReplayRunsDelegate(
            object gd,
            object dvb,
            object ib,
            object basicEffect,
            object effectPass,
            float dx,
            float dy,
            int vertexCount,
            object[] runTex,
            int[] runStartQuad,
            int[] runQuadCount,
            int runCount);

        // Shared compiled XNA delegates & CPU staging buffers (draw thread only)
        private static bool _initAttempted;
        private static bool _available;
        private static GetGraphicsDeviceDelegate _getDevice;
        private static CreateSharedResourcesDelegate _createShared;
        private static CreateVertexBufferDelegate _createVertexBuffer;
        private static IsBufferUsableDelegate _isBufferUsable;
        private static IsResourceValidDelegate _isResourceValid;
        private static ExpandAndUploadDelegate _expandAndUpload;
        private static ReplayRunsDelegate _replayRuns;

        private static Array _stagingVertices;
        private static short[] _staticIndices;

        // Shared GPU resources (recreated on GraphicsDeviceHooks.Recovery.Generation change)
        private static object _sharedIndexBuffer;
        private static object _sharedBasicEffect;
        private static object _sharedEffectPass;
        private static object _sharedDevice;
        private static int _sharedGen = -1;

        // Diagnostics
        public static long GpuCaptures;
        public static long GpuReplays;
        public static long GpuFallbacks;

        // Per-instance GPU VertexBuffer + draw-run table
        private object _vertexBuffer;
        private object _instanceDevice;
        private int _instanceGen = -1;
        private readonly object[] _runTex = new object[MaxSprites];
        private readonly int[] _runStartQuad = new int[MaxSprites];
        private readonly int[] _runQuadCount = new int[MaxSprites];
        private int _runCount;
        private int _prevRunCount;
        private int _vertexCount;
        private bool _hasData;

        public static bool IsAvailable => _available;
        public bool HasData => _hasData;

        public static void ResetStats()
        {
            GpuCaptures = 0;
            GpuReplays = 0;
            GpuFallbacks = 0;
        }

        public static bool EnsureInitialized(Type mainType, FieldInfo sbField, FieldInfo queueField, FieldInfo texField)
        {
            if (_initAttempted) return _available;
            _initAttempted = true;

            try
            {
                if (mainType == null || sbField == null || queueField == null || texField == null)
                    return false;

                Type sbType = sbField.FieldType;
                Assembly xnaGfx = sbType.Assembly;
                Type spriteInfoType = queueField.FieldType.GetElementType();
                Type tex2dType = texField.FieldType.GetElementType();
                Type gdType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.GraphicsDevice", false);
                Type vbType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.VertexBuffer", false);
                Type dvbType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.DynamicVertexBuffer", false);
                Type ibType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.IndexBuffer", false);
                Type vpctType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.VertexPositionColorTexture", false);
                Type basicEffectType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BasicEffect", false);
                Type gfxResType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.GraphicsResource", false);

                if (spriteInfoType == null || tex2dType == null || gdType == null || vbType == null
                    || dvbType == null || ibType == null || vpctType == null || basicEffectType == null
                    || gfxResType == null)
                {
                    StubLogger.Warn("GpuSpriteCache: missing required XNA 4.0 graphics types; falling back to SpriteBatch replay.");
                    return false;
                }

                _getDevice = BuildGetGraphicsDevice(mainType, sbField, sbType);
                _createShared = BuildCreateSharedResources(xnaGfx, gdType, ibType, basicEffectType);
                _createVertexBuffer = BuildCreateVertexBuffer(xnaGfx, gdType, dvbType, vpctType);
                _isBufferUsable = BuildIsBufferUsable(dvbType);
                _isResourceValid = BuildIsResourceValid(gfxResType);
                _expandAndUpload = BuildExpandAndUpload(xnaGfx, gdType, vbType, dvbType, spriteInfoType, tex2dType, vpctType);
                _replayRuns = BuildReplayRuns(mainType, xnaGfx, gdType, vbType, ibType, basicEffectType, tex2dType);

                if (_getDevice == null || _createShared == null || _createVertexBuffer == null
                    || _isBufferUsable == null || _isResourceValid == null
                    || _expandAndUpload == null || _replayRuns == null)
                {
                    StubLogger.Warn(
                        $"GpuSpriteCache: delegate compile failed (gd={_getDevice != null}, shared={_createShared != null}, vb={_createVertexBuffer != null}, usable={_isBufferUsable != null}, valid={_isResourceValid != null}, expand={_expandAndUpload != null}, replay={_replayRuns != null}); falling back to SpriteBatch replay.");
                    return false;
                }

                _stagingVertices = Array.CreateInstance(vpctType, MaxVertices);
                _staticIndices = BuildQuadIndices(MaxSprites);
                _available = true;
                StubLogger.Info($"GpuSpriteCache: initialized GPU VertexBuffer replay (maxSprites={MaxSprites}, maxVerts={MaxVertices}).");
                return true;
            }
            catch (Exception ex)
            {
                StubLogger.Warn("GpuSpriteCache: initialization failed; falling back to SpriteBatch replay: " + ex.Message);
                _available = false;
                return false;
            }
        }

        private static short[] BuildQuadIndices(int quadCount)
        {
            var indices = new short[quadCount * 6];
            for (int q = 0; q < quadCount; q++)
            {
                int iBase = q * 6;
                int vBase = q * 4;
                indices[iBase + 0] = (short)(vBase + 0);
                indices[iBase + 1] = (short)(vBase + 1);
                indices[iBase + 2] = (short)(vBase + 2);
                indices[iBase + 3] = (short)(vBase + 0);
                indices[iBase + 4] = (short)(vBase + 2);
                indices[iBase + 5] = (short)(vBase + 3);
            }
            return indices;
        }

        /// <summary>
        /// Clears cached sprite/texture references without disposing GPU buffers unless requested.
        /// </summary>
        public void Clear(bool disposeGpu = false)
        {
            _hasData = false;
            _vertexCount = 0;
            _runCount = 0;
            if (_prevRunCount > 0)
            {
                Array.Clear(_runTex, 0, Math.Min(_prevRunCount, _runTex.Length));
                _prevRunCount = 0;
            }
            if (disposeGpu)
            {
                DisposeInstanceBuffer();
            }
        }

        public static void DisposeShared()
        {
            SafeDispose(_sharedIndexBuffer);
            SafeDispose(_sharedBasicEffect);
            _sharedIndexBuffer = null;
            _sharedBasicEffect = null;
            _sharedEffectPass = null;
            _sharedDevice = null;
            _sharedGen = -1;
        }

        private void DisposeInstanceBuffer()
        {
            SafeDispose(_vertexBuffer);
            _vertexBuffer = null;
            _instanceDevice = null;
            _instanceGen = -1;
        }

        private static void SafeDispose(object resource)
        {
            if (resource is IDisposable d)
            {
                try { d.Dispose(); } catch { }
            }
        }

        private static bool EnsureSharedResources(object gd, int deviceGen)
        {
            if (_sharedGen != deviceGen
                || !ReferenceEquals(_sharedDevice, gd)
                || !_isResourceValid(_sharedIndexBuffer)
                || !_isResourceValid(_sharedBasicEffect)
                || _sharedEffectPass == null)
            {
                DisposeShared();
                _createShared(gd, _staticIndices, out _sharedIndexBuffer, out _sharedBasicEffect, out _sharedEffectPass);
                if (_sharedIndexBuffer == null || _sharedBasicEffect == null || _sharedEffectPass == null)
                {
                    DisposeShared();
                    return false;
                }
                _sharedDevice = gd;
                _sharedGen = deviceGen;
            }
            return true;
        }

        private bool EnsureInstanceBuffer(object gd, int deviceGen)
        {
            if (_instanceGen != deviceGen
                || !ReferenceEquals(_instanceDevice, gd)
                || !_isBufferUsable(_vertexBuffer))
            {
                DisposeInstanceBuffer();
                _vertexBuffer = _createVertexBuffer(gd, MaxVertices);
                if (_vertexBuffer == null)
                {
                    return false;
                }
                _instanceDevice = gd;
                _instanceGen = deviceGen;
            }
            return true;
        }

        /// <summary>
        /// Captures sprites[0..count-1] and textures[0..count-1], expands them into vertices,
        /// groups consecutive identical textures into draw runs, and uploads to the GPU ONCE.
        /// Returns false if GPU capture failed (caller should fall back to SpriteBatch replay).
        /// </summary>
        public bool Capture(Array srcSprites, Array srcTextures, int count, int deviceGen)
        {
            if (!_available || count < 0 || count > MaxSprites)
                return false;

            if (count == 0)
            {
                Clear(disposeGpu: false);
                _hasData = true;
                return true;
            }

            try
            {
                object gd = _getDevice();
                if (gd == null || !EnsureSharedResources(gd, deviceGen) || !EnsureInstanceBuffer(gd, deviceGen))
                {
                    Clear(disposeGpu: false);
                    GpuFallbacks++;
                    return false;
                }

                int runCount = _expandAndUpload(
                    gd, _vertexBuffer, srcSprites, srcTextures, count,
                    _stagingVertices, _runTex, _runStartQuad, _runQuadCount);

                if (runCount <= 0)
                {
                    Clear(disposeGpu: false);
                    GpuFallbacks++;
                    return false;
                }

                if (_prevRunCount > runCount)
                {
                    Array.Clear(_runTex, runCount, _prevRunCount - runCount);
                }

                _runCount = runCount;
                _prevRunCount = runCount;
                _vertexCount = count * 4;
                _hasData = true;
                GpuCaptures++;
                return true;
            }
            catch
            {
                Clear(disposeGpu: true);
                GpuFallbacks++;
                return false;
            }
        }

        /// <summary>
        /// Replays the cached GPU VertexBuffer with world-space camera translation (dx, dy).
        /// Returns false if GPU resources are invalid/lost (caller should fall back cleanly).
        /// </summary>
        public bool Replay(float dx, float dy, int deviceGen)
        {
            if (!_available || !_hasData)
                return false;

            if (_vertexCount == 0 || _runCount == 0)
                return true;

            try
            {
                object gd = _getDevice();
                if (gd == null
                    || _sharedGen != deviceGen
                    || _instanceGen != deviceGen
                    || !ReferenceEquals(_sharedDevice, gd)
                    || !ReferenceEquals(_instanceDevice, gd)
                    || !_isResourceValid(_sharedIndexBuffer)
                    || !_isResourceValid(_sharedBasicEffect)
                    || _sharedEffectPass == null
                    || !_isBufferUsable(_vertexBuffer))
                {
                    Clear(disposeGpu: true);
                    GpuFallbacks++;
                    return false;
                }

                _replayRuns(
                    gd, _vertexBuffer, _sharedIndexBuffer, _sharedBasicEffect, _sharedEffectPass,
                    dx, dy, _vertexCount, _runTex, _runStartQuad, _runQuadCount, _runCount);

                GpuReplays++;
                return true;
            }
            catch
            {
                Clear(disposeGpu: true);
                GpuFallbacks++;
                return false;
            }
        }

        private static GetGraphicsDeviceDelegate BuildGetGraphicsDevice(Type mainType, FieldInfo sbField, Type sbType)
        {
            MethodInfo getGd = sbType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            if (getGd == null) return null;

            var dm = new DynamicMethod("GpuSpriteCache_GetGd", typeof(object), Type.EmptyTypes, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            Label nullLabel = il.DefineLabel();
            LocalBuilder locSb = il.DeclareLocal(sbType);

            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Stloc, locSb);
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Brfalse_S, nullLabel);
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Callvirt, getGd);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(nullLabel);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);

            return (GetGraphicsDeviceDelegate)dm.CreateDelegate(typeof(GetGraphicsDeviceDelegate));
        }

        private static CreateSharedResourcesDelegate BuildCreateSharedResources(
            Assembly xnaGfx,
            Type gdType,
            Type ibType,
            Type basicEffectType)
        {
            Type indexElemSizeType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.IndexElementSize", false);
            Type bufferUsageType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BufferUsage", false);
            Type effectType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Effect", false);
            Type techType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.EffectTechnique", false);
            Type passCollType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.EffectPassCollection", false);
            if (indexElemSizeType == null || bufferUsageType == null || effectType == null
                || techType == null || passCollType == null)
                return null;

            ConstructorInfo ibCtor = ibType.GetConstructor(new[] { gdType, indexElemSizeType, typeof(int), bufferUsageType });
            MethodInfo ibSetData = FindGenericSetData(ibType, 1, null)?.MakeGenericMethod(typeof(short));
            ConstructorInfo beCtor = basicEffectType.GetConstructor(new[] { gdType });
            MethodInfo setTexEnabled = basicEffectType.GetProperty("TextureEnabled")?.GetSetMethod();
            MethodInfo setVertColor = basicEffectType.GetProperty("VertexColorEnabled")?.GetSetMethod();
            MethodInfo setLighting = basicEffectType.GetProperty("LightingEnabled")?.GetSetMethod();
            MethodInfo setView = basicEffectType.GetProperty("View")?.GetSetMethod();
            Type matrixType = setView?.GetParameters()[0].ParameterType;
            MethodInfo getIdentity = matrixType?.GetProperty("Identity", StaticAny)?.GetGetMethod();
            MethodInfo getTech = effectType.GetProperty("CurrentTechnique")?.GetGetMethod();
            MethodInfo getPasses = techType.GetProperty("Passes")?.GetGetMethod();
            MethodInfo getPassItem = passCollType.GetMethod("get_Item", InstAny, null, new[] { typeof(int) }, null);

            if (ibCtor == null || ibSetData == null || beCtor == null || setTexEnabled == null
                || setVertColor == null || setLighting == null || setView == null || getIdentity == null
                || getTech == null || getPasses == null || getPassItem == null)
                return null;

            var dm = new DynamicMethod(
                "GpuSpriteCache_CreateShared",
                typeof(void),
                new[]
                {
                    typeof(object),
                    typeof(short[]),
                    typeof(object).MakeByRefType(),
                    typeof(object).MakeByRefType(),
                    typeof(object).MakeByRefType()
                },
                typeof(GpuSpriteVertexCache),
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locGd = il.DeclareLocal(gdType);
            LocalBuilder locIb = il.DeclareLocal(ibType);
            LocalBuilder locBe = il.DeclareLocal(basicEffectType);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, gdType); il.Emit(OpCodes.Stloc, locGd);

            // ib = new IndexBuffer(gd, IndexElementSize.SixteenBits (0), indexData.Length, BufferUsage.WriteOnly (1));
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newobj, ibCtor);
            il.Emit(OpCodes.Stloc, locIb);

            // ib.SetData<short>(indexData);
            il.Emit(OpCodes.Ldloc, locIb);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, ibSetData);

            // be = new BasicEffect(gd);
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Newobj, beCtor);
            il.Emit(OpCodes.Stloc, locBe);

            il.Emit(OpCodes.Ldloc, locBe); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Callvirt, setTexEnabled);
            il.Emit(OpCodes.Ldloc, locBe); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Callvirt, setVertColor);
            il.Emit(OpCodes.Ldloc, locBe); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Callvirt, setLighting);
            il.Emit(OpCodes.Ldloc, locBe); il.Emit(OpCodes.Call, getIdentity); il.Emit(OpCodes.Callvirt, setView);

            // out indexBuffer = ib; out basicEffect = be; out effectPass = be.CurrentTechnique.Passes[0];
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locIb); il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldloc, locBe); il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldloc, locBe);
            il.Emit(OpCodes.Callvirt, getTech);
            il.Emit(OpCodes.Callvirt, getPasses);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, getPassItem);
            il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ret);
            return (CreateSharedResourcesDelegate)dm.CreateDelegate(typeof(CreateSharedResourcesDelegate));
        }

        private static CreateVertexBufferDelegate BuildCreateVertexBuffer(
            Assembly xnaGfx,
            Type gdType,
            Type dvbType,
            Type vpctType)
        {
            Type bufferUsageType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BufferUsage", false);
            ConstructorInfo dvbCtor = bufferUsageType != null
                ? dvbType.GetConstructor(new[] { gdType, typeof(Type), typeof(int), bufferUsageType })
                : null;
            MethodInfo getTypeFromHandle = typeof(Type).GetMethod("GetTypeFromHandle", StaticAny, null, new[] { typeof(RuntimeTypeHandle) }, null);
            if (dvbCtor == null || getTypeFromHandle == null) return null;

            var dm = new DynamicMethod(
                "GpuSpriteCache_CreateVb",
                typeof(object),
                new[] { typeof(object), typeof(int) },
                typeof(GpuSpriteVertexCache),
                true);

            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, gdType);
            il.Emit(OpCodes.Ldtoken, vpctType);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_1); // BufferUsage.WriteOnly
            il.Emit(OpCodes.Newobj, dvbCtor);
            il.Emit(OpCodes.Ret);

            return (CreateVertexBufferDelegate)dm.CreateDelegate(typeof(CreateVertexBufferDelegate));
        }

        private static IsBufferUsableDelegate BuildIsBufferUsable(Type dvbType)
        {
            MethodInfo getDisposed = dvbType.GetProperty("IsDisposed")?.GetGetMethod();
            MethodInfo getLost = dvbType.GetProperty("IsContentLost")?.GetGetMethod();
            if (getDisposed == null || getLost == null) return null;

            var dm = new DynamicMethod("GpuSpriteCache_IsVbUsable", typeof(bool), new[] { typeof(object) }, typeof(GpuSpriteVertexCache), true);
            ILGenerator il = dm.GetILGenerator();
            Label bad = il.DefineLabel();
            LocalBuilder locDvb = il.DeclareLocal(dvbType);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brfalse_S, bad);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, dvbType); il.Emit(OpCodes.Stloc, locDvb);
            il.Emit(OpCodes.Ldloc, locDvb); il.Emit(OpCodes.Callvirt, getDisposed); il.Emit(OpCodes.Brtrue_S, bad);
            il.Emit(OpCodes.Ldloc, locDvb); il.Emit(OpCodes.Callvirt, getLost); il.Emit(OpCodes.Brtrue_S, bad);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);

            il.MarkLabel(bad);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);

            return (IsBufferUsableDelegate)dm.CreateDelegate(typeof(IsBufferUsableDelegate));
        }

        private static IsResourceValidDelegate BuildIsResourceValid(Type gfxResType)
        {
            MethodInfo getDisposed = gfxResType.GetProperty("IsDisposed")?.GetGetMethod();
            if (getDisposed == null) return null;

            var dm = new DynamicMethod("GpuSpriteCache_IsResValid", typeof(bool), new[] { typeof(object) }, typeof(GpuSpriteVertexCache), true);
            ILGenerator il = dm.GetILGenerator();
            Label bad = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brfalse_S, bad);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, gfxResType); il.Emit(OpCodes.Callvirt, getDisposed);
            il.Emit(OpCodes.Brtrue_S, bad);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);

            il.MarkLabel(bad);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);

            return (IsResourceValidDelegate)dm.CreateDelegate(typeof(IsResourceValidDelegate));
        }

        private static ExpandAndUploadDelegate BuildExpandAndUpload(
            Assembly xnaGfx,
            Type gdType,
            Type vbType,
            Type dvbType,
            Type spriteInfoType,
            Type tex2dType,
            Type vpctType)
        {
            Type setDataOptionsType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SetDataOptions", false);
            MethodInfo dvbSetData = setDataOptionsType != null
                ? FindGenericSetData(dvbType, 4, setDataOptionsType)?.MakeGenericMethod(vpctType)
                : null;
            MethodInfo gdSetVb = gdType.GetMethod("SetVertexBuffer", InstAny, null, new[] { vbType }, null);
            MethodInfo texGetW = tex2dType.GetProperty("Width")?.GetGetMethod();
            MethodInfo texGetH = tex2dType.GetProperty("Height")?.GetGetMethod();

            // SpriteInfo fields (verified against XNA 4.0 Microsoft.Xna.Framework.Graphics.dll)
            FieldInfo siSource = spriteInfoType.GetField("Source", InstAny);
            FieldInfo siDest = spriteInfoType.GetField("Destination", InstAny);
            FieldInfo siOrigin = spriteInfoType.GetField("Origin", InstAny);
            FieldInfo siRotation = spriteInfoType.GetField("Rotation", InstAny);
            FieldInfo siEffects = spriteInfoType.GetField("Effects", InstAny);
            FieldInfo siColor = spriteInfoType.GetField("Color", InstAny);

            // VertexPositionColorTexture fields
            FieldInfo vpctPos = vpctType.GetField("Position", InstAny);
            FieldInfo vpctColor = vpctType.GetField("Color", InstAny);
            FieldInfo vpctUv = vpctType.GetField("TextureCoordinate", InstAny);

            if (dvbSetData == null || gdSetVb == null || texGetW == null || texGetH == null
                || siSource == null || siDest == null || siOrigin == null
                || siRotation == null || siEffects == null || siColor == null
                || vpctPos == null || vpctColor == null || vpctUv == null)
                return null;

            Type vec4Type = siSource.FieldType;
            Type vec3Type = vpctPos.FieldType;
            Type vec2Type = siOrigin.FieldType;
            Type colorType = siColor.FieldType;

            FieldInfo v4X = vec4Type.GetField("X"), v4Y = vec4Type.GetField("Y"), v4Z = vec4Type.GetField("Z"), v4W = vec4Type.GetField("W");
            FieldInfo v3X = vec3Type.GetField("X"), v3Y = vec3Type.GetField("Y"), v3Z = vec3Type.GetField("Z");
            FieldInfo v2X = vec2Type.GetField("X"), v2Y = vec2Type.GetField("Y");
            MethodInfo mathCos = typeof(Math).GetMethod("Cos", StaticAny, null, new[] { typeof(double) }, null);
            MethodInfo mathSin = typeof(Math).GetMethod("Sin", StaticAny, null, new[] { typeof(double) }, null);

            if (v4X == null || v4Y == null || v4Z == null || v4W == null
                || v3X == null || v3Y == null || v3Z == null
                || v2X == null || v2Y == null || mathCos == null || mathSin == null)
                return null;

            var dm = new DynamicMethod(
                "GpuSpriteCache_ExpandAndUpload",
                typeof(int),
                new[]
                {
                    typeof(object),   // 0: gd
                    typeof(object),   // 1: dvb
                    typeof(Array),    // 2: srcSprites
                    typeof(Array),    // 3: srcTextures
                    typeof(int),      // 4: count
                    typeof(Array),    // 5: stagingVerts
                    typeof(object[]), // 6: runTex
                    typeof(int[]),    // 7: runStartQuad
                    typeof(int[])     // 8: runQuadCount
                },
                typeof(GpuSpriteVertexCache),
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locGd = il.DeclareLocal(gdType);
            LocalBuilder locDvb = il.DeclareLocal(dvbType);
            LocalBuilder locSprites = il.DeclareLocal(spriteInfoType.MakeArrayType());
            LocalBuilder locTextures = il.DeclareLocal(tex2dType.MakeArrayType());
            LocalBuilder locVerts = il.DeclareLocal(vpctType.MakeArrayType());
            LocalBuilder locPrevTex = il.DeclareLocal(tex2dType);
            LocalBuilder locTex = il.DeclareLocal(tex2dType);
            LocalBuilder locInvW = il.DeclareLocal(typeof(float));
            LocalBuilder locInvH = il.DeclareLocal(typeof(float));
            LocalBuilder locRunCount = il.DeclareLocal(typeof(int));
            LocalBuilder locI = il.DeclareLocal(typeof(int));
            LocalBuilder locSpriteRef = il.DeclareLocal(spriteInfoType.MakeByRefType());
            LocalBuilder locVertRef = il.DeclareLocal(vpctType.MakeByRefType());
            LocalBuilder locCos = il.DeclareLocal(typeof(float));
            LocalBuilder locSin = il.DeclareLocal(typeof(float));
            LocalBuilder locSrcZ = il.DeclareLocal(typeof(float));
            LocalBuilder locSrcW = il.DeclareLocal(typeof(float));
            LocalBuilder locOx = il.DeclareLocal(typeof(float));
            LocalBuilder locOy = il.DeclareLocal(typeof(float));
            LocalBuilder locDstX = il.DeclareLocal(typeof(float));
            LocalBuilder locDstY = il.DeclareLocal(typeof(float));
            LocalBuilder locDstZ = il.DeclareLocal(typeof(float));
            LocalBuilder locDstW = il.DeclareLocal(typeof(float));
            LocalBuilder locX0 = il.DeclareLocal(typeof(float));
            LocalBuilder locX1 = il.DeclareLocal(typeof(float));
            LocalBuilder locY0 = il.DeclareLocal(typeof(float));
            LocalBuilder locY1 = il.DeclareLocal(typeof(float));
            LocalBuilder locU0 = il.DeclareLocal(typeof(float));
            LocalBuilder locU1 = il.DeclareLocal(typeof(float));
            LocalBuilder locV0 = il.DeclareLocal(typeof(float));
            LocalBuilder locV1 = il.DeclareLocal(typeof(float));
            LocalBuilder locTmp = il.DeclareLocal(typeof(float));
            LocalBuilder locEffects = il.DeclareLocal(typeof(int));
            LocalBuilder locColor = il.DeclareLocal(colorType);
            LocalBuilder locVIdx = il.DeclareLocal(typeof(int));

            Label loopCond = il.DefineLabel();
            Label loopBody = il.DefineLabel();
            Label bail = il.DefineLabel();
            Label sameTex = il.DefineLabel();
            Label afterTex = il.DefineLabel();
            Label noRot = il.DefineLabel();
            Label afterRot = il.DefineLabel();
            Label srcZNonZero = il.DefineLabel();
            Label afterOx = il.DefineLabel();
            Label srcWNonZero = il.DefineLabel();
            Label afterOy = il.DefineLabel();
            Label noFlipH = il.DefineLabel();
            Label noFlipV = il.DefineLabel();

            // Cast arguments once
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, gdType); il.Emit(OpCodes.Stloc, locGd);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Castclass, dvbType); il.Emit(OpCodes.Stloc, locDvb);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Castclass, spriteInfoType.MakeArrayType()); il.Emit(OpCodes.Stloc, locSprites);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Castclass, tex2dType.MakeArrayType()); il.Emit(OpCodes.Stloc, locTextures);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Castclass, vpctType.MakeArrayType()); il.Emit(OpCodes.Stloc, locVerts);

            il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Stloc, locPrevTex);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locRunCount);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locI);
            il.Emit(OpCodes.Br, loopCond);

            il.MarkLabel(loopBody);

            // tex = textures[i]; if (tex == null) return -1;
            il.Emit(OpCodes.Ldloc, locTextures);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, locTex);
            il.Emit(OpCodes.Ldloc, locTex);
            il.Emit(OpCodes.Brfalse, bail);

            // if (tex == prevTex) goto sameTex;
            il.Emit(OpCodes.Ldloc, locTex);
            il.Emit(OpCodes.Ldloc, locPrevTex);
            il.Emit(OpCodes.Beq, sameTex);

            // New texture run
            il.Emit(OpCodes.Ldloc, locTex); il.Emit(OpCodes.Stloc, locPrevTex);
            // invW = 1f / tex.Width; invH = 1f / tex.Height;
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldloc, locTex); il.Emit(OpCodes.Callvirt, texGetW); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Div); il.Emit(OpCodes.Stloc, locInvW);

            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldloc, locTex); il.Emit(OpCodes.Callvirt, texGetH); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Div); il.Emit(OpCodes.Stloc, locInvH);

            // runTex[runCount] = tex;
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Ldloc, locRunCount);
            il.Emit(OpCodes.Ldloc, locTex);
            il.Emit(OpCodes.Stelem_Ref);

            // runStartQuad[runCount] = i;
            il.Emit(OpCodes.Ldarg_S, (byte)7);
            il.Emit(OpCodes.Ldloc, locRunCount);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Stelem_I4);

            // runQuadCount[runCount] = 1;
            il.Emit(OpCodes.Ldarg_S, (byte)8);
            il.Emit(OpCodes.Ldloc, locRunCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stelem_I4);

            // runCount++;
            il.Emit(OpCodes.Ldloc, locRunCount); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locRunCount);
            il.Emit(OpCodes.Br_S, afterTex);

            il.MarkLabel(sameTex);
            // runQuadCount[runCount - 1]++;
            il.Emit(OpCodes.Ldarg_S, (byte)8);
            il.Emit(OpCodes.Ldloc, locRunCount); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldelema, typeof(int));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldind_I4);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stind_I4);

            il.MarkLabel(afterTex);

            // ref SpriteInfo s = ref sprites[i];
            il.Emit(OpCodes.Ldloc, locSprites);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldelema, spriteInfoType);
            il.Emit(OpCodes.Stloc, locSpriteRef);

            // Rotation -> cos, sin
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldfld, siRotation);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Beq_S, noRot);

            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldfld, siRotation); il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Call, mathCos); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Stloc, locCos);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldfld, siRotation); il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Call, mathSin); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Stloc, locSin);
            il.Emit(OpCodes.Br_S, afterRot);

            il.MarkLabel(noRot);
            il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Stloc, locCos);
            il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stloc, locSin);

            il.MarkLabel(afterRot);

            // srcZ = s.Source.Z; srcW = s.Source.W;
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siSource); il.Emit(OpCodes.Ldfld, v4Z); il.Emit(OpCodes.Stloc, locSrcZ);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siSource); il.Emit(OpCodes.Ldfld, v4W); il.Emit(OpCodes.Stloc, locSrcW);

            // ox = (srcZ != 0f) ? (s.Origin.X / srcZ) : (s.Origin.X * 2e32f);
            il.Emit(OpCodes.Ldloc, locSrcZ); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un_S, srcZNonZero);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siOrigin); il.Emit(OpCodes.Ldfld, v2X);
            il.Emit(OpCodes.Ldc_R4, 2e32f); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locOx);
            il.Emit(OpCodes.Br_S, afterOx);
            il.MarkLabel(srcZNonZero);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siOrigin); il.Emit(OpCodes.Ldfld, v2X);
            il.Emit(OpCodes.Ldloc, locSrcZ); il.Emit(OpCodes.Div); il.Emit(OpCodes.Stloc, locOx);
            il.MarkLabel(afterOx);

            // oy = (srcW != 0f) ? (s.Origin.Y / srcW) : (s.Origin.Y * 2e32f);
            il.Emit(OpCodes.Ldloc, locSrcW); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un_S, srcWNonZero);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siOrigin); il.Emit(OpCodes.Ldfld, v2Y);
            il.Emit(OpCodes.Ldc_R4, 2e32f); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locOy);
            il.Emit(OpCodes.Br_S, afterOy);
            il.MarkLabel(srcWNonZero);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siOrigin); il.Emit(OpCodes.Ldfld, v2Y);
            il.Emit(OpCodes.Ldloc, locSrcW); il.Emit(OpCodes.Div); il.Emit(OpCodes.Stloc, locOy);
            il.MarkLabel(afterOy);

            // dstX, dstY, dstZ, dstW
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siDest); il.Emit(OpCodes.Ldfld, v4X); il.Emit(OpCodes.Stloc, locDstX);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siDest); il.Emit(OpCodes.Ldfld, v4Y); il.Emit(OpCodes.Stloc, locDstY);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siDest); il.Emit(OpCodes.Ldfld, v4Z); il.Emit(OpCodes.Stloc, locDstZ);
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siDest); il.Emit(OpCodes.Ldfld, v4W); il.Emit(OpCodes.Stloc, locDstW);

            // x0 = -ox * dstZ; x1 = (1f - ox) * dstZ; y0 = -oy * dstW; y1 = (1f - oy) * dstW;
            il.Emit(OpCodes.Ldloc, locOx); il.Emit(OpCodes.Neg); il.Emit(OpCodes.Ldloc, locDstZ); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locX0);
            il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Ldloc, locOx); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldloc, locDstZ); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locX1);
            il.Emit(OpCodes.Ldloc, locOy); il.Emit(OpCodes.Neg); il.Emit(OpCodes.Ldloc, locDstW); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locY0);
            il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Ldloc, locOy); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldloc, locDstW); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locY1);

            // u0 = s.Source.X * invW; u1 = (s.Source.X + srcZ) * invW;
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siSource); il.Emit(OpCodes.Ldfld, v4X);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldloc, locInvW); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locU0);
            il.Emit(OpCodes.Ldloc, locSrcZ); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldloc, locInvW); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locU1);

            // v0 = s.Source.Y * invH; v1 = (s.Source.Y + srcW) * invH;
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldflda, siSource); il.Emit(OpCodes.Ldfld, v4Y);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldloc, locInvH); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locV0);
            il.Emit(OpCodes.Ldloc, locSrcW); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldloc, locInvH); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locV1);

            // SpriteEffects flip
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldfld, siEffects); il.Emit(OpCodes.Stloc, locEffects);

            il.Emit(OpCodes.Ldloc, locEffects); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And); il.Emit(OpCodes.Brfalse_S, noFlipH);
            il.Emit(OpCodes.Ldloc, locU0); il.Emit(OpCodes.Stloc, locTmp);
            il.Emit(OpCodes.Ldloc, locU1); il.Emit(OpCodes.Stloc, locU0);
            il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Stloc, locU1);
            il.MarkLabel(noFlipH);

            il.Emit(OpCodes.Ldloc, locEffects); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.And); il.Emit(OpCodes.Brfalse_S, noFlipV);
            il.Emit(OpCodes.Ldloc, locV0); il.Emit(OpCodes.Stloc, locTmp);
            il.Emit(OpCodes.Ldloc, locV1); il.Emit(OpCodes.Stloc, locV0);
            il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Stloc, locV1);
            il.MarkLabel(noFlipV);

            // color = s.Color; vIdx = i * 4;
            il.Emit(OpCodes.Ldloc, locSpriteRef); il.Emit(OpCodes.Ldfld, siColor); il.Emit(OpCodes.Stloc, locColor);
            il.Emit(OpCodes.Ldloc, locI); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Stloc, locVIdx);

            // Emit 4 corners matching XNA SpriteBatch order: TL(0), TR(1), BR(2), BL(3)
            EmitWriteCorner(il, vpctType, vpctPos, vpctColor, vpctUv, v3X, v3Y, v3Z, v2X, v2Y,
                locVerts, locVIdx, 0, locVertRef, locDstX, locDstY, locX0, locY0, locCos, locSin, locColor, locU0, locV0);
            EmitWriteCorner(il, vpctType, vpctPos, vpctColor, vpctUv, v3X, v3Y, v3Z, v2X, v2Y,
                locVerts, locVIdx, 1, locVertRef, locDstX, locDstY, locX1, locY0, locCos, locSin, locColor, locU1, locV0);
            EmitWriteCorner(il, vpctType, vpctPos, vpctColor, vpctUv, v3X, v3Y, v3Z, v2X, v2Y,
                locVerts, locVIdx, 2, locVertRef, locDstX, locDstY, locX1, locY1, locCos, locSin, locColor, locU1, locV1);
            EmitWriteCorner(il, vpctType, vpctPos, vpctColor, vpctUv, v3X, v3Y, v3Z, v2X, v2Y,
                locVerts, locVIdx, 3, locVertRef, locDstX, locDstY, locX0, locY1, locCos, locSin, locColor, locU0, locV1);

            // i++
            il.Emit(OpCodes.Ldloc, locI); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locI);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Blt, loopBody);

            // Unbind VB before SetData so XNA never throws if previously bound
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, gdSetVb);

            // dvb.SetData<VertexPositionColorTexture>(verts, 0, count * 4, SetDataOptions.Discard (1));
            il.Emit(OpCodes.Ldloc, locDvb);
            il.Emit(OpCodes.Ldloc, locVerts);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Ldc_I4_1); // SetDataOptions.Discard
            il.Emit(OpCodes.Callvirt, dvbSetData);

            il.Emit(OpCodes.Ldloc, locRunCount);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(bail);
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Ret);

            return (ExpandAndUploadDelegate)dm.CreateDelegate(typeof(ExpandAndUploadDelegate));
        }

        private static void EmitWriteCorner(
            ILGenerator il,
            Type vpctType,
            FieldInfo vpctPos,
            FieldInfo vpctColor,
            FieldInfo vpctUv,
            FieldInfo v3X,
            FieldInfo v3Y,
            FieldInfo v3Z,
            FieldInfo v2X,
            FieldInfo v2Y,
            LocalBuilder locVerts,
            LocalBuilder locVIdx,
            int cornerOffset,
            LocalBuilder locVertRef,
            LocalBuilder locDstX,
            LocalBuilder locDstY,
            LocalBuilder locX,
            LocalBuilder locY,
            LocalBuilder locCos,
            LocalBuilder locSin,
            LocalBuilder locColor,
            LocalBuilder locU,
            LocalBuilder locV)
        {
            il.Emit(OpCodes.Ldloc, locVerts);
            il.Emit(OpCodes.Ldloc, locVIdx);
            if (cornerOffset > 0)
            {
                il.Emit(OpCodes.Ldc_I4, cornerOffset);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Ldelema, vpctType);
            il.Emit(OpCodes.Stloc, locVertRef);

            // Position.X = dstX + x * cos - y * sin
            il.Emit(OpCodes.Ldloc, locVertRef);
            il.Emit(OpCodes.Ldflda, vpctPos);
            il.Emit(OpCodes.Ldloc, locDstX);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locCos); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locSin); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stfld, v3X);

            // Position.Y = dstY + x * sin + y * cos
            il.Emit(OpCodes.Ldloc, locVertRef);
            il.Emit(OpCodes.Ldflda, vpctPos);
            il.Emit(OpCodes.Ldloc, locDstY);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locSin); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locCos); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, v3Y);

            // Position.Z = 0f (DepthStencilState.None; keeps Z inside D3D9 [0,1] clip range)
            il.Emit(OpCodes.Ldloc, locVertRef);
            il.Emit(OpCodes.Ldflda, vpctPos);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stfld, v3Z);

            // Color = locColor
            il.Emit(OpCodes.Ldloc, locVertRef);
            il.Emit(OpCodes.Ldloc, locColor);
            il.Emit(OpCodes.Stfld, vpctColor);

            // TextureCoordinate.X = u
            il.Emit(OpCodes.Ldloc, locVertRef);
            il.Emit(OpCodes.Ldflda, vpctUv);
            il.Emit(OpCodes.Ldloc, locU);
            il.Emit(OpCodes.Stfld, v2X);

            // TextureCoordinate.Y = v
            il.Emit(OpCodes.Ldloc, locVertRef);
            il.Emit(OpCodes.Ldflda, vpctUv);
            il.Emit(OpCodes.Ldloc, locV);
            il.Emit(OpCodes.Stfld, v2Y);
        }

        private static ReplayRunsDelegate BuildReplayRuns(
            Type mainType,
            Assembly xnaGfx,
            Type gdType,
            Type vbType,
            Type ibType,
            Type basicEffectType,
            Type tex2dType)
        {
            FieldInfo rastField = mainType.GetField("Rasterizer", StaticAny);
            MethodInfo getDefaultSampler = mainType.GetProperty("DefaultSamplerState", StaticAny)?.GetGetMethod(true);
            MethodInfo getTransform = mainType.GetProperty("Transform", StaticAny)?.GetGetMethod(true);
            if (rastField == null || getDefaultSampler == null || getTransform == null)
                return null;

            Type matrixType = getTransform.ReturnType;
            Type blendType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BlendState", false);
            Type depthType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.DepthStencilState", false);
            Type primType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.PrimitiveType", false);
            Type passType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.EffectPass", false);
            if (blendType == null || depthType == null || primType == null || passType == null)
                return null;

            FieldInfo alphaBlend = blendType.GetField("AlphaBlend", StaticAny);
            FieldInfo depthNone = depthType.GetField("None", StaticAny);

            MethodInfo getViewport = gdType.GetProperty("Viewport")?.GetGetMethod();
            Type vpType = getViewport?.ReturnType;
            MethodInfo vpGetW = vpType?.GetProperty("Width")?.GetGetMethod();
            MethodInfo vpGetH = vpType?.GetProperty("Height")?.GetGetMethod();

            MethodInfo createTranslation = matrixType.GetMethod("CreateTranslation", StaticAny, null,
                new[] { typeof(float), typeof(float), typeof(float) }, null);
            MethodInfo createOrtho = matrixType.GetMethod("CreateOrthographicOffCenter", StaticAny, null,
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) }, null);
            MethodInfo matMul = matrixType.GetMethod("op_Multiply", StaticAny, null,
                new[] { matrixType, matrixType }, null);

            MethodInfo setWorld = basicEffectType.GetProperty("World")?.GetSetMethod();
            MethodInfo setProj = basicEffectType.GetProperty("Projection")?.GetSetMethod();
            MethodInfo setTexture = basicEffectType.GetProperty("Texture")?.GetSetMethod();
            MethodInfo passApply = passType.GetMethod("Apply", InstAny, null, Type.EmptyTypes, null);

            MethodInfo setBlend = gdType.GetProperty("BlendState")?.GetSetMethod();
            MethodInfo getSamplers = gdType.GetProperty("SamplerStates")?.GetGetMethod();
            MethodInfo setSamplerItem = getSamplers?.ReturnType.GetMethod("set_Item", InstAny);
            MethodInfo setDepth = gdType.GetProperty("DepthStencilState")?.GetSetMethod();
            MethodInfo setRast = gdType.GetProperty("RasterizerState")?.GetSetMethod();
            MethodInfo setVb = gdType.GetMethod("SetVertexBuffer", InstAny, null, new[] { vbType }, null);
            MethodInfo setIndices = gdType.GetProperty("Indices")?.GetSetMethod();
            MethodInfo drawIndexed = gdType.GetMethod("DrawIndexedPrimitives", InstAny, null,
                new[] { primType, typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }, null);

            if (alphaBlend == null || depthNone == null || getViewport == null || vpGetW == null || vpGetH == null
                || createTranslation == null || createOrtho == null || matMul == null
                || setWorld == null || setProj == null || setTexture == null || passApply == null
                || setBlend == null || getSamplers == null || setSamplerItem == null
                || setDepth == null || setRast == null || setVb == null || setIndices == null || drawIndexed == null)
                return null;

            var dm = new DynamicMethod(
                "GpuSpriteCache_ReplayRuns",
                typeof(void),
                new[]
                {
                    typeof(object),   // 0: gd
                    typeof(object),   // 1: dvb
                    typeof(object),   // 2: ib
                    typeof(object),   // 3: basicEffect
                    typeof(object),   // 4: effectPass
                    typeof(float),    // 5: dx
                    typeof(float),    // 6: dy
                    typeof(int),      // 7: vertexCount
                    typeof(object[]), // 8: runTex
                    typeof(int[]),    // 9: runStartQuad
                    typeof(int[]),    // 10: runQuadCount
                    typeof(int)       // 11: runCount
                },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locGd = il.DeclareLocal(gdType);
            LocalBuilder locBe = il.DeclareLocal(basicEffectType);
            LocalBuilder locPass = il.DeclareLocal(passType);
            LocalBuilder locVp = il.DeclareLocal(vpType);
            LocalBuilder locVpW = il.DeclareLocal(typeof(int));
            LocalBuilder locVpH = il.DeclareLocal(typeof(int));
            LocalBuilder locR = il.DeclareLocal(typeof(int));

            Label done = il.DefineLabel();
            Label loopCond = il.DefineLabel();
            Label loopBody = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, gdType); il.Emit(OpCodes.Stloc, locGd);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Castclass, basicEffectType); il.Emit(OpCodes.Stloc, locBe);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Castclass, passType); il.Emit(OpCodes.Stloc, locPass);

            // Viewport vp = gd.Viewport; int vpW = vp.Width; int vpH = vp.Height;
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Callvirt, getViewport); il.Emit(OpCodes.Stloc, locVp);
            il.Emit(OpCodes.Ldloca, locVp); il.Emit(OpCodes.Call, vpGetW); il.Emit(OpCodes.Stloc, locVpW);
            il.Emit(OpCodes.Ldloca, locVp); il.Emit(OpCodes.Call, vpGetH); il.Emit(OpCodes.Stloc, locVpH);
            il.Emit(OpCodes.Ldloc, locVpW); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, done);
            il.Emit(OpCodes.Ldloc, locVpH); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, done);

            // be.Projection = Matrix.CreateTranslation(-0.5f, -0.5f, 0f) * Matrix.CreateOrthographicOffCenter(0, vpW, vpH, 0, 0, 1);
            il.Emit(OpCodes.Ldloc, locBe);
            il.Emit(OpCodes.Ldc_R4, -0.5f);
            il.Emit(OpCodes.Ldc_R4, -0.5f);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Call, createTranslation);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ldloc, locVpW); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Ldloc, locVpH); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Call, createOrtho);
            il.Emit(OpCodes.Call, matMul);
            il.Emit(OpCodes.Callvirt, setProj);

            // be.World = Matrix.CreateTranslation(dx, dy, 0f) * Main.Transform;
            il.Emit(OpCodes.Ldloc, locBe);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Call, createTranslation);
            il.Emit(OpCodes.Call, getTransform);
            il.Emit(OpCodes.Call, matMul);
            il.Emit(OpCodes.Callvirt, setWorld);

            // Render states matching SpriteBatch.Begin(Deferred, AlphaBlend, DefaultSamplerState, None, Rasterizer, null, ...)
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldsfld, alphaBlend); il.Emit(OpCodes.Callvirt, setBlend);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Callvirt, getSamplers); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, getDefaultSampler); il.Emit(OpCodes.Callvirt, setSamplerItem);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldsfld, depthNone); il.Emit(OpCodes.Callvirt, setDepth);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldsfld, rastField); il.Emit(OpCodes.Callvirt, setRast);

            // Bind GPU VertexBuffer & IndexBuffer
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Castclass, vbType); il.Emit(OpCodes.Callvirt, setVb);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Castclass, ibType); il.Emit(OpCodes.Callvirt, setIndices);

            il.BeginExceptionBlock();

            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locR);
            il.Emit(OpCodes.Br, loopCond);

            il.MarkLabel(loopBody);
            // be.Texture = (Texture2D)runTex[r];
            il.Emit(OpCodes.Ldloc, locBe);
            il.Emit(OpCodes.Ldarg_S, (byte)8);
            il.Emit(OpCodes.Ldloc, locR);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Castclass, tex2dType);
            il.Emit(OpCodes.Callvirt, setTexture);

            // effectPass.Apply();
            il.Emit(OpCodes.Ldloc, locPass);
            il.Emit(OpCodes.Callvirt, passApply);

            // gd.DrawIndexedPrimitives(TriangleList (0), 0, 0, vertexCount, runStartQuad[r] * 6, runQuadCount[r] * 2);
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Ldc_I4_0); // PrimitiveType.TriangleList
            il.Emit(OpCodes.Ldc_I4_0); // baseVertex
            il.Emit(OpCodes.Ldc_I4_0); // minVertexIndex
            il.Emit(OpCodes.Ldarg_S, (byte)7); // numVertices = vertexCount
            il.Emit(OpCodes.Ldarg_S, (byte)9); il.Emit(OpCodes.Ldloc, locR); il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Ldc_I4_6); il.Emit(OpCodes.Mul); // startIndex = runStartQuad[r] * 6
            il.Emit(OpCodes.Ldarg_S, (byte)10); il.Emit(OpCodes.Ldloc, locR); il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shl); // primitiveCount = runQuadCount[r] * 2
            il.Emit(OpCodes.Callvirt, drawIndexed);

            // r++
            il.Emit(OpCodes.Ldloc, locR); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locR);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, locR);
            il.Emit(OpCodes.Ldarg_S, (byte)11);
            il.Emit(OpCodes.Blt, loopBody);

            il.BeginFinallyBlock();
            // Always unbind VB/IB so subsequent SetData never hits XNA's bound-resource check
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Callvirt, setVb);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Callvirt, setIndices);
            il.EndExceptionBlock();

            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);

            return (ReplayRunsDelegate)dm.CreateDelegate(typeof(ReplayRunsDelegate));
        }

        private static MethodInfo FindGenericSetData(Type type, int paramCount, Type lastParamType)
        {
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "SetData" || !m.IsGenericMethodDefinition) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != paramCount) continue;
                if (lastParamType != null && ps[paramCount - 1].ParameterType != lastParamType) continue;
                return m;
            }
            return null;
        }
    }
}
