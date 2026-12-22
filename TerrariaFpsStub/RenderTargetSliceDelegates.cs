using System;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compiled zero-reflection IL delegates used by RenderTargetPacerHooks for
    /// Main.RenderToTargets staggering and PreserveContents double-buffered slicing.
    /// </summary>
    internal static class RenderTargetSliceDelegates
    {
        internal delegate void ExecuteSlicedTargetDelegate(
            object targetRt, bool clearTarget, bool captureAnchor,
            ref float anchorScreenX, ref float anchorScreenY,
            ref float anchorTargetX, ref float anchorTargetY, Action render);

        internal delegate bool TargetHealthDelegate(object rt, out int width, out int height);

        internal delegate bool HasVisibleLiquidDelegate(int padTiles);

        internal static HasVisibleLiquidDelegate BuildHasVisibleLiquidScanner(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo tileField = mainType?.GetField("tile", StaticAny);
            FieldInfo maxXField = mainType?.GetField("maxTilesX", StaticAny);
            FieldInfo maxYField = mainType?.GetField("maxTilesY", StaticAny);
            FieldInfo screenPosField = mainType?.GetField("screenPosition", StaticAny);
            FieldInfo screenWField = mainType?.GetField("screenWidth", StaticAny);
            FieldInfo screenHField = mainType?.GetField("screenHeight", StaticAny);
            FieldInfo offRangeField = mainType?.GetField("offScreenRange", StaticAny);

            MethodInfo arrGet = tileField?.FieldType.GetMethod("Get", InstAny, null, new[] { typeof(int), typeof(int) }, null);
            Type tileType = arrGet?.ReturnType;
            FieldInfo liquidField = tileType?.GetField("liquid", InstAny);
            FieldInfo vecX = screenPosField?.FieldType.GetField("X", InstAny);
            FieldInfo vecY = screenPosField?.FieldType.GetField("Y", InstAny);

            if (tileField == null || maxXField == null || maxYField == null
                || screenPosField == null || screenWField == null || screenHField == null || offRangeField == null
                || arrGet == null || tileType == null || liquidField == null || vecX == null || vecY == null)
            {
                return null;
            }

            var dm = new DynamicMethod("RtHasVisibleLiquid", typeof(bool), new[] { typeof(int) }, mainType, true);
            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locTiles = il.DeclareLocal(tileField.FieldType);
            LocalBuilder locX0 = il.DeclareLocal(typeof(int));
            LocalBuilder locX1 = il.DeclareLocal(typeof(int));
            LocalBuilder locY0 = il.DeclareLocal(typeof(int));
            LocalBuilder locY1 = il.DeclareLocal(typeof(int));
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locY = il.DeclareLocal(typeof(int));
            LocalBuilder locTile = il.DeclareLocal(tileType);
            LocalBuilder locMax = il.DeclareLocal(typeof(int));
            LocalBuilder locPadPx = il.DeclareLocal(typeof(int));

            Label retTrue = il.DefineLabel();
            Label retFalse = il.DefineLabel();
            Label x0Ok = il.DefineLabel(), x1Ok = il.DefineLabel(), y0Ok = il.DefineLabel(), y1Ok = il.DefineLabel();
            Label loopXCond = il.DefineLabel(), loopXBody = il.DefineLabel(), loopXNext = il.DefineLabel();
            Label loopYCond = il.DefineLabel(), loopYBody = il.DefineLabel(), loopYNext = il.DefineLabel();

            // tiles = Main.tile; if (tiles == null) return true;
            il.Emit(OpCodes.Ldsfld, tileField);
            il.Emit(OpCodes.Stloc, locTiles);
            il.Emit(OpCodes.Ldloc, locTiles);
            il.Emit(OpCodes.Brfalse, retTrue);

            // padPx = offScreenRange + (padTiles << 4)
            il.Emit(OpCodes.Ldsfld, offRangeField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locPadPx);

            // x0 = (int)((screenPos.X - padPx) / 16f); clamp >= 0
            il.Emit(OpCodes.Ldsflda, screenPosField);
            il.Emit(OpCodes.Ldfld, vecX);
            il.Emit(OpCodes.Ldloc, locPadPx);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldc_R4, 0.0625f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locX0);
            il.Emit(OpCodes.Ldloc, locX0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge_S, x0Ok);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locX0);
            il.MarkLabel(x0Ok);

            // x1 = (int)((screenPos.X + screenW + padPx) / 16f); clamp < maxTilesX
            il.Emit(OpCodes.Ldsflda, screenPosField);
            il.Emit(OpCodes.Ldfld, vecX);
            il.Emit(OpCodes.Ldsfld, screenWField);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, locPadPx);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_R4, 0.0625f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locX1);
            il.Emit(OpCodes.Ldsfld, maxXField);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, locMax);
            il.Emit(OpCodes.Ldloc, locX1);
            il.Emit(OpCodes.Ldloc, locMax);
            il.Emit(OpCodes.Ble_S, x1Ok);
            il.Emit(OpCodes.Ldloc, locMax);
            il.Emit(OpCodes.Stloc, locX1);
            il.MarkLabel(x1Ok);

            // y0 = (int)((screenPos.Y - padPx) / 16f); clamp >= 0
            il.Emit(OpCodes.Ldsflda, screenPosField);
            il.Emit(OpCodes.Ldfld, vecY);
            il.Emit(OpCodes.Ldloc, locPadPx);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldc_R4, 0.0625f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locY0);
            il.Emit(OpCodes.Ldloc, locY0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge_S, y0Ok);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locY0);
            il.MarkLabel(y0Ok);

            // y1 = (int)((screenPos.Y + screenH + padPx) / 16f); clamp < maxTilesY
            il.Emit(OpCodes.Ldsflda, screenPosField);
            il.Emit(OpCodes.Ldfld, vecY);
            il.Emit(OpCodes.Ldsfld, screenHField);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, locPadPx);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_R4, 0.0625f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locY1);
            il.Emit(OpCodes.Ldsfld, maxYField);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, locMax);
            il.Emit(OpCodes.Ldloc, locY1);
            il.Emit(OpCodes.Ldloc, locMax);
            il.Emit(OpCodes.Ble_S, y1Ok);
            il.Emit(OpCodes.Ldloc, locMax);
            il.Emit(OpCodes.Stloc, locY1);
            il.MarkLabel(y1Ok);

            // for (x = x0; x <= x1; x++)
            il.Emit(OpCodes.Ldloc, locX0);
            il.Emit(OpCodes.Stloc, locX);
            il.Emit(OpCodes.Br_S, loopXCond);

            il.MarkLabel(loopXBody);
            il.Emit(OpCodes.Ldloc, locY0);
            il.Emit(OpCodes.Stloc, locY);
            il.Emit(OpCodes.Br_S, loopYCond);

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
            il.Emit(OpCodes.Brtrue_S, retTrue);

            il.MarkLabel(loopYNext);
            il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locY);

            il.MarkLabel(loopYCond);
            il.Emit(OpCodes.Ldloc, locY);
            il.Emit(OpCodes.Ldloc, locY1);
            il.Emit(OpCodes.Ble_S, loopYBody);

            il.MarkLabel(loopXNext);
            il.Emit(OpCodes.Ldloc, locX);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locX);

            il.MarkLabel(loopXCond);
            il.Emit(OpCodes.Ldloc, locX);
            il.Emit(OpCodes.Ldloc, locX1);
            il.Emit(OpCodes.Ble_S, loopXBody);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(retTrue);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            return (HasVisibleLiquidDelegate)dm.CreateDelegate(typeof(HasVisibleLiquidDelegate));
        }

        internal static Func<T> BuildStaticFieldGetter<T>(FieldInfo field)
        {
            if (field == null) return null;
            var dm = new DynamicMethod("RtGet_" + field.Name, typeof(T), Type.EmptyTypes, field.DeclaringType, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
        }

        internal static Action<T> BuildStaticFieldSetter<T>(FieldInfo field)
        {
            if (field == null) return null;
            var dm = new DynamicMethod("RtSet_" + field.Name, typeof(void), new[] { typeof(T) }, field.DeclaringType, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stsfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<T>)dm.CreateDelegate(typeof(Action<T>));
        }

        internal static Func<object, bool> BuildInstanceBoolGetter(Type owner, MethodInfo getter)
        {
            if (owner == null || getter == null) return null;
            var dm = new DynamicMethod("RtBool_" + getter.Name, typeof(bool), new[] { typeof(object) }, owner, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
        }

        internal static Action<object, Action> BuildUpdateContentInvoker(Type owner, MethodInfo method)
        {
            if (owner == null || method == null) return null;
            var dm = new DynamicMethod("RtUpdateContent", typeof(void), new[] { typeof(object), typeof(Action) }, owner, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, method);
            il.Emit(OpCodes.Ret);
            return (Action<object, Action>)dm.CreateDelegate(typeof(Action<object, Action>));
        }

        internal static Func<object, object> BuildGetWslTarget(Type wslType, FieldInfo targetField)
        {
            var dm = new DynamicMethod("RtGetWslTarget", typeof(object), new[] { typeof(object) }, wslType, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, wslType);
            il.Emit(OpCodes.Ldfld, targetField);
            il.Emit(OpCodes.Ret);
            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }

        internal static Func<object, object> BuildInstanceObjectFieldGetter(Type owner, FieldInfo field)
        {
            if (owner == null || field == null || field.FieldType.IsValueType) return null;
            var dm = new DynamicMethod("RtGetObj_" + field.Name, typeof(object), new[] { typeof(object) }, owner, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }

        internal static Action<object, object> BuildInstanceObjectFieldSetter(Type owner, FieldInfo field)
        {
            if (owner == null || field == null || field.FieldType.IsValueType) return null;
            var dm = new DynamicMethod("RtSetObj_" + field.Name, typeof(void), new[] { typeof(object), typeof(object) }, owner, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, field.FieldType);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>));
        }

        internal static Func<object> BuildMainTilesRendererGetter(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            FieldInfo instField = mainType?.GetField("instance", StaticAny);
            FieldInfo trField = mainType?.GetField("TilesRenderer", InstAny);
            if (instField == null || trField == null) return null;

            var dm = new DynamicMethod("RtGetTilesRenderer", typeof(object), Type.EmptyTypes, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            Label hasInst = il.DefineLabel();
            il.Emit(OpCodes.Ldsfld, instField);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue_S, hasInst);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(hasInst);
            il.Emit(OpCodes.Ldfld, trField);
            il.Emit(OpCodes.Ret);
            return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
        }

        internal static Action<object, object, float, float> BuildCommitWslTarget(
            Type wslType, FieldInfo targetField, FieldInfo posField, Type vec2Type)
        {
            ConstructorInfo vec2Ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });
            if (vec2Ctor == null) return null;

            var dm = new DynamicMethod(
                "RtCommitWslTarget",
                typeof(void),
                new[] { typeof(object), typeof(object), typeof(float), typeof(float) },
                wslType,
                true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, wslType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, targetField.FieldType);
            il.Emit(OpCodes.Stfld, targetField);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, wslType);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Newobj, vec2Ctor);
            il.Emit(OpCodes.Stfld, posField);
            il.Emit(OpCodes.Ret);
            return (Action<object, object, float, float>)dm.CreateDelegate(typeof(Action<object, object, float, float>));
        }

        internal static TargetHealthDelegate BuildTargetHealthChecker(Type rtType)
        {
            const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            MethodInfo getDisposed = rtType.GetProperty("IsDisposed", Inst)?.GetGetMethod(true);
            MethodInfo getLost = rtType.GetProperty("IsContentLost", Inst)?.GetGetMethod(true);
            MethodInfo getW = rtType.GetProperty("Width", Inst)?.GetGetMethod(true);
            MethodInfo getH = rtType.GetProperty("Height", Inst)?.GetGetMethod(true);
            if (getDisposed == null || getLost == null || getW == null || getH == null) return null;

            var dm = new DynamicMethod(
                "RtCheckHealth",
                typeof(bool),
                new[] { typeof(object), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
                rtType,
                true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder rtLoc = il.DeclareLocal(rtType);
            Label unhealthy = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse_S, unhealthy);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, rtType);
            il.Emit(OpCodes.Stloc, rtLoc);

            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Callvirt, getDisposed);
            il.Emit(OpCodes.Brtrue_S, unhealthy);

            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Callvirt, getLost);
            il.Emit(OpCodes.Brtrue_S, unhealthy);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Callvirt, getW);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Callvirt, getH);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(unhealthy);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (TargetHealthDelegate)dm.CreateDelegate(typeof(TargetHealthDelegate));
        }

        internal static Func<object, object> BuildClonePreserveTarget(Type mainType, Type rtType)
        {
            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo mainInstField = mainType.GetField("instance", AnyStatic);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", AnyInst)?.GetGetMethod(true);
            MethodInfo getW = rtType.GetProperty("Width", AnyInst)?.GetGetMethod(true);
            MethodInfo getH = rtType.GetProperty("Height", AnyInst)?.GetGetMethod(true);
            MethodInfo getFmt = rtType.GetProperty("Format", AnyInst)?.GetGetMethod(true);
            MethodInfo getDepth = rtType.GetProperty("DepthStencilFormat", AnyInst)?.GetGetMethod(true);
            MethodInfo getMsaa = rtType.GetProperty("MultiSampleCount", AnyInst)?.GetGetMethod(true);

            if (mainInstField == null || getGd == null || getW == null || getH == null
                || getFmt == null || getDepth == null || getMsaa == null)
                return null;

            Type gdType = getGd.ReturnType;
            Type usageType = rtType.Assembly.GetType("Microsoft.Xna.Framework.Graphics.RenderTargetUsage", false);
            if (usageType == null) return null;

            int preserveVal = Convert.ToInt32(Enum.Parse(usageType, "PreserveContents"));
            ConstructorInfo ctor = rtType.GetConstructor(new[]
            {
                gdType, typeof(int), typeof(int), typeof(bool),
                getFmt.ReturnType, getDepth.ReturnType, typeof(int), usageType
            });
            if (ctor == null) return null;

            var dm = new DynamicMethod("RtClonePreserve", typeof(object), new[] { typeof(object) }, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder src = il.DeclareLocal(rtType);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, rtType);
            il.Emit(OpCodes.Stloc, src);

            il.Emit(OpCodes.Ldsfld, mainInstField);
            il.Emit(OpCodes.Callvirt, getGd);
            il.Emit(OpCodes.Ldloc, src); il.Emit(OpCodes.Callvirt, getW);
            il.Emit(OpCodes.Ldloc, src); il.Emit(OpCodes.Callvirt, getH);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, src); il.Emit(OpCodes.Callvirt, getFmt);
            il.Emit(OpCodes.Ldloc, src); il.Emit(OpCodes.Callvirt, getDepth);
            il.Emit(OpCodes.Ldloc, src); il.Emit(OpCodes.Callvirt, getMsaa);
            il.Emit(OpCodes.Ldc_I4, preserveVal);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Ret);

            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }

        internal static ExecuteSlicedTargetDelegate BuildExecuteSlicedTarget(Type mainType, Type rtType, Type vec2Type)
        {
            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo screenPosField = mainType.GetField("screenPosition", AnyStatic);
            FieldInfo screenWField = mainType.GetField("screenWidth", AnyStatic);
            FieldInfo screenHField = mainType.GetField("screenHeight", AnyStatic);
            FieldInfo offRangeField = mainType.GetField("offScreenRange", AnyStatic);
            FieldInfo mainInstField = mainType.GetField("instance", AnyStatic);
            FieldInfo cameraField = mainType.GetField("Camera", AnyStatic);
            FieldInfo gvmField = mainType.GetField("GameViewMatrix", AnyStatic);
            MethodInfo getScreenSize = mainType.GetProperty("ScreenSize", AnyStatic)?.GetGetMethod(true);
            MethodInfo getGd = mainType.GetProperty("GraphicsDevice", AnyInst)?.GetGetMethod(true);

            if (screenPosField == null || screenWField == null || screenHField == null || offRangeField == null
                || mainInstField == null || cameraField == null || gvmField == null || getScreenSize == null || getGd == null)
                return null;

            Type pointType = getScreenSize.ReturnType;
            Type gdType = getGd.ReturnType;
            Type camType = cameraField.FieldType;
            Type gvmType = gvmField.FieldType;
            Type colorType = rtType.Assembly.GetType("Microsoft.Xna.Framework.Color", false)
                ?? vec2Type.Assembly.GetType("Microsoft.Xna.Framework.Color", false);

            FieldInfo pointX = pointType.GetField("X", AnyInst);
            FieldInfo pointY = pointType.GetField("Y", AnyInst);
            FieldInfo vecX = vec2Type.GetField("X", AnyInst);
            FieldInfo vecY = vec2Type.GetField("Y", AnyInst);
            ConstructorInfo vec2Ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });
            MethodInfo vec2One = vec2Type.GetProperty("One", AnyStatic)?.GetGetMethod(true);

            MethodInfo getCamCenter = camType.GetProperty("Center", AnyInst)?.GetGetMethod(true);
            MethodInfo getZoom = gvmType.GetProperty("Zoom", AnyInst)?.GetGetMethod(true);
            MethodInfo setZoom = gvmType.GetProperty("Zoom", AnyInst)?.GetSetMethod(true);

            MethodInfo getRtWidth = rtType.GetProperty("Width", AnyInst)?.GetGetMethod(true);
            MethodInfo getRtHeight = rtType.GetProperty("Height", AnyInst)?.GetGetMethod(true);

            MethodInfo getRenderTargets = gdType.GetMethod("GetRenderTargets", AnyInst, null, Type.EmptyTypes, null);
            MethodInfo setRenderTarget = gdType.GetMethod("SetRenderTarget", AnyInst, null, new[] { rtType }, null);
            MethodInfo setRenderTargets = gdType.GetMethod("SetRenderTargets", AnyInst, null, new[] { getRenderTargets?.ReturnType }, null);
            MethodInfo clearGd = colorType != null ? gdType.GetMethod("Clear", AnyInst, null, new[] { colorType }, null) : null;
            MethodInfo colorTransparent = colorType?.GetProperty("Transparent", AnyStatic)?.GetGetMethod(true);
            MethodInfo actionInvoke = typeof(Action).GetMethod("Invoke");
            MethodInfo mathRound = typeof(Math).GetMethod("Round", new[] { typeof(double) });

            if (pointX == null || pointY == null || vecX == null || vecY == null || vec2Ctor == null || vec2One == null
                || getCamCenter == null || getZoom == null || setZoom == null
                || getRtWidth == null || getRtHeight == null
                || getRenderTargets == null || setRenderTarget == null || setRenderTargets == null
                || clearGd == null || colorTransparent == null || actionInvoke == null || mathRound == null)
                return null;

            var dm = new DynamicMethod(
                "RtExecuteSliced",
                typeof(void),
                new[]
                {
                    typeof(object), typeof(bool), typeof(bool),
                    typeof(float).MakeByRefType(), typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(), typeof(float).MakeByRefType(),
                    typeof(Action)
                },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locRt = il.DeclareLocal(rtType);
            LocalBuilder locSavedPos = il.DeclareLocal(vec2Type);
            LocalBuilder locSavedSize = il.DeclareLocal(pointType);
            LocalBuilder locSavedZoom = il.DeclareLocal(vec2Type);
            LocalBuilder locGd = il.DeclareLocal(gdType);
            LocalBuilder locSavedRts = il.DeclareLocal(getRenderTargets.ReturnType);
            LocalBuilder locCamCenter = il.DeclareLocal(vec2Type);
            LocalBuilder locNewW = il.DeclareLocal(typeof(int));
            LocalBuilder locNewH = il.DeclareLocal(typeof(int));
            LocalBuilder locAx = il.DeclareLocal(typeof(float));
            LocalBuilder locAy = il.DeclareLocal(typeof(float));
            LocalBuilder locOff = il.DeclareLocal(typeof(float));

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, rtType); il.Emit(OpCodes.Stloc, locRt);
            il.Emit(OpCodes.Ldsfld, screenPosField); il.Emit(OpCodes.Stloc, locSavedPos);
            il.Emit(OpCodes.Call, getScreenSize); il.Emit(OpCodes.Stloc, locSavedSize);
            il.Emit(OpCodes.Ldsfld, gvmField); il.Emit(OpCodes.Callvirt, getZoom); il.Emit(OpCodes.Stloc, locSavedZoom);
            il.Emit(OpCodes.Ldsfld, cameraField); il.Emit(OpCodes.Callvirt, getCamCenter); il.Emit(OpCodes.Stloc, locCamCenter);

            il.Emit(OpCodes.Ldsfld, mainInstField); il.Emit(OpCodes.Callvirt, getGd); il.Emit(OpCodes.Stloc, locGd);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Callvirt, getRenderTargets); il.Emit(OpCodes.Stloc, locSavedRts);

            il.Emit(OpCodes.Ldsfld, offRangeField); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Stloc, locOff);
            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getRtWidth);
            il.Emit(OpCodes.Ldsfld, offRangeField); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locNewW);

            il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, getRtHeight);
            il.Emit(OpCodes.Ldsfld, offRangeField); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locNewH);

            il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldloc, locNewW); il.Emit(OpCodes.Stsfld, screenWField);
            il.Emit(OpCodes.Ldloc, locNewH); il.Emit(OpCodes.Stsfld, screenHField);

            Label useExistingAnchor = il.DefineLabel();
            Label afterAnchor = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Brfalse_S, useExistingAnchor);

            il.Emit(OpCodes.Ldloca, locCamCenter); il.Emit(OpCodes.Ldfld, vecX);
            il.Emit(OpCodes.Ldloc, locNewW); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Sub); il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Call, mathRound); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Stloc, locAx);

            il.Emit(OpCodes.Ldloca, locCamCenter); il.Emit(OpCodes.Ldfld, vecY);
            il.Emit(OpCodes.Ldloc, locNewH); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Sub); il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Call, mathRound); il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Stloc, locAy);

            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldloc, locAx); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldloc, locAy); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldloc, locAx); il.Emit(OpCodes.Ldloc, locOff); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldloc, locAy); il.Emit(OpCodes.Ldloc, locOff); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Br_S, afterAnchor);

            il.MarkLabel(useExistingAnchor);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldind_R4); il.Emit(OpCodes.Stloc, locAx);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldind_R4); il.Emit(OpCodes.Stloc, locAy);

            il.MarkLabel(afterAnchor);
            il.Emit(OpCodes.Ldloc, locAx); il.Emit(OpCodes.Ldloc, locAy); il.Emit(OpCodes.Newobj, vec2Ctor); il.Emit(OpCodes.Stsfld, screenPosField);
            il.Emit(OpCodes.Ldsfld, gvmField); il.Emit(OpCodes.Call, vec2One); il.Emit(OpCodes.Callvirt, setZoom);

            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldloc, locRt); il.Emit(OpCodes.Callvirt, setRenderTarget);

            Label skipClear = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Brfalse_S, skipClear);
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Call, colorTransparent); il.Emit(OpCodes.Callvirt, clearGd);
            il.MarkLabel(skipClear);

            il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Callvirt, actionInvoke);

            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldloc, locGd); il.Emit(OpCodes.Ldloc, locSavedRts); il.Emit(OpCodes.Callvirt, setRenderTargets);
            il.Emit(OpCodes.Ldloc, locSavedPos); il.Emit(OpCodes.Stsfld, screenPosField);
            il.Emit(OpCodes.Ldloca, locSavedSize); il.Emit(OpCodes.Ldfld, pointX); il.Emit(OpCodes.Stsfld, screenWField);
            il.Emit(OpCodes.Ldloca, locSavedSize); il.Emit(OpCodes.Ldfld, pointY); il.Emit(OpCodes.Stsfld, screenHField);
            il.Emit(OpCodes.Ldsfld, gvmField); il.Emit(OpCodes.Ldloc, locSavedZoom); il.Emit(OpCodes.Callvirt, setZoom);
            il.EndExceptionBlock();
            il.Emit(OpCodes.Ret);

            return (ExecuteSlicedTargetDelegate)dm.CreateDelegate(typeof(ExecuteSlicedTargetDelegate));
        }
    }
}
