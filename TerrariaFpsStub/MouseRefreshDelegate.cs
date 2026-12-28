using System;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compiles the high-FPS cursor refresh into one allocation-free call. Only the cursor position is
    /// taken from the hardware; buttons and scroll keep the last tick's values so clicks are not lost.
    /// </summary>
    internal static class MouseRefreshDelegate
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // Order matches MouseState's (x, y, scroll, left, middle, right, x1, x2) constructor.
        private static readonly string[] CarriedProperties =
            { "ScrollWheelValue", "LeftButton", "MiddleButton", "RightButton", "XButton1", "XButton2" };

        /// <summary>Returns null when any required member is missing or has an unexpected type.</summary>
        public static Action Build(Type playerInput)
        {
            FieldInfo mouseX = playerInput?.GetField("MouseX", StaticAny);
            FieldInfo mouseY = playerInput?.GetField("MouseY", StaticAny);
            FieldInfo mouseInfo = playerInput?.GetField("MouseInfo", StaticAny);
            FieldInfo rawScale = playerInput?.GetField("RawMouseScale", StaticAny);
            MethodInfo updateMain = playerInput?.GetMethod("UpdateMainMouse", StaticAny, null, Type.EmptyTypes, null);
            MethodInfo cacheZoom = playerInput?.GetMethod("CacheMousePositionForZoom", StaticAny, null, Type.EmptyTypes, null);
            if (mouseX?.FieldType != typeof(int) || mouseY?.FieldType != typeof(int) || mouseInfo == null
                || rawScale == null || updateMain?.ReturnType != typeof(void) || cacheZoom?.ReturnType != typeof(void))
                return null;

            Type stateType = mouseInfo.FieldType;
            Type mouseType = stateType.Assembly.GetType(stateType.Namespace + ".Mouse", false);
            MethodInfo getState = mouseType?.GetMethod("GetState", StaticAny, null, Type.EmptyTypes, null);
            FieldInfo scaleX = rawScale.FieldType.GetField("X", InstAny);
            FieldInfo scaleY = rawScale.FieldType.GetField("Y", InstAny);
            MethodInfo getX = stateType.GetProperty("X")?.GetGetMethod();
            MethodInfo getY = stateType.GetProperty("Y")?.GetGetMethod();
            if (!stateType.IsValueType || getState?.ReturnType != stateType
                || scaleX?.FieldType != typeof(float) || scaleY?.FieldType != typeof(float)
                || getX?.ReturnType != typeof(int) || getY?.ReturnType != typeof(int))
                return null;

            var carried = new MethodInfo[CarriedProperties.Length];
            var ctorTypes = new Type[CarriedProperties.Length + 2];
            ctorTypes[0] = ctorTypes[1] = typeof(int);
            for (int i = 0; i < carried.Length; i++)
            {
                carried[i] = stateType.GetProperty(CarriedProperties[i])?.GetGetMethod();
                if (carried[i] == null) return null;
                ctorTypes[i + 2] = carried[i].ReturnType;
            }
            ConstructorInfo ctor = stateType.GetConstructor(ctorTypes);
            if (ctor == null) return null;

            var dm = new DynamicMethod("RefreshMouse", typeof(void), Type.EmptyTypes, playerInput, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder state = il.DeclareLocal(stateType);

            il.Emit(OpCodes.Call, getState);
            il.Emit(OpCodes.Stloc, state);

            EmitScaledStore(il, state, getX, rawScale, scaleX, mouseX);
            EmitScaledStore(il, state, getY, rawScale, scaleY, mouseY);

            il.Emit(OpCodes.Ldloca, state); il.Emit(OpCodes.Call, getX);
            il.Emit(OpCodes.Ldloca, state); il.Emit(OpCodes.Call, getY);
            foreach (MethodInfo getter in carried)
            {
                il.Emit(OpCodes.Ldsflda, mouseInfo);
                il.Emit(OpCodes.Call, getter);
            }
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Stsfld, mouseInfo);

            il.Emit(OpCodes.Call, updateMain);
            il.Emit(OpCodes.Call, cacheZoom);
            il.Emit(OpCodes.Ret);
            return (Action)dm.CreateDelegate(typeof(Action));
        }

        private static void EmitScaledStore(
            ILGenerator il, LocalBuilder state, MethodInfo getter, FieldInfo scale, FieldInfo component, FieldInfo target)
        {
            il.Emit(OpCodes.Ldloca, state);
            il.Emit(OpCodes.Call, getter);
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Ldsflda, scale);
            il.Emit(OpCodes.Ldfld, component);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stsfld, target);
        }
    }
}
