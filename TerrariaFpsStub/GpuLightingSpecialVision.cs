using System;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    internal static partial class GpuLightingDelegates
    {
        internal static ApplySpecialVisionOverlayDelegate BuildApplySpecialVisionOverlay(Type mainType, Type tdType)
        {
            try
            {
                FieldInfo tileField = mainType.GetField("tile", StaticAny);
                FieldInfo maxXField = mainType.GetField("maxTilesX", StaticAny);
                FieldInfo maxYField = mainType.GetField("maxTilesY", StaticAny);
                MethodInfo getLocal = mainType.GetProperty("LocalPlayer", StaticAny)?.GetGetMethod(true);
                MethodInfo arrGet = tileField?.FieldType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
                Type tileType = arrGet?.ReturnType;
                Type playerType = getLocal?.ReturnType;
                MethodInfo activeMethod = tileType?.GetMethod("active", InstAny, null, Type.EmptyTypes, null);
                FieldInfo typeField = tileType?.GetField("type", InstAny);
                FieldInfo fxField = tileType?.GetField("frameX", InstAny);
                FieldInfo fyField = tileType?.GetField("frameY", InstAny);

                MethodInfo isSpelunk = mainType.GetMethod("IsTileSpelunkable", StaticAny, null, new[] { typeof(ushort), typeof(short), typeof(short) }, null);
                MethodInfo isDanger = (tdType != null && playerType != null && tileType != null)
                    ? tdType.GetMethod("IsTileDangerous", StaticAny, null, new[] { playerType, typeof(int), typeof(int), tileType, typeof(ushort) }, null)
                    : null;

                MethodInfo isBiome = null;
                Type colorType = null;
                foreach (MethodInfo m in mainType.GetMethods(StaticAny))
                {
                    if (m.Name == "IsTileBiomeSightable" && m.GetParameters().Length == 4)
                    {
                        isBiome = m;
                        colorType = m.GetParameters()[3].ParameterType.GetElementType();
                        break;
                    }
                }
                MethodInfo getR = colorType?.GetProperty("R", InstAny)?.GetGetMethod(true);
                MethodInfo getG = colorType?.GetProperty("G", InstAny)?.GetGetMethod(true);
                MethodInfo getB = colorType?.GetProperty("B", InstAny)?.GetGetMethod(true);
                MethodInfo colorWhite = colorType?.GetProperty("White", StaticAny)?.GetGetMethod(true);
                MethodInfo mergeFn = typeof(GpuLightingMath).GetMethod(nameof(GpuLightingMath.MergeMinRgb), BindingFlags.Public | BindingFlags.Static);

                if (tileField == null || maxXField == null || maxYField == null || getLocal == null
                    || arrGet == null || tileType == null || activeMethod == null || typeField == null
                    || fxField == null || fyField == null || isSpelunk == null || isDanger == null
                    || isBiome == null || getR == null || getG == null || getB == null || colorWhite == null || mergeFn == null)
                    return null;

                var dm = new DynamicMethod(
                    "GpuApplySpecialVision", typeof(void),
                    new[] { typeof(uint[]), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) },
                    mainType, true);
                ILGenerator il = dm.GetILGenerator();

                LocalBuilder locTiles = il.DeclareLocal(tileField.FieldType);
                LocalBuilder locPlayer = il.DeclareLocal(playerType);
                LocalBuilder locMaxX = il.DeclareLocal(typeof(int));
                LocalBuilder locMaxY = il.DeclareLocal(typeof(int));
                LocalBuilder locY = il.DeclareLocal(typeof(int));
                LocalBuilder locX = il.DeclareLocal(typeof(int));
                LocalBuilder locWy = il.DeclareLocal(typeof(int));
                LocalBuilder locWx = il.DeclareLocal(typeof(int));
                LocalBuilder locTile = il.DeclareLocal(tileType);
                LocalBuilder locType = il.DeclareLocal(typeof(ushort));
                LocalBuilder locRow = il.DeclareLocal(typeof(int));
                LocalBuilder locR = il.DeclareLocal(typeof(uint));
                LocalBuilder locG = il.DeclareLocal(typeof(uint));
                LocalBuilder locB = il.DeclareLocal(typeof(uint));
                LocalBuilder locChanged = il.DeclareLocal(typeof(bool));
                LocalBuilder locColor = il.DeclareLocal(colorType);

                Label yCond = il.DefineLabel(), yBody = il.DefineLabel(), yNext = il.DefineLabel();
                Label xCond = il.DefineLabel(), xBody = il.DefineLabel(), xNext = il.DefineLabel();
                Label done = il.DefineLabel(), skipSpel = il.DefineLabel(), skipDang = il.DefineLabel(), skipBiome = il.DefineLabel();
                Label noWrite = il.DefineLabel(), dgOk = il.DefineLabel();

                il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldsfld, tileField); il.Emit(OpCodes.Stloc, locTiles);
                il.Emit(OpCodes.Ldloc, locTiles); il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Call, getLocal); il.Emit(OpCodes.Stloc, locPlayer);
                il.Emit(OpCodes.Ldloc, locPlayer); il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldsfld, maxXField); il.Emit(OpCodes.Stloc, locMaxX);
                il.Emit(OpCodes.Ldsfld, maxYField); il.Emit(OpCodes.Stloc, locMaxY);

                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locY);
                il.Emit(OpCodes.Br, yCond);

                il.MarkLabel(yBody);
                il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locWy);
                il.Emit(OpCodes.Ldloc, locWy); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt, yNext);
                il.Emit(OpCodes.Ldloc, locWy); il.Emit(OpCodes.Ldloc, locMaxY); il.Emit(OpCodes.Bge, yNext);
                il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locRow);

                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locX);
                il.Emit(OpCodes.Br, xCond);

                il.MarkLabel(xBody);
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locWx);
                il.Emit(OpCodes.Ldloc, locWx); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt, xNext);
                il.Emit(OpCodes.Ldloc, locWx); il.Emit(OpCodes.Ldloc, locMaxX); il.Emit(OpCodes.Bge, xNext);

                il.Emit(OpCodes.Ldloc, locTiles); il.Emit(OpCodes.Ldloc, locWx); il.Emit(OpCodes.Ldloc, locWy);
                il.Emit(OpCodes.Callvirt, arrGet); il.Emit(OpCodes.Stloc, locTile);
                il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Brfalse, xNext);
                il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Callvirt, activeMethod); il.Emit(OpCodes.Brfalse, xNext);
                il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, typeField); il.Emit(OpCodes.Stloc, locType);

                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locR);
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locG);
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locB);
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, locChanged);

                // Bit 1: Spelunker (findTreasure) -> R>=200, G>=170
                il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And); il.Emit(OpCodes.Brfalse_S, skipSpel);
                il.Emit(OpCodes.Ldloc, locType); il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, fxField); il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, fyField);
                il.Emit(OpCodes.Call, isSpelunk); il.Emit(OpCodes.Brfalse_S, skipSpel);
                il.Emit(OpCodes.Ldc_I4, 200); il.Emit(OpCodes.Stloc, locR);
                il.Emit(OpCodes.Ldc_I4, 170); il.Emit(OpCodes.Stloc, locG);
                il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stloc, locChanged);
                il.MarkLabel(skipSpel);

                // Bit 2: DangerSense -> R>=255, G>=50, B>=50
                il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.And); il.Emit(OpCodes.Brfalse_S, skipDang);
                il.Emit(OpCodes.Ldloc, locPlayer); il.Emit(OpCodes.Ldloc, locWx); il.Emit(OpCodes.Ldloc, locWy); il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldloc, locType);
                il.Emit(OpCodes.Call, isDanger); il.Emit(OpCodes.Brfalse_S, skipDang);
                il.Emit(OpCodes.Ldc_I4, 255); il.Emit(OpCodes.Stloc, locR);
                il.Emit(OpCodes.Ldloc, locG); il.Emit(OpCodes.Ldc_I4_S, (sbyte)50); il.Emit(OpCodes.Bge_Un_S, dgOk);
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)50); il.Emit(OpCodes.Stloc, locG);
                il.MarkLabel(dgOk);
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)50); il.Emit(OpCodes.Stloc, locB);
                il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stloc, locChanged);
                il.MarkLabel(skipDang);

                // Bit 4: BiomeSight -> max with sightColor
                il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.And); il.Emit(OpCodes.Brfalse_S, skipBiome);
                il.Emit(OpCodes.Call, colorWhite); il.Emit(OpCodes.Stloc, locColor);
                il.Emit(OpCodes.Ldloc, locType); il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, fxField); il.Emit(OpCodes.Ldloc, locTile); il.Emit(OpCodes.Ldfld, fyField);
                il.Emit(OpCodes.Ldloca, locColor); il.Emit(OpCodes.Call, isBiome); il.Emit(OpCodes.Brfalse_S, skipBiome);
                EmitMaxByte(il, locR, locColor, getR);
                EmitMaxByte(il, locG, locColor, getG);
                EmitMaxByte(il, locB, locColor, getB);
                il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stloc, locChanged);
                il.MarkLabel(skipBiome);

                il.Emit(OpCodes.Ldloc, locChanged); il.Emit(OpCodes.Brfalse_S, noWrite);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locRow); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locRow); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldelem_U4);
                il.Emit(OpCodes.Ldloc, locR); il.Emit(OpCodes.Ldloc, locG); il.Emit(OpCodes.Ldloc, locB);
                il.Emit(OpCodes.Call, mergeFn);
                il.Emit(OpCodes.Stelem_I4);
                il.MarkLabel(noWrite);

                il.MarkLabel(xNext);
                il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locX);
                il.MarkLabel(xCond);
                il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Blt, xBody);

                il.MarkLabel(yNext);
                il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locY);
                il.MarkLabel(yCond);
                il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Blt, yBody);

                il.MarkLabel(done);
                il.Emit(OpCodes.Ret);
                return (ApplySpecialVisionOverlayDelegate)dm.CreateDelegate(typeof(ApplySpecialVisionOverlayDelegate));
            }
            catch
            {
                return null;
            }
        }

        private static void EmitMaxByte(ILGenerator il, LocalBuilder locCur, LocalBuilder locColor, MethodInfo getter)
        {
            Label keep = il.DefineLabel(), end = il.DefineLabel();
            il.Emit(OpCodes.Ldloca, locColor); il.Emit(OpCodes.Call, getter);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldloc, locCur);
            il.Emit(OpCodes.Ble_Un_S, keep);
            il.Emit(OpCodes.Stloc, locCur);
            il.Emit(OpCodes.Br_S, end);
            il.MarkLabel(keep);
            il.Emit(OpCodes.Pop);
            il.MarkLabel(end);
        }
    }
}
