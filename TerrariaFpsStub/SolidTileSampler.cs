using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    // Sparse diagnostic measurements, not a renderer optimization. Only the
    // selected tile's call sites are timed; no global lighting methods are hooked.
    internal static class SolidTileSampler
    {
        public const int SamplePeriod = 64;
        private static FrameProfiler _profiler;
        private static bool _installed;
        [ThreadStatic] private static int _solidDepth;
        [ThreadStatic] private static bool _selected;
        [ThreadStatic] private static uint _random;

        internal static void Attach(FrameProfiler profiler) => _profiler = profiler;
        public static void EnterSolid() { _solidDepth++; _selected = false; }
        public static void LeaveSolid() { if (_solidDepth > 0) _solidDepth--; _selected = false; }

        internal static void BeginTile()
        {
            _selected = false;
            if (_solidDepth == 0 || _profiler == null || !_profiler.Enabled || !_profiler.IsColorCapture) return;
            uint state = _random == 0 ? 0x6d2b79f5u : _random;
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            _random = state;
            _selected = (state & (SamplePeriod - 1)) == 0;
            _profiler.RecordSolidTileVisit(_selected);
            if (_selected)
            {
                BeginSample(ProfilePass.SolidProbe);
                EmptyProbe();
                EndSample(ProfilePass.SolidProbe);
            }
        }

        private static bool ShouldSample() => _selected && _solidDepth > 0 && _profiler != null && _profiler.Enabled;
        private static void BeginSample(ProfilePass pass) => _profiler.Begin(pass);
        private static void EndSample(ProfilePass pass) => _profiler.End(pass);
        private static void RecordSlice(bool nine) => _profiler.RecordSolidSlice(nine);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void EmptyProbe() { }

        public static bool Install(Harmony harmony, Assembly game, FrameProfiler profiler)
        {
            Attach(profiler);
            try
            {
                Type drawing = game.GetType("Terraria.GameContent.Drawing.TileDrawing", true);
                string[] names = { "GetTileDrawData", "DrawSingleTile_SlicedBlock", "DrawBasicTile", "DrawSingleTile", "Draw" };
                var methods = new List<MethodInfo>();
                foreach (string name in names)
                {
                    MethodInfo found = null;
                    foreach (var method in drawing.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                        if (method.Name == name)
                        {
                            if (found != null) throw new AmbiguousMatchException(name);
                            found = method;
                        }
                    if (found == null) throw new MissingMethodException(drawing.FullName, name);
                    // Check every method and generate its typed wrappers before patching.
                    Rewrite(PatchProcessor.GetOriginalInstructions(found), found);
                    methods.Add(found);
                }
                foreach (var method in methods)
                    // Run after scratch substitution, including when that option is
                    // first installed later. Otherwise wrapping newobj hides it.
                    harmony.Patch(method, transpiler: new HarmonyMethod(typeof(SolidTileSampler), nameof(Transpile)) { priority = Priority.Last });
                _installed = true;
                StubLogger.Info("Solid tile sampling installed (Color target rebuilds; approximately 1/64 tiles; whole-call/scratch/layer/special timings; inclusive timings include probe overhead).");
                return true;
            }
            catch (Exception ex)
            {
                _installed = false;
                StubLogger.Warn("Solid tile sampling unavailable; original calls retained: " + ex.Message);
                return false;
            }
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            => Rewrite(instructions, __originalMethod);

        private static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var result = new List<CodeInstruction>();
            int matches = 0, entries = 0, scratchSites = 0;
            foreach (var instruction in instructions)
            {
                var copy = new CodeInstruction(instruction);
                if (original.Name == "DrawSingleTile" && copy.opcode == OpCodes.Newobj &&
                    copy.operand is ConstructorInfo ctor && ctor.DeclaringType.FullName == "Terraria.DataStructures.TileDrawInfo")
                {
                    copy.operand = BuildInvocation(ctor, OpCodes.Newobj, ProfilePass.SolidScratch);
                    copy.opcode = OpCodes.Call;
                    matches++; scratchSites++;
                }
                else if ((copy.opcode == OpCodes.Call || copy.opcode == OpCodes.Callvirt) && copy.operand is MethodInfo called)
                {
                    ProfilePass pass = Classify(called);
                    if (original.Name == "DrawSingleTile")
                    {
#if EXPERIMENTAL
                        if (called.DeclaringType == typeof(TileDrawScratchHooks) && called.Name == "Rent") pass = ProfilePass.SolidScratch;
#endif
                        if (called.DeclaringType?.FullName == "Terraria.Graphics.TileBatch")
                        {
                            if (called.Name == "SetLayer") pass = ProfilePass.SolidLayer;
                            if (called.Name == "Draw") pass = ProfilePass.SolidExtraQueue;
                        }
                    }
                    if (pass != ProfilePass.Count)
                    {
                        if (pass == ProfilePass.SolidSingleTile) entries++;
                        if (pass == ProfilePass.SolidScratch) scratchSites++;
                        copy.operand = BuildWrapper(called, copy.opcode, pass);
                        copy.opcode = OpCodes.Call;
                        matches++;
                    }
                }
                result.Add(copy);
            }
            if (matches == 0) throw new InvalidOperationException(original.Name + " has no recognized tile calls.");
            if (original.Name == "Draw" && entries != 1)
                throw new InvalidOperationException("Expected one DrawSingleTile call in the tile loop.");
            if (original.Name == "DrawSingleTile" && scratchSites != 1)
                throw new InvalidOperationException("Expected one tile scratch allocation or rental.");
            return result;
        }

        private static void BeginInstalledTile()
        {
            if (!_installed) { _selected = false; return; }
            BeginTile();
        }
        private static void EndTile() => _selected = false;

        private static ProfilePass Classify(MethodInfo method)
        {
            if (method.DeclaringType?.FullName == "Terraria.Lighting")
            {
                var parameters = method.GetParameters();
                if (method.Name == "GetColor" && parameters.Length == 2 &&
                    parameters[0].ParameterType == typeof(int) && parameters[1].ParameterType == typeof(int))
                    return ProfilePass.SolidBaseLight;
                if ((method.Name == "GetColor9Slice" || method.Name == "GetColor4Slice") && parameters.Length == 3)
                    return ProfilePass.SolidNeighborLight;
            }
            if (method.DeclaringType?.FullName == "Terraria.GameContent.Drawing.TileDrawing")
            {
                switch (method.Name)
                {
                    case "DrawSingleTile": return ProfilePass.SolidSingleTile;
                    case "GetTileDrawData": return ProfilePass.SolidDrawData;
                    case "GetTileDrawTexture": return ProfilePass.SolidTexture;
                    case "DrawSingleTile_SlicedBlock": return ProfilePass.SolidSlicedGeometry;
                    case "DrawBasicTile": return ProfilePass.SolidBasicGeometry;
                    case "CacheSpecialDraws_Part1":
                    case "CacheSpecialDraws_Part2": return ProfilePass.SolidSpecialCache;
                    case "DrawTiles_EmitParticles":
                    case "DrawTiles_GetLightOverride":
                    case "GetTileOutlineInfo":
                    case "IsTileDangerous": return ProfilePass.SolidEffects;
                    case "DrawTile_MinecartTrack":
                    case "DrawXmasTree": return ProfilePass.SolidSpecialDraw;
                }
            }
            if (method.DeclaringType?.FullName == "Terraria.GameContent.Drawing.DrawBlackHelper" && method.Name == "DrawBlack")
                return ProfilePass.SolidSpecialDraw;
            return ProfilePass.Count;
        }

        // Preserve the original static/instance signature, value returns and ref/out
        // arguments. The fast path calls the original once without timestamps.
        internal static DynamicMethod BuildWrapper(MethodInfo original, OpCode callCode, ProfilePass pass)
            => BuildInvocation(original, callCode, pass);

        private static DynamicMethod BuildInvocation(MethodBase original, OpCode callCode, ProfilePass pass)
        {
            bool construction = original is ConstructorInfo;
            Type returnType = construction ? original.DeclaringType : ((MethodInfo)original).ReturnType;
            if (original.ContainsGenericParameters || returnType.IsByRef ||
                (construction ? callCode != OpCodes.Newobj : callCode != OpCodes.Call && callCode != OpCodes.Callvirt) ||
                (original.DeclaringType.IsValueType && (construction || callCode == OpCodes.Callvirt)))
                throw new ArgumentException("Unsupported tile sampling signature.");
            var parameters = original.GetParameters();
            int offset = original.IsStatic || construction ? 0 : 1;
            var args = new Type[parameters.Length + offset];
            if (offset != 0) args[0] = original.DeclaringType.IsValueType ? original.DeclaringType.MakeByRefType() : original.DeclaringType;
            for (int i = 0; i < parameters.Length; i++) args[i + offset] = parameters[i].ParameterType;
            var wrapper = new DynamicMethod("Sample_" + original.Name, returnType, args, original.Module, true);
            var il = wrapper.GetILGenerator();
            var fast = il.DefineLabel();
            var scope = BindingFlags.Static | BindingFlags.NonPublic;
            bool tileEntry = pass == ProfilePass.SolidSingleTile;
            // Select before entering DrawSingleTile, so allocation/reset is inside
            // its whole-call sample. Finally closes it even on an early return or
            // exception. Unselected tiles take the original call without timers.
            if (tileEntry) il.Emit(OpCodes.Call, typeof(SolidTileSampler).GetMethod(nameof(BeginInstalledTile), scope));
            il.Emit(OpCodes.Call, typeof(SolidTileSampler).GetMethod(nameof(ShouldSample), scope));
            il.Emit(OpCodes.Brfalse, fast);
            if (pass == ProfilePass.SolidNeighborLight &&
                (original.Name == "GetColor9Slice" || original.Name == "GetColor4Slice"))
            {
                il.Emit(original.Name == "GetColor9Slice" ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, typeof(SolidTileSampler).GetMethod(nameof(RecordSlice), scope));
            }
            il.Emit(OpCodes.Ldc_I4, (int)pass);
            il.Emit(OpCodes.Call, typeof(SolidTileSampler).GetMethod(nameof(BeginSample), scope));
            LocalBuilder returned = returnType == typeof(void) ? null : il.DeclareLocal(returnType);
            il.BeginExceptionBlock();
            EmitCall(il, original, callCode, args.Length);
            if (returned != null) il.Emit(OpCodes.Stloc, returned);
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldc_I4, (int)pass);
            il.Emit(OpCodes.Call, typeof(SolidTileSampler).GetMethod(nameof(EndSample), scope));
            if (tileEntry) il.Emit(OpCodes.Call, typeof(SolidTileSampler).GetMethod(nameof(EndTile), scope));
            il.EndExceptionBlock();
            if (returned != null) il.Emit(OpCodes.Ldloc, returned);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(fast);
            EmitCall(il, original, callCode, args.Length);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        private static void EmitCall(ILGenerator il, MethodBase method, OpCode callCode, int count)
        {
            for (int i = 0; i < count; i++) il.Emit(OpCodes.Ldarg, (short)i);
            if (method is ConstructorInfo ctor) il.Emit(callCode, ctor);
            else il.Emit(callCode, (MethodInfo)method);
        }
    }
}
