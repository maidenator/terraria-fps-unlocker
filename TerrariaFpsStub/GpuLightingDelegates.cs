using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compiled zero-allocation DynamicMethod delegates for GPU-side LightMap upload,
    /// Effect compositing, and incremental scroll-strip blitting on XNA 4.0 / D3D9.
    /// </summary>
    internal static partial class GpuLightingDelegates
    {
        internal delegate bool ReadAndPackLightMapDelegate(
            ref uint[] pixels,
            out int areaX,
            out int areaY,
            out int width,
            out int height);

        internal delegate object CreateEffectDelegate(byte[] bytecode, out object texParam, out object vecParam);
        internal delegate object CreateTextureDelegate(int width, int height);
        internal delegate void UploadTextureDelegate(object texture, uint[] data, int count);
        internal delegate bool TextureHealthDelegate(object texture, out int width, out int height);
        internal delegate void BindLightParamsDelegate(object texParam, object vecParam, object lightTex, float sx, float sy, float ox, float oy);
        internal delegate void RestoreSamplerStateDelegate();
        internal delegate bool ReadWslBoundsDelegate(object wsl, out int width, out int height, out float posX, out float posY);
        internal delegate void ReadCameraTargetOriginDelegate(object rt, out float screenX, out float screenY, out float targetX, out float targetY, out int newW, out int newH);
        internal delegate void DrawWallTargetWithEffectDelegate(object lightEffect);
        internal delegate bool IsSolidLayerTileDelegate(int x, int y);
        internal delegate void PruneTileEntityCachesDelegate(int minX, int maxX, int minY, int maxY);
        internal delegate void ApplySpecialVisionOverlayDelegate(uint[] pixels, int areaX, int areaY, int width, int height, int visionMask);
        internal delegate bool HasAnimatedWallDelegate(int minX, int maxX, int minY, int maxY, bool[] animatedWallFlags);
        internal delegate bool HasAnimatedTileDelegate(int minX, int maxX, int minY, int maxY, bool[] animatedTileFlags);

        internal delegate void ExecuteScrollBlitDelegate(
            object srcRt,
            object dstRt,
            int srcX,
            int srcY,
            int dstX,
            int dstY,
            int copyW,
            int copyH,
            float newScreenX,
            float newScreenY,
            int newScreenW,
            int newScreenH,
            Action renderStrip1,
            Action renderStrip2);

        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        internal static ReadAndPackLightMapDelegate BuildReadAndPackLightMap(Assembly terrariaAsm)
        {
            Type lightingType = terrariaAsm.GetType("Terraria.Lighting", false);
            Type leType = terrariaAsm.GetType("Terraria.Graphics.Light.LightingEngine", false);
            Type lmType = terrariaAsm.GetType("Terraria.Graphics.Light.LightMap", false);
            if (lightingType == null || leType == null || lmType == null) return null;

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
            if (rectType == null || vec3Type == null) return null;

            FieldInfo rectX = rectType.GetField("X", InstAny);
            FieldInfo rectY = rectType.GetField("Y", InstAny);
            FieldInfo v3X = vec3Type.GetField("X", InstAny);
            FieldInfo v3Y = vec3Type.GetField("Y", InstAny);
            FieldInfo v3Z = vec3Type.GetField("Z", InstAny);
            MethodInfo packRgb = typeof(GpuLightingMath).GetMethod(
                nameof(GpuLightingMath.PackRgb),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(float), typeof(float), typeof(float), typeof(float) },
                null);

            if (rectX == null || rectY == null || v3X == null || v3Y == null || v3Z == null || packRgb == null)
                return null;

            var dm = new DynamicMethod(
                "GpuReadAndPackLightMap",
                typeof(bool),
                new[]
                {
                    typeof(uint[]).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType()
                },
                leType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locEngine = il.DeclareLocal(leType);
            LocalBuilder locMap = il.DeclareLocal(lmType);
            LocalBuilder locColors = il.DeclareLocal(vec3ArrayType);
            LocalBuilder locW = il.DeclareLocal(typeof(int));
            LocalBuilder locH = il.DeclareLocal(typeof(int));
            LocalBuilder locCount = il.DeclareLocal(typeof(int));
            LocalBuilder locPixels = il.DeclareLocal(typeof(uint[]));
            LocalBuilder locBright = il.DeclareLocal(typeof(float));
            LocalBuilder locY = il.DeclareLocal(typeof(int));
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locRowBase = il.DeclareLocal(typeof(int));
            LocalBuilder locSrcIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locArea = il.DeclareLocal(rectType);

            Label fail = il.DefineLabel();
            Label allocBuf = il.DefineLabel();
            Label bufReady = il.DefineLabel();
            Label yCond = il.DefineLabel();
            Label yBody = il.DefineLabel();
            Label xCond = il.DefineLabel();
            Label xBody = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldsfld, newEngineField); il.Emit(OpCodes.Stloc, locEngine);
            il.Emit(OpCodes.Ldloc, locEngine); il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locEngine); il.Emit(OpCodes.Ldfld, activeMapField); il.Emit(OpCodes.Stloc, locMap);
            il.Emit(OpCodes.Ldloc, locMap); il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locMap); il.Emit(OpCodes.Ldfld, colorsField); il.Emit(OpCodes.Stloc, locColors);
            il.Emit(OpCodes.Ldloc, locColors); il.Emit(OpCodes.Brfalse, fail);

            il.Emit(OpCodes.Ldloc, locMap); il.Emit(OpCodes.Callvirt, getMapW); il.Emit(OpCodes.Stloc, locW);
            il.Emit(OpCodes.Ldloc, locMap); il.Emit(OpCodes.Callvirt, getMapH); il.Emit(OpCodes.Stloc, locH);

            il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);
            il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble, fail);

            il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locCount);

            il.Emit(OpCodes.Ldloc, locColors); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Blt, fail);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldind_Ref); il.Emit(OpCodes.Stloc, locPixels);
            il.Emit(OpCodes.Ldloc, locPixels); il.Emit(OpCodes.Brfalse_S, allocBuf);
            il.Emit(OpCodes.Ldloc, locPixels); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Bge_S, bufReady);

            il.MarkLabel(allocBuf);
            il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Newarr, typeof(uint)); il.Emit(OpCodes.Stloc, locPixels);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locPixels); il.Emit(OpCodes.Stind_Ref);

            il.MarkLabel(bufReady);
            il.Emit(OpCodes.Call, getGlobalBrightness); il.Emit(OpCodes.Stloc, locBright);

            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locY);
            il.Emit(OpCodes.Br, yCond);

            il.MarkLabel(yBody);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locRowBase);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Stloc, locSrcIdx);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Br, xCond);

            il.MarkLabel(xBody);
            il.Emit(OpCodes.Ldloc, locPixels);
            il.Emit(OpCodes.Ldloc, locRowBase);
            il.Emit(OpCodes.Ldloc, locX);
            il.Emit(OpCodes.Add);

            il.Emit(OpCodes.Ldloc, locColors); il.Emit(OpCodes.Ldloc, locSrcIdx); il.Emit(OpCodes.Ldelema, vec3Type); il.Emit(OpCodes.Ldfld, v3X);
            il.Emit(OpCodes.Ldloc, locColors); il.Emit(OpCodes.Ldloc, locSrcIdx); il.Emit(OpCodes.Ldelema, vec3Type); il.Emit(OpCodes.Ldfld, v3Y);
            il.Emit(OpCodes.Ldloc, locColors); il.Emit(OpCodes.Ldloc, locSrcIdx); il.Emit(OpCodes.Ldelema, vec3Type); il.Emit(OpCodes.Ldfld, v3Z);
            il.Emit(OpCodes.Ldloc, locBright);
            il.Emit(OpCodes.Call, packRgb);
            il.Emit(OpCodes.Stelem_I4);

            il.Emit(OpCodes.Ldloc, locSrcIdx); il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locSrcIdx);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);

            il.MarkLabel(xCond);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Blt, xBody);

            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);
            il.MarkLabel(yCond);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Blt, yBody);

            il.Emit(OpCodes.Ldloc, locEngine); il.Emit(OpCodes.Ldfld, activeAreaField); il.Emit(OpCodes.Stloc, locArea);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloca, locArea); il.Emit(OpCodes.Ldfld, rectX); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloca, locArea); il.Emit(OpCodes.Ldfld, rectY); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldloc, locW); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locH); il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(fail);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (ReadAndPackLightMapDelegate)dm.CreateDelegate(typeof(ReadAndPackLightMapDelegate));
        }

        internal static CreateEffectDelegate BuildCreateEffect(Type mainType)
        {
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            if (mainInst == null || getGd == null) return null;

            Type gdType = getGd.ReturnType;
            Type effectType = gdType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Effect", false);
            if (effectType == null) return null;

            ConstructorInfo ctor = effectType.GetConstructor(new[] { gdType, typeof(byte[]) });
            MethodInfo getParams = effectType.GetProperty("Parameters", InstAny)?.GetGetMethod(true);
            Type epCollType = getParams?.ReturnType;
            MethodInfo getParamByName = epCollType?.GetMethod("get_Item", InstAny, null, new[] { typeof(string) }, null);
            if (ctor == null || getParams == null || getParamByName == null) return null;

            var dm = new DynamicMethod(
                "GpuCreateLightEffect",
                typeof(object),
                new[] { typeof(byte[]), typeof(object).MakeByRefType(), typeof(object).MakeByRefType() },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locEff = il.DeclareLocal(effectType);

            il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Callvirt, getGd);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Newobj, ctor); il.Emit(OpCodes.Stloc, locEff);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locEff); il.Emit(OpCodes.Callvirt, getParams);
            il.Emit(OpCodes.Ldstr, "LightMapTexture"); il.Emit(OpCodes.Callvirt, getParamByName); il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locEff); il.Emit(OpCodes.Callvirt, getParams);
            il.Emit(OpCodes.Ldstr, "LightTransform"); il.Emit(OpCodes.Callvirt, getParamByName); il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldloc, locEff);
            il.Emit(OpCodes.Ret);

            return (CreateEffectDelegate)dm.CreateDelegate(typeof(CreateEffectDelegate));
        }

        internal static CreateTextureDelegate BuildCreateLightTexture(Type mainType)
        {
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            if (mainInst == null || getGd == null) return null;

            Type gdType = getGd.ReturnType;
            Type tex2dType = gdType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", false);
            Type sfType = gdType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.SurfaceFormat", false);
            if (tex2dType == null || sfType == null) return null;

            int colorFmt = Convert.ToInt32(Enum.Parse(sfType, "Color"));
            ConstructorInfo ctor = tex2dType.GetConstructor(new[] { gdType, typeof(int), typeof(int), typeof(bool), sfType });
            if (ctor == null) return null;

            var dm = new DynamicMethod("GpuCreateLightTex", typeof(object), new[] { typeof(int), typeof(int) }, mainType, true);
            ILGenerator il = dm.GetILGenerator();

            il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Callvirt, getGd);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldc_I4, colorFmt);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Ret);

            return (CreateTextureDelegate)dm.CreateDelegate(typeof(CreateTextureDelegate));
        }

        internal static UploadTextureDelegate BuildUploadLightTexture(Type mainType)
        {
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            if (mainInst == null || getGd == null) return null;

            Type gdType = getGd.ReturnType;
            Type tex2dType = gdType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", false);
            MethodInfo getTextures = gdType.GetProperty("Textures", InstAny)?.GetGetMethod(true);
            MethodInfo setTexItem = getTextures?.ReturnType.GetMethod("set_Item", InstAny);
            if (tex2dType == null || getTextures == null || setTexItem == null) return null;

            MethodInfo setDataGeneric = null;
            foreach (MethodInfo m in tex2dType.GetMethods(InstAny))
            {
                if (m.Name != "SetData" || !m.IsGenericMethodDefinition) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 3 && ps[1].ParameterType == typeof(int) && ps[2].ParameterType == typeof(int))
                {
                    setDataGeneric = m.MakeGenericMethod(typeof(uint));
                    break;
                }
            }
            if (setDataGeneric == null) return null;

            var dm = new DynamicMethod("GpuUploadLightTex", typeof(void), new[] { typeof(object), typeof(uint[]), typeof(int) }, mainType, true);
            ILGenerator il = dm.GetILGenerator();

            il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Callvirt, getGd); il.Emit(OpCodes.Callvirt, getTextures);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Callvirt, setTexItem);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, tex2dType);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, setDataGeneric);
            il.Emit(OpCodes.Ret);

            return (UploadTextureDelegate)dm.CreateDelegate(typeof(UploadTextureDelegate));
        }

        internal static TextureHealthDelegate BuildTextureHealthChecker(Type mainType)
        {
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            Type tex2dType = getGd?.ReturnType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", false);
            if (tex2dType == null) return null;

            MethodInfo getDisposed = tex2dType.GetProperty("IsDisposed", InstAny)?.GetGetMethod(true);
            MethodInfo getW = tex2dType.GetProperty("Width", InstAny)?.GetGetMethod(true);
            MethodInfo getH = tex2dType.GetProperty("Height", InstAny)?.GetGetMethod(true);
            if (getDisposed == null || getW == null || getH == null) return null;

            var dm = new DynamicMethod(
                "GpuTexHealth", typeof(bool),
                new[] { typeof(object), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
                tex2dType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder loc = il.DeclareLocal(tex2dType);
            Label bad = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brfalse_S, bad);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, tex2dType); il.Emit(OpCodes.Stloc, loc);
            il.Emit(OpCodes.Ldloc, loc); il.Emit(OpCodes.Callvirt, getDisposed); il.Emit(OpCodes.Brtrue_S, bad);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, loc); il.Emit(OpCodes.Callvirt, getW); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, loc); il.Emit(OpCodes.Callvirt, getH); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);

            il.MarkLabel(bad);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);
            return (TextureHealthDelegate)dm.CreateDelegate(typeof(TextureHealthDelegate));
        }

        internal static BindLightParamsDelegate BuildBindLightParams(Type mainType)
        {
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            Assembly xnaGfx = getGd?.ReturnType.Assembly;
            Assembly xnaCore = mainType.GetField("screenPosition", StaticAny)?.FieldType.Assembly;
            if (xnaGfx == null || xnaCore == null) return null;

            Type epType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.EffectParameter", false);
            Type texType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Texture", false);
            Type vec4Type = xnaCore.GetType("Microsoft.Xna.Framework.Vector4", false);
            if (epType == null || texType == null || vec4Type == null) return null;

            MethodInfo setTex = epType.GetMethod("SetValue", InstAny, null, new[] { texType }, null);
            MethodInfo setVec4 = epType.GetMethod("SetValue", InstAny, null, new[] { vec4Type }, null);
            ConstructorInfo vec4Ctor = vec4Type.GetConstructor(new[] { typeof(float), typeof(float), typeof(float), typeof(float) });
            if (setTex == null || setVec4 == null || vec4Ctor == null) return null;

            var dm = new DynamicMethod(
                "GpuBindLightParams", typeof(void),
                new[] { typeof(object), typeof(object), typeof(object), typeof(float), typeof(float), typeof(float), typeof(float) },
                mainType, true);
            ILGenerator il = dm.GetILGenerator();

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, epType);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Castclass, texType);
            il.Emit(OpCodes.Callvirt, setTex);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Castclass, epType);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Newobj, vec4Ctor);
            il.Emit(OpCodes.Callvirt, setVec4);
            il.Emit(OpCodes.Ret);

            return (BindLightParamsDelegate)dm.CreateDelegate(typeof(BindLightParamsDelegate));
        }

        /// <summary>
        /// Restores GraphicsDevice.Textures[1] = null and GraphicsDevice.SamplerStates[1] = SamplerState.LinearWrap
        /// after GpuLightComposite.fx finishes. Strange Dyes (ArmorShaderData) bind their noise texture to
        /// Textures[1] without resetting SamplerStates[1], so leaving LinearClamp bound breaks scrolling dye UVs.
        /// </summary>
        internal static RestoreSamplerStateDelegate BuildRestoreSamplerSlot1(Type mainType)
        {
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            if (mainInst == null || getGd == null) return null;

            Type gdType = getGd.ReturnType;
            Assembly xnaGfx = gdType.Assembly;
            MethodInfo getTextures = gdType.GetProperty("Textures", InstAny)?.GetGetMethod(true);
            MethodInfo getSamplers = gdType.GetProperty("SamplerStates", InstAny)?.GetGetMethod(true);
            Type texType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Texture", false);
            Type samplerType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SamplerState", false);
            FieldInfo linearWrap = samplerType?.GetField("LinearWrap", StaticAny);
            MethodInfo setTexItem = getTextures?.ReturnType.GetMethod("set_Item", InstAny, null, new[] { typeof(int), texType }, null);
            MethodInfo setSamplerItem = getSamplers?.ReturnType.GetMethod("set_Item", InstAny, null, new[] { typeof(int), samplerType }, null);

            if (getTextures == null || getSamplers == null || texType == null || samplerType == null
                || linearWrap == null || setTexItem == null || setSamplerItem == null)
                return null;

            var dm = new DynamicMethod("GpuRestoreSamplerSlot1", typeof(void), Type.EmptyTypes, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locGd = il.DeclareLocal(gdType);
            Label done = il.DefineLabel();

            il.Emit(OpCodes.Ldsfld, mainInst);
            il.Emit(OpCodes.Brfalse_S, done);
            il.Emit(OpCodes.Ldsfld, mainInst);
            il.Emit(OpCodes.Callvirt, getGd);
            il.Emit(OpCodes.Stloc, locGd);
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Brfalse_S, done);

            // gd.Textures[1] = null;
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Callvirt, getTextures);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, setTexItem);

            // gd.SamplerStates[1] = SamplerState.LinearWrap;
            il.Emit(OpCodes.Ldloc, locGd);
            il.Emit(OpCodes.Callvirt, getSamplers);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldsfld, linearWrap);
            il.Emit(OpCodes.Callvirt, setSamplerItem);

            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
            return (RestoreSamplerStateDelegate)dm.CreateDelegate(typeof(RestoreSamplerStateDelegate));
        }

        /// <summary>
        /// Scans Main.tile[x, y].wall across [minX..maxX] x [minY..maxY] and returns true as soon
        /// as any animated wall type (from Main.DoUpdate_AnimateWalls) is encountered.
        /// Zero allocations; short-circuits on the first animated wall tile.
        /// </summary>
        internal static HasAnimatedWallDelegate BuildHasAnimatedWall(Type mainType)
        {
            FieldInfo tileField = mainType.GetField("tile", StaticAny);
            FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
            FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
            MethodInfo arrGet = tileField?.FieldType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
            Type tileType = arrGet?.ReturnType;
            FieldInfo wallField = tileType?.GetField("wall", InstAny);
            if (tileField == null || maxXField == null || maxYField == null || arrGet == null || tileType == null || wallField == null)
                return null;

            var dm = new DynamicMethod(
                "GpuHasAnimatedWall",
                typeof(bool),
                new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool[]) },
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
            LocalBuilder locTile = il.DeclareLocal(tileType);
            LocalBuilder locWall = il.DeclareLocal(typeof(int));
            LocalBuilder locFlagsLen = il.DeclareLocal(typeof(int));

            Label retFalse = il.DefineLabel();
            Label x0Ok = il.DefineLabel(), x1Ok = il.DefineLabel(), y0Ok = il.DefineLabel(), y1Ok = il.DefineLabel();
            Label loopXCond = il.DefineLabel(), loopXBody = il.DefineLabel(), loopXNext = il.DefineLabel();
            Label loopYCond = il.DefineLabel(), loopYBody = il.DefineLabel(), loopYNext = il.DefineLabel();

            il.Emit(OpCodes.Ldsfld, tileField); il.Emit(OpCodes.Stloc, locTiles);
            il.Emit(OpCodes.Ldloc, locTiles); il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Stloc, locFlagsLen);

            // Clamp x0, x1, y0, y1 to [0, maxTilesX/Y - 1]
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, locX0);
            il.Emit(OpCodes.Ldloc, locX0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Bge_S, x0Ok);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locX0);
            il.MarkLabel(x0Ok);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stloc, locX1);
            il.Emit(OpCodes.Ldloc, locX1); il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ble_S, x1Ok);
            il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locX1);
            il.MarkLabel(x1Ok);

            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stloc, locY0);
            il.Emit(OpCodes.Ldloc, locY0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Bge_S, y0Ok);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locY0);
            il.MarkLabel(y0Ok);

            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Stloc, locY1);
            il.Emit(OpCodes.Ldloc, locY1); il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ble_S, y1Ok);
            il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locY1);
            il.MarkLabel(y1Ok);

            il.Emit(OpCodes.Ldloc, locX0); il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Br, loopXCond);

            il.MarkLabel(loopXBody);
            il.Emit(OpCodes.Ldloc, locY0); il.Emit(OpCodes.Stloc, locY);
            il.Emit(OpCodes.Br_S, loopYCond);

            il.MarkLabel(loopYBody);
            il.Emit(OpCodes.Ldloc, locTiles); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Call, arrGet); il.Emit(OpCodes.Stloc, locTile);
            il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Brfalse_S, loopYNext);
            il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, wallField); il.Emit(OpCodes.Stloc, locWall);
            il.Emit(OpCodes.Ldloc, locWall); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble_S, loopYNext);
            il.Emit(OpCodes.Ldloc, locWall); il.Emit(OpCodes.Ldloc, locFlagsLen); il.Emit(OpCodes.Bge_S, loopYNext);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locWall); il.Emit(OpCodes.Ldelem_U1);
            il.Emit(OpCodes.Brfalse_S, loopYNext);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);

            il.MarkLabel(loopYNext);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);
            il.MarkLabel(loopYCond);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locY1); il.Emit(OpCodes.Ble_S, loopYBody);

            il.MarkLabel(loopXNext);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);
            il.MarkLabel(loopXCond);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locX1); il.Emit(OpCodes.Ble, loopXBody);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (HasAnimatedWallDelegate)dm.CreateDelegate(typeof(HasAnimatedWallDelegate));
        }

        /// <summary>
        /// Scans Main.tile[x, y] across [minX..maxX] x [minY..maxY] and returns true as soon
        /// as any active animated solid-layer tile (from Main.AnimateTiles + TileDrawing.IsTileDrawLayerSolid)
        /// is encountered. Zero allocations; short-circuits on the first animated solid tile.
        /// </summary>
        internal static HasAnimatedTileDelegate BuildHasAnimatedTile(Type mainType, Type tdType = null)
        {
            FieldInfo tileField = mainType.GetField("tile", StaticAny);
            FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
            FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            FieldInfo tilesRendererField = mainType.GetField("TilesRenderer", InstAny);
            if (tdType == null)
                tdType = mainType.Assembly.GetType("Terraria.GameContent.Drawing.TileDrawing", false);
            MethodInfo isSolidMethod = tdType?.GetMethod("IsTileDrawLayerSolid", InstAny | StaticAny, null, new[] { typeof(ushort) }, null);
            MethodInfo arrGet = tileField?.FieldType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
            Type tileType = arrGet?.ReturnType;
            MethodInfo activeMethod = tileType?.GetMethod("active", InstAny, null, Type.EmptyTypes, null);
            FieldInfo typeField = tileType?.GetField("type", InstAny);
            if (tileField == null || maxXField == null || maxYField == null || isSolidMethod == null
                || arrGet == null || tileType == null || activeMethod == null || typeField == null)
                return null;
            if (!isSolidMethod.IsStatic && (mainInst == null || tilesRendererField == null))
                return null;

            var dm = new DynamicMethod(
                "GpuHasAnimatedTile",
                typeof(bool),
                new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool[]) },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locTiles = il.DeclareLocal(tileField.FieldType);
            LocalBuilder locTr = !isSolidMethod.IsStatic ? il.DeclareLocal(tilesRendererField.FieldType) : null;
            LocalBuilder locX0 = il.DeclareLocal(typeof(int));
            LocalBuilder locX1 = il.DeclareLocal(typeof(int));
            LocalBuilder locY0 = il.DeclareLocal(typeof(int));
            LocalBuilder locY1 = il.DeclareLocal(typeof(int));
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locY = il.DeclareLocal(typeof(int));
            LocalBuilder locTile = il.DeclareLocal(tileType);
            LocalBuilder locType = il.DeclareLocal(typeof(int));
            LocalBuilder locFlagsLen = il.DeclareLocal(typeof(int));

            Label retFalse = il.DefineLabel();
            Label x0Ok = il.DefineLabel(), x1Ok = il.DefineLabel(), y0Ok = il.DefineLabel(), y1Ok = il.DefineLabel();
            Label loopXCond = il.DefineLabel(), loopXBody = il.DefineLabel();
            Label loopYCond = il.DefineLabel(), loopYBody = il.DefineLabel(), loopYNext = il.DefineLabel();

            il.Emit(OpCodes.Ldsfld, tileField); il.Emit(OpCodes.Stloc, locTiles);
            il.Emit(OpCodes.Ldloc, locTiles); il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Stloc, locFlagsLen);

            if (!isSolidMethod.IsStatic)
            {
                il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Brfalse, retFalse);
                il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Ldfld, tilesRendererField); il.Emit(OpCodes.Stloc, locTr);
                il.Emit(OpCodes.Ldloc, locTr); il.Emit(OpCodes.Brfalse, retFalse);
            }

            // Clamp x0, x1, y0, y1 to [0, maxTilesX/Y - 1]
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, locX0);
            il.Emit(OpCodes.Ldloc, locX0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Bge_S, x0Ok);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locX0);
            il.MarkLabel(x0Ok);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stloc, locX1);
            il.Emit(OpCodes.Ldloc, locX1); il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ble_S, x1Ok);
            il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locX1);
            il.MarkLabel(x1Ok);

            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stloc, locY0);
            il.Emit(OpCodes.Ldloc, locY0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Bge_S, y0Ok);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locY0);
            il.MarkLabel(y0Ok);

            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Stloc, locY1);
            il.Emit(OpCodes.Ldloc, locY1); il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ble_S, y1Ok);
            il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locY1);
            il.MarkLabel(y1Ok);

            il.Emit(OpCodes.Ldloc, locX0); il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Br, loopXCond);

            il.MarkLabel(loopXBody);
            il.Emit(OpCodes.Ldloc, locY0); il.Emit(OpCodes.Stloc, locY);
            il.Emit(OpCodes.Br, loopYCond);

            il.MarkLabel(loopYBody);
            il.Emit(OpCodes.Ldloc, locTiles); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Call, arrGet); il.Emit(OpCodes.Stloc, locTile);
            il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Brfalse_S, loopYNext);
            il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Callvirt, activeMethod); il.Emit(OpCodes.Brfalse_S, loopYNext);
            il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, typeField); il.Emit(OpCodes.Stloc, locType);
            il.Emit(OpCodes.Ldloc, locType); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ble_S, loopYNext);
            il.Emit(OpCodes.Ldloc, locType); il.Emit(OpCodes.Ldloc, locFlagsLen); il.Emit(OpCodes.Bge_S, loopYNext);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locType); il.Emit(OpCodes.Ldelem_U1);
            il.Emit(OpCodes.Brfalse_S, loopYNext);

            // Filter to solid-layer tiles only so non-solid animated tiles (torches/campfires in tile2Target)
            // do not force full rebuilds of solid tileTarget.
            if (!isSolidMethod.IsStatic)
                il.Emit(OpCodes.Ldloc, locTr);
            il.Emit(OpCodes.Ldloc, locType);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(isSolidMethod.IsStatic ? OpCodes.Call : OpCodes.Callvirt, isSolidMethod);
            il.Emit(OpCodes.Brfalse_S, loopYNext);

            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);

            il.MarkLabel(loopYNext);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);
            il.MarkLabel(loopYCond);
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locY1); il.Emit(OpCodes.Ble, loopYBody);

            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);
            il.MarkLabel(loopXCond);
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locX1); il.Emit(OpCodes.Ble, loopXBody);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (HasAnimatedTileDelegate)dm.CreateDelegate(typeof(HasAnimatedTileDelegate));
        }

        internal static ReadWslBoundsDelegate BuildReadWslBounds(Type wslType)
        {
            FieldInfo targetField = wslType.GetField("_target", InstAny);
            FieldInfo posField = wslType.GetField("_position", InstAny);
            if (targetField == null || posField == null) return null;

            Type rtType = targetField.FieldType;
            Type vec2Type = posField.FieldType;
            MethodInfo getDisposed = rtType.GetProperty("IsDisposed", InstAny)?.GetGetMethod(true);
            MethodInfo getLost = rtType.GetProperty("IsContentLost", InstAny)?.GetGetMethod(true);
            MethodInfo getW = rtType.GetProperty("Width", InstAny)?.GetGetMethod(true);
            MethodInfo getH = rtType.GetProperty("Height", InstAny)?.GetGetMethod(true);
            FieldInfo vecX = vec2Type.GetField("X", InstAny);
            FieldInfo vecY = vec2Type.GetField("Y", InstAny);
            if (getDisposed == null || getLost == null || getW == null || getH == null || vecX == null || vecY == null)
                return null;

            var dm = new DynamicMethod(
                "GpuReadWslBounds", typeof(bool),
                new[] { typeof(object), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                wslType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locWsl = il.DeclareLocal(wslType);
            LocalBuilder locRt = il.DeclareLocal(rtType);
            Label fail = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brfalse_S, fail);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, wslType); il.Emit(OpCodes.Stloc, locWsl);
            il.Emit(OpCodes.Ldloc, locWsl); il.Emit(OpCodes.Ldfld, targetField); il.Emit(OpCodes.Stloc, locRt);
            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Brfalse_S, fail);
            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getDisposed); il.Emit(OpCodes.Brtrue_S, fail);
            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getLost); il.Emit(OpCodes.Brtrue_S, fail);

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getW); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getH); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldloc, locWsl); il.Emit(OpCodes.Ldflda, posField); il.Emit(OpCodes.Ldfld, vecX); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locWsl); il.Emit(OpCodes.Ldflda, posField); il.Emit(OpCodes.Ldfld, vecY); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);

            il.MarkLabel(fail);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);
            return (ReadWslBoundsDelegate)dm.CreateDelegate(typeof(ReadWslBoundsDelegate));
        }

        internal static ReadCameraTargetOriginDelegate BuildReadCameraTargetOrigin(Type mainType, Type rtType)
        {
            FieldInfo offRangeField = mainType.GetField("offScreenRange", StaticAny);
            FieldInfo cameraField = mainType.GetField("Camera", StaticAny);
            if (offRangeField == null || cameraField == null) return null;

            MethodInfo getCamCenter = cameraField.FieldType.GetProperty("Center", InstAny)?.GetGetMethod(true);
            MethodInfo getW = rtType.GetProperty("Width", InstAny)?.GetGetMethod(true);
            MethodInfo getH = rtType.GetProperty("Height", InstAny)?.GetGetMethod(true);
            Type vec2Type = getCamCenter?.ReturnType;
            FieldInfo vecX = vec2Type?.GetField("X", InstAny);
            FieldInfo vecY = vec2Type?.GetField("Y", InstAny);
            MethodInfo mathRound = typeof(Math).GetMethod("Round", new[] { typeof(double) });
            if (getCamCenter == null || getW == null || getH == null || vecX == null || vecY == null || mathRound == null)
                return null;

            var dm = new DynamicMethod(
                "GpuReadCamTargetOrigin", typeof(void),
                new[]
                {
                    typeof(object), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(), typeof(float).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType()
                },
                mainType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locRt = il.DeclareLocal(rtType);
            LocalBuilder locCenter = il.DeclareLocal(vec2Type);
            LocalBuilder locNewW = il.DeclareLocal(typeof(int));
            LocalBuilder locNewH = il.DeclareLocal(typeof(int));
            LocalBuilder locOff = il.DeclareLocal(typeof(float));
            LocalBuilder locSx = il.DeclareLocal(typeof(float));
            LocalBuilder locSy = il.DeclareLocal(typeof(float));

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, rtType); il.Emit(OpCodes.Stloc, locRt);
            il.Emit(OpCodes.Ldsfld, cameraField); il.Emit(OpCodes.Callvirt, getCamCenter); il.Emit(OpCodes.Stloc, locCenter);
            il.Emit(OpCodes.Ldsfld, offRangeField); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Stloc, locOff);

            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getW);
            il.Emit(OpCodes.Ldsfld, offRangeField); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, locNewW);

            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getH);
            il.Emit(OpCodes.Ldsfld, offRangeField); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, locNewH);

            il.Emit(OpCodes.Ldloca, locCenter); il.Emit(OpCodes.Ldfld, vecX);
            il.Emit(OpCodes.Ldloc, locNewW); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Sub); il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Call, mathRound); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Stloc, locSx);

            il.Emit(OpCodes.Ldloca, locCenter); il.Emit(OpCodes.Ldfld, vecY);
            il.Emit(OpCodes.Ldloc, locNewH); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Sub); il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Call, mathRound); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Stloc, locSy);

            il.Emit(OpCodes.Ldarg_1); 
il.Emit(OpCodes.Ldloc, locSx); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locSy); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldloc, locSx); il.Emit(OpCodes.Ldloc, locOff); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locSy); il.Emit(OpCodes.Ldloc, locOff); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldloc, locNewW); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldloc, locNewH); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ret);

            return (ReadCameraTargetOriginDelegate)dm.CreateDelegate(typeof(ReadCameraTargetOriginDelegate));
        }

        internal static DrawWallTargetWithEffectDelegate BuildDrawWallTargetWithEffect(Type mainType, Type wslType)
            => BuildDrawLayerTargetWithEffect(mainType, wslType, "wallTarget");

        internal static DrawWallTargetWithEffectDelegate BuildDrawLayerTargetWithEffect(Type mainType, Type wslType, string targetFieldName)
        {
            FieldInfo sbField = mainType.GetField("spriteBatch", StaticAny);
            FieldInfo layerField = mainType.GetField(targetFieldName, StaticAny);
            FieldInfo screenPosField = mainType.GetField("screenPosition", StaticAny);
            FieldInfo rastField = mainType.GetField("Rasterizer", StaticAny);
            MethodInfo getDefaultSampler = mainType.GetProperty("DefaultSamplerState", StaticAny)?.GetGetMethod(true);
            MethodInfo getTransform = mainType.GetProperty("Transform", StaticAny)?.GetGetMethod(true);
            if (sbField == null || layerField == null || screenPosField == null || rastField == null
                || getDefaultSampler == null || getTransform == null)
                return null;

            Type sbType = sbField.FieldType;
            Assembly xnaGfx = sbType.Assembly;
            Assembly xnaCore = screenPosField.FieldType.Assembly;
            Type sortModeType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SpriteSortMode", false);
            Type blendType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BlendState", false);
            Type samplerType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SamplerState", false);
            Type depthType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.DepthStencilState", false);
            Type rastType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.RasterizerState", false);
            Type effectType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Effect", false);
            Type tex2dType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", false);
            Type matrixType = xnaCore.GetType("Microsoft.Xna.Framework.Matrix", false);
            Type vec2Type = screenPosField.FieldType;
            Type colorType = xnaCore.GetType("Microsoft.Xna.Framework.Color", false);

            MethodInfo sbBegin = sbType.GetMethod("Begin", InstAny, null,
                new[] { sortModeType, blendType, samplerType, depthType, rastType, effectType, matrixType }, null);
            MethodInfo sbEnd = sbType.GetMethod("End", InstAny, null, Type.EmptyTypes, null);
            MethodInfo sbDraw = sbType.GetMethod("Draw", InstAny, null, new[] { tex2dType, vec2Type, colorType }, null);
            FieldInfo alphaBlend = blendType?.GetField("AlphaBlend", StaticAny);
            FieldInfo depthNone = depthType?.GetField("None", StaticAny);
            MethodInfo getTex = wslType.GetProperty("Texture", InstAny)?.GetGetMethod(true);
            MethodInfo getPos = wslType.GetProperty("Position", InstAny)?.GetGetMethod(true);
            MethodInfo vecSub = vec2Type.GetMethod("op_Subtraction", StaticAny, null, new[] { vec2Type, vec2Type }, null);
            MethodInfo colorWhite = colorType?.GetProperty("White", StaticAny)?.GetGetMethod(true);

            if (sbBegin == null || sbEnd == null || sbDraw == null || alphaBlend == null || depthNone == null
                || getTex == null || getPos == null || vecSub == null || colorWhite == null)
                return null;

            var dm = new DynamicMethod("GpuDraw_" + targetFieldName + "_WithEffect", typeof(void), new[] { typeof(object) }, mainType, true);
            ILGenerator il = dm.GetILGenerator();

            // spriteBatch.End();
            il.Emit(OpCodes.Ldsfld, sbField); il.Emit(OpCodes.Callvirt, sbEnd);

            // spriteBatch.Begin(Deferred, AlphaBlend, DefaultSamplerState, None, Rasterizer, (Effect)lightEffect, Transform);
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldsfld, alphaBlend);
            il.Emit(OpCodes.Call, getDefaultSampler);
            il.Emit(OpCodes.Ldsfld, depthNone);
            il.Emit(OpCodes.Ldsfld, rastField);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, effectType);
            il.Emit(OpCodes.Call, getTransform);
            il.Emit(OpCodes.Callvirt, sbBegin);

            il.BeginExceptionBlock();
            // spriteBatch.Draw(layerTarget.Texture, layerTarget.Position - screenPosition, Color.White);
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Ldsfld, layerField); il.Emit(OpCodes.Callvirt, getTex);
            il.Emit(OpCodes.Ldsfld, layerField); il.Emit(OpCodes.Callvirt, getPos);
            il.Emit(OpCodes.Ldsfld, screenPosField); il.Emit(OpCodes.Call, vecSub);
            il.Emit(OpCodes.Call, colorWhite);
            il.Emit(OpCodes.Callvirt, sbDraw);

            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldsfld, sbField); il.Emit(OpCodes.Callvirt, sbEnd);
            il.EndExceptionBlock();

            // Restore spriteBatch for subsequent draws in the same batch
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldsfld, alphaBlend);
            il.Emit(OpCodes.Call, getDefaultSampler);
            il.Emit(OpCodes.Ldsfld, depthNone);
            il.Emit(OpCodes.Ldsfld, rastField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, getTransform);
            il.Emit(OpCodes.Callvirt, sbBegin);
            il.Emit(OpCodes.Ret);

            return (DrawWallTargetWithEffectDelegate)dm.CreateDelegate(typeof(DrawWallTargetWithEffectDelegate));
        }

        internal static ExecuteScrollBlitDelegate BuildExecuteScrollBlit(Type mainType, Type rtType)
        {
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            FieldInfo sbField = mainType.GetField("spriteBatch", StaticAny);
            FieldInfo screenPosField = mainType.GetField("screenPosition", StaticAny);
            FieldInfo screenWField = mainType.GetField("screenWidth", StaticAny);
            FieldInfo screenHField = mainType.GetField("screenHeight", StaticAny);
            FieldInfo gvmField = mainType.GetField("GameViewMatrix", StaticAny);
            MethodInfo getScreenSize = mainType.GetProperty("ScreenSize", StaticAny)?.GetGetMethod(true);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", InstAny)?.GetGetMethod(true);
            if (mainInst == null || sbField == null || screenPosField == null || screenWField == null
                || screenHField == null || gvmField == null || getScreenSize == null || getGd == null)
                return null;

            Type sbType = sbField.FieldType;
            Type gdType = getGd.ReturnType;
            Type vec2Type = screenPosField.FieldType;
            Type pointType = getScreenSize.ReturnType;
            Assembly xnaGfx = gdType.Assembly;
            Assembly xnaCore = vec2Type.Assembly;

            Type sortModeType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SpriteSortMode", false);
            Type blendType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.BlendState", false);
            Type samplerType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.SamplerState", false);
            Type depthType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.DepthStencilState", false);
            Type rastType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.RasterizerState", false);
            Type tex2dType = xnaGfx.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", false);
            Type rectType = xnaCore.GetType("Microsoft.Xna.Framework.Rectangle", false);
            Type colorType = xnaCore.GetType("Microsoft.Xna.Framework.Color", false);
            Type nullRectType = rectType != null ? typeof(Nullable<>).MakeGenericType(rectType) : null;

            FieldInfo pointX = pointType.GetField("X", InstAny);
            FieldInfo pointY = pointType.GetField("Y", InstAny);
            ConstructorInfo vec2Ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });
            MethodInfo vec2One = vec2Type.GetProperty("One", StaticAny)?.GetGetMethod(true);
            ConstructorInfo rectCtor = rectType?.GetConstructor(new[] { typeof(int), typeof(int), typeof(int), typeof(int) });
            ConstructorInfo nullRectCtor = nullRectType?.GetConstructor(new[] { rectType });

            MethodInfo getZoom = gvmField.FieldType.GetProperty("Zoom", InstAny)?.GetGetMethod(true);
            MethodInfo setZoom = gvmField.FieldType.GetProperty("Zoom", InstAny)?.GetSetMethod(true);
            MethodInfo getRts = gdType.GetMethod("GetRenderTargets", InstAny, null, Type.EmptyTypes, null);
            MethodInfo setRt = gdType.GetMethod("SetRenderTarget", InstAny, null, new[] { rtType }, null);
            MethodInfo setRts = gdType.GetMethod("SetRenderTargets", InstAny, null, new[] { getRts?.ReturnType }, null);
            MethodInfo clearGd = colorType != null ? gdType.GetMethod("Clear", InstAny, null, new[] { colorType }, null) : null;
            MethodInfo colorTrans = colorType?.GetProperty("Transparent", StaticAny)?.GetGetMethod(true);
            MethodInfo colorWhite = colorType?.GetProperty("White", StaticAny)?.GetGetMethod(true);

            MethodInfo sbBegin = sbType.GetMethod("Begin", InstAny, null,
                new[] { sortModeType, blendType, samplerType, depthType, rastType }, null);
            MethodInfo sbDraw = (tex2dType != null && rectType != null && nullRectType != null && colorType != null)
                ? sbType.GetMethod("Draw", InstAny, null, new[] { tex2dType, rectType, nullRectType, colorType }, null)
                : null;
            MethodInfo sbEnd = sbType.GetMethod("End", InstAny, null, Type.EmptyTypes, null);
            FieldInfo blendOpaque = blendType?.GetField("Opaque", StaticAny);
            FieldInfo samplerPoint = samplerType?.GetField("PointClamp", StaticAny);
            FieldInfo depthNone = depthType?.GetField("None", StaticAny);
            FieldInfo rastNone = rastType?.GetField("CullNone", StaticAny);
            MethodInfo actionInvoke = typeof(Action).GetMethod("Invoke");

            if (pointX == null || pointY == null || vec2Ctor == null || vec2One == null || rectCtor == null || nullRectCtor == null
                || getZoom == null || setZoom == null || getRts == null || setRt == null || setRts == null
                || clearGd == null || colorTrans == null || colorWhite == null || sbBegin == null || sbDraw == null || sbEnd == null
                || blendOpaque == null || samplerPoint == null || depthNone == null || rastNone == null || actionInvoke == null)
                return null;

            var dm = new DynamicMethod(
                "GpuExecuteScrollBlit", typeof(void),
                new[]
                {
                    typeof(object), typeof(object),
                    typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int),
                    typeof(float), typeof(float), typeof(int), typeof(int),
                    typeof(Action), typeof(Action)
                },
                mainType, true);
            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locSrc = il.DeclareLocal(tex2dType);
            LocalBuilder locDst = il.DeclareLocal(rtType);
            LocalBuilder locGd = il.DeclareLocal(gdType);
            LocalBuilder locSavedRts = il.DeclareLocal(getRts.ReturnType);
            LocalBuilder locSavedPos = il.DeclareLocal(vec2Type);
            LocalBuilder locSavedSize = il.DeclareLocal(pointType);
            LocalBuilder locSavedZoom = il.DeclareLocal(vec2Type);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, tex2dType); il.Emit(OpCodes.Stloc, locSrc);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Castclass, rtType); il.Emit(OpCodes.Stloc, locDst);
            il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Callvirt, getGd); il.Emit(OpCodes.Stloc, locGd);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Callvirt, getRts); il.Emit(OpCodes.Stloc, locSavedRts);
            il.Emit(OpCodes.Ldsfld, screenPosField); il.Emit(OpCodes.Stloc, locSavedPos);
            il.Emit(OpCodes.Call, getScreenSize); il.Emit(OpCodes.Stloc, locSavedSize);
            il.Emit(OpCodes.Ldsfld, gvmField); il.Emit(OpCodes.Callvirt, getZoom); il.Emit(OpCodes.Stloc, locSavedZoom);

            il.BeginExceptionBlock();

            // Set Main viewport state for the destination target
            il.Emit(OpCodes.Ldarg_S, (byte)10); il.Emit(OpCodes.Stsfld, screenWField);
            il.Emit(OpCodes.Ldarg_S, (byte)11); il.Emit(OpCodes.Stsfld, screenHField);
            il.Emit(OpCodes.Ldarg_S, (byte)8); il.Emit(OpCodes.Ldarg_S, (byte)9);
            il.Emit(OpCodes.Newobj, vec2Ctor); il.Emit(OpCodes.Stsfld, screenPosField);
            il.Emit(OpCodes.Ldsfld, gvmField); il.Emit(OpCodes.Call, vec2One); il.Emit(OpCodes.Callvirt, setZoom);

            // Bind dstRt and clear to Transparent
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldloc, locDst); il.Emit(OpCodes.Callvirt, setRt);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Call, colorTrans); il.Emit(OpCodes.Callvirt, clearGd);

            // Copy kept region from srcRt -> dstRt via BlendState.Opaque + PointClamp
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Ldc_I4_1); // SpriteSortMode.Immediate
            il.Emit(OpCodes.Ldsfld, blendOpaque);
            il.Emit(OpCodes.Ldsfld, samplerPoint);
            il.Emit(OpCodes.Ldsfld, depthNone);
            il.Emit(OpCodes.Ldsfld, rastNone);
            il.Emit(OpCodes.Callvirt, sbBegin);
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Ldloc, locSrc);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldarg_S, (byte)7);
            il.Emit(OpCodes.Newobj, rectCtor); // dstRect
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldarg_S, (byte)7);
            il.Emit(OpCodes.Newobj, rectCtor); il.Emit(OpCodes.Newobj, nullRectCtor); // srcRect?
            il.Emit(OpCodes.Call, colorWhite);
            il.Emit(OpCodes.Callvirt, sbDraw);

            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Callvirt, sbEnd);
            il.EndExceptionBlock();

            // renderStrip1?.Invoke();
            Label skipS1 = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_S, (byte)12); il.Emit(OpCodes.Brfalse_S, skipS1);
            il.Emit(OpCodes.Ldarg_S, (byte)12); il.Emit(OpCodes.Callvirt, actionInvoke);
            il.MarkLabel(skipS1);

            // renderStrip2?.Invoke();
            Label skipS2 = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_S, (byte)13); il.Emit(OpCodes.Brfalse_S, skipS2);
            il.Emit(OpCodes.Ldarg_S, (byte)13); il.Emit(OpCodes.Callvirt, actionInvoke);
            il.MarkLabel(skipS2);

            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldloc, locSavedRts); il.Emit(OpCodes.Callvirt, setRts);
            il.Emit(OpCodes.Ldloc, locSavedPos); il.Emit(OpCodes.Stsfld, screenPosField);
            il.Emit(OpCodes.Ldloca, locSavedSize); il.Emit(OpCodes.Ldfld, pointX); il.Emit(OpCodes.Stsfld, screenWField);
            il.Emit(OpCodes.Ldloca, locSavedSize); il.Emit(OpCodes.Ldfld, pointY); il.Emit(OpCodes.Stsfld, screenHField);
            il.Emit(OpCodes.Ldsfld, gvmField); il.Emit(OpCodes.Ldloc, locSavedZoom); il.Emit(OpCodes.Callvirt, setZoom);
            il.EndExceptionBlock();

            il.Emit(OpCodes.Ret);
            return (ExecuteScrollBlitDelegate)dm.CreateDelegate(typeof(ExecuteScrollBlitDelegate));
        }

        internal static IsSolidLayerTileDelegate BuildIsSolidLayerTile(Type mainType, Type tdType)
        {
            FieldInfo tileField = mainType.GetField("tile", StaticAny);
            FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
            FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
            FieldInfo mainInst = mainType.GetField("instance", StaticAny);
            FieldInfo tilesRendererField = mainType.GetField("TilesRenderer", InstAny);
            MethodInfo isSolidMethod = tdType?.GetMethod("IsTileDrawLayerSolid", InstAny | StaticAny, null, new[] { typeof(ushort) }, null);
            if (tileField == null || maxXField == null || maxYField == null || isSolidMethod == null)
                return null;
            if (!isSolidMethod.IsStatic && (mainInst == null || tilesRendererField == null))
                return null;

            Type tileArrType = tileField.FieldType;
            MethodInfo arrGet = tileArrType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
            Type tileType = arrGet?.ReturnType;
            MethodInfo activeMethod = tileType?.GetMethod("active", InstAny, null, Type.EmptyTypes, null);
            FieldInfo typeField = tileType?.GetField("type", InstAny);
            if (arrGet == null || tileType == null || activeMethod == null || typeField == null)
                return null;

            var dm = new DynamicMethod("GpuIsSolidLayerTile", typeof(bool), new[] { typeof(int), typeof(int) }, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locTile = il.DeclareLocal(tileType);
            Label retFalse = il.DefineLabel();

            // Bounds check
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt_S, retFalse);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt_S, retFalse);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Bge_S, retFalse);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Bge_S, retFalse);

            // Tile t = Main.tile[x, y]; if (t == null || !t.active()) return false;
            il.Emit(OpCodes.Ldsfld, tileField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, arrGet);
            il.Emit(OpCodes.Stloc, locTile);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Brfalse_S, retFalse);
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Callvirt, activeMethod);
            il.Emit(OpCodes.Brfalse_S, retFalse);

            // return Main.instance.TilesRenderer.IsTileDrawLayerSolid(t.type);
            if (!isSolidMethod.IsStatic)
            {
                Label hasTr = il.DefineLabel();
                il.Emit(OpCodes.Ldsfld, mainInst);
                il.Emit(OpCodes.Ldfld, tilesRendererField);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brtrue_S, hasTr);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Br_S, retFalse);
                il.MarkLabel(hasTr);
            }
            il.Emit(OpCodes.Ldloc, locTile);
            il.Emit(OpCodes.Ldfld, typeField);
            il.Emit(isSolidMethod.IsStatic ? OpCodes.Call : OpCodes.Callvirt, isSolidMethod);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (IsSolidLayerTileDelegate)dm.CreateDelegate(typeof(IsSolidLayerTileDelegate));
        }

        private sealed class PointDictPruner<TPoint>
        {
            private readonly Func<object> _getDict1, _getDict2;
            private readonly Func<TPoint, int> _getX, _getY;
            private TPoint[] _scratch = new TPoint[64];

            public PointDictPruner(Func<object> d1, Func<object> d2, Func<TPoint, int> gx, Func<TPoint, int> gy)
            { _getDict1 = d1; _getDict2 = d2; _getX = gx; _getY = gy; }

            public void Prune(int minX, int maxX, int minY, int maxY)
            {
                PruneOne(_getDict1() as Dictionary<TPoint, int>, minX, maxX, minY, maxY);
                PruneOne(_getDict2() as Dictionary<TPoint, int>, minX, maxX, minY, maxY);
            }

            private void PruneOne(Dictionary<TPoint, int> dict, int minX, int maxX, int minY, int maxY)
            {
                if (dict == null || dict.Count == 0) return;
                int count = 0;
                foreach (KeyValuePair<TPoint, int> kv in dict)
                {
                    int x = _getX(kv.Key), y = _getY(kv.Key);
                    if (x < minX || x > maxX || y < minY || y > maxY)
                    {
                        if (count == _scratch.Length) Array.Resize(ref _scratch, _scratch.Length * 2);
                        _scratch[count++] = kv.Key;
                    }
                }
                for (int i = 0; i < count; i++) dict.Remove(_scratch[i]);
            }
        }

        internal static PruneTileEntityCachesDelegate BuildPruneTileEntityCaches(Type mainType, Type tdType)
        {
            try
            {
                FieldInfo mainInst = mainType.GetField("instance", StaticAny);
                FieldInfo trField = mainType.GetField("TilesRenderer", InstAny);
                FieldInfo dollField = tdType?.GetField("_displayDollTileEntityPositions", InstAny);
                FieldInfo hatField = tdType?.GetField("_hatRackTileEntityPositions", InstAny);
                if (mainInst == null || trField == null || dollField == null || hatField == null || !dollField.FieldType.IsGenericType)
                    return null;
                Type pointType = dollField.FieldType.GetGenericArguments()[0];
                FieldInfo pxField = pointType.GetField("X", InstAny), pyField = pointType.GetField("Y", InstAny);
                if (pxField == null || pyField == null) return null;

                var dmX = new DynamicMethod("GpuPtX", typeof(int), new[] { pointType }, pointType, true);
                var ilX = dmX.GetILGenerator(); ilX.Emit(OpCodes.Ldarga_S, (byte)0); ilX.Emit(OpCodes.Ldfld, pxField); ilX.Emit(OpCodes.Ret);
                var dmY = new DynamicMethod("GpuPtY", typeof(int), new[] { pointType }, pointType, true);
                var ilY = dmY.GetILGenerator(); ilY.Emit(OpCodes.Ldarga_S, (byte)0); ilY.Emit(OpCodes.Ldfld, pyField); ilY.Emit(OpCodes.Ret);

                Type prunerType = typeof(PointDictPruner<>).MakeGenericType(pointType);
                object pruner = Activator.CreateInstance(prunerType,
                    BuildSafeTdDictGetter(mainType, mainInst, trField, dollField),
                    BuildSafeTdDictGetter(mainType, mainInst, trField, hatField),
                    dmX.CreateDelegate(typeof(Func<,>).MakeGenericType(pointType, typeof(int))),
                    dmY.CreateDelegate(typeof(Func<,>).MakeGenericType(pointType, typeof(int))));
                return (PruneTileEntityCachesDelegate)Delegate.CreateDelegate(typeof(PruneTileEntityCachesDelegate), pruner, prunerType.GetMethod("Prune"));
            }
            catch { return null; }
        }

        private static Func<object> BuildSafeTdDictGetter(Type mainType, FieldInfo mainInst, FieldInfo trField, FieldInfo targetField)
        {
            var dm = new DynamicMethod("GpuSafeTd_" + targetField.Name, typeof(object), Type.EmptyTypes, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locMain = il.DeclareLocal(mainType), locTr = il.DeclareLocal(trField.FieldType);
            Label retNull = il.DefineLabel();
            il.Emit(OpCodes.Ldsfld, mainInst); il.Emit(OpCodes.Stloc, locMain);
            il.Emit(OpCodes.Ldloc, locMain); il.Emit(OpCodes.Brfalse_S, retNull);
            il.Emit(OpCodes.Ldloc, locMain); il.Emit(OpCodes.Ldfld, trField); il.Emit(OpCodes.Stloc, locTr);
            il.Emit(OpCodes.Ldloc, locTr); il.Emit(OpCodes.Brfalse_S, retNull);
            il.Emit(OpCodes.Ldloc, locTr); il.Emit(OpCodes.Ldfld, targetField); il.Emit(OpCodes.Ret);
            il.MarkLabel(retNull); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ret);
            return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
        }

    }
}
