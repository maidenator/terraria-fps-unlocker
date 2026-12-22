using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;
using Label = System.Reflection.Emit.Label;

#nullable disable

namespace TerrariaFpsStub
{
    internal static class NineSliceBatchHooks
    {
        private static bool _attempted, _installed, _allowed, _patched, _warnedVersion;
        private static DynamicMethod _bulk;
        private static DynamicMethod _inputGuard;
        private static FieldInfo _tileBatch;
        [ThreadStatic] private static bool _scope;
        [ThreadStatic] private static uint[] _colors;
        private static long _fastTiles, _boundaryTiles;

        public static bool Active => _allowed;
        internal struct DrawState { public bool PreviousScope; }

        public static void Refresh(Harmony harmony, Assembly game, RuntimeSettings settings,
            bool supportedVersion, int lightingMode, bool menu)
        {
            bool requested = settings.EnableNineSliceBatch && supportedVersion && lightingMode == 3 && !menu;
            if (settings.EnableNineSliceBatch && !supportedVersion && !_warnedVersion)
            {
                _warnedVersion = true;
                settings.HookStatus = "Active (degraded: nine-slice batch requires tested version)";
                StubLogger.Warn("Nine-slice batch skipped: unverified Terraria version.");
            }
            if (requested && !_attempted)
            {
                _attempted = true;
                try
                {
                    Type drawing = game.GetType("Terraria.GameContent.Drawing.TileDrawing", true);
                    Type batch = game.GetType("Terraria.Graphics.TileBatch", true);
                    Type info = game.GetType("Terraria.DataStructures.TileDrawInfo", true);
                    Type main = game.GetType("Terraria.Main", true);
                    const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    var method = drawing.GetMethod("DrawSingleTile_SlicedBlock", all);
                    MethodInfo finalLight = null;
                    foreach (var candidate in drawing.GetMethods(all))
                        if (candidate.Name == "GetFinalLight" && candidate.GetParameters().Length == 4 &&
                            candidate.GetParameters()[2].ParameterType == info.GetField("colorSlices").FieldType.GetElementType().MakeByRefType())
                            finalLight = candidate;
                    // These guards cover the reviewed queue allocator and color path.
                    // They are compatibility checks, not a security boundary.
                    // Reviewed against installed Terraria 1.4.6.2 (game SHA-256
                    // b4d3295c50e2a42d80bb834722e594ccbc6eb7aba4659f6c2fba7635e5e6bed1).
                    // Keep exact IL guards: version text alone does not identify this variant.
                    ValidateBody(method, "78f38e44913a3ca34b263d9e26806f70def22663b32bb17656daba502b1d896d");
                    ValidateBody(finalLight, "c7bc11cc8b61c59befc9ef7465e29193da2e185d905cf8199d6f37fd4df67c11");
                    Type texture = info.GetField("drawTexture").FieldType;
                    ValidateBody(batch.GetMethod("GetNextSpriteIndex", all, null, new[] { texture }, null), "9f6072f25884011ce7e77f34ebdac32e212f71f9d004c41a9489defb715596a1");
                    Type layer = batch.GetNestedType("LayerBatch", BindingFlags.Public | BindingFlags.NonPublic);
                    ValidateBody(batch.GetMethod("GetNextSpriteIndex", all, null, new[] { layer.MakeByRefType() }, null), "3b850d4b6e4f0d43d07783aef45730b1c14b4c33152801d947adb934a7cc6de9");
                    ValidateBody(batch.GetMethod("GetNewSpriteBufferSlice", all), "e9f3d445cb286fa6ae03ba1d6a90da56a1181a7b379f5d553ed26213decc4928");
                    ValidateBody(batch.GetMethod("SwitchBatch", all), "ba735c5dd9d7856b4949eab5394576779e67fac821355243b07c6550f4744f8b");
                    _tileBatch = main.GetField("tileBatch", all);
                    if (_tileBatch == null || _tileBatch.FieldType != batch) throw new MissingFieldException("Main.tileBatch");
                    var emitter = new NineSliceEmitter(batch, info, finalLight);
                    _inputGuard = emitter.BuildInputGuard();
                    _bulk = emitter.Build(
                        typeof(NineSliceBatchHooks).GetMethod(nameof(Record), BindingFlags.Static | BindingFlags.NonPublic));
                    Rewrite(PatchProcessor.GetOriginalInstructions(method), method); // Validate before patching.
                    var drawTiles = main.GetMethod("DrawTiles", all, null, new[] { typeof(bool), typeof(bool), typeof(int) }, null);
                    if (drawTiles == null) throw new MissingMethodException("Main.DrawTiles");
                    harmony.Patch(drawTiles,
                        prefix: new HarmonyMethod(typeof(NineSliceBatchHooks), nameof(BeginDraw)),
                        finalizer: new HarmonyMethod(typeof(NineSliceBatchHooks), nameof(EndDraw)));
                    harmony.Patch(method, transpiler: new HarmonyMethod(typeof(NineSliceBatchHooks), nameof(Transpile)));
                    _installed = _patched;
                    if (!_installed) throw new InvalidOperationException("Nine-slice branch did not bind.");
                    StubLogger.Info("Nine-slice batch installed (Color solid targets; original 9 rectangles and per-slice lighting retained).");
                }
                catch (Exception ex)
                {
                    settings.HookStatus = "Active (degraded: nine-slice batch unavailable)";
                    StubLogger.Warn("Nine-slice batch unavailable; vanilla branch retained: " + ex.Message);
                }
            }
            bool allowed = requested && _installed;
            if (allowed != _allowed)
            {
                _allowed = allowed;
                StubLogger.Info("Nine-slice batch " + (allowed ? "enabled." : "disabled."));
            }
        }

        private static void ValidateBody(MethodInfo method, string expected)
        {
            if (method == null) throw new MissingMethodException("Nine-slice dependency missing.");
            using (var hash = SHA256.Create())
            {
                string actual = BitConverter.ToString(hash.ComputeHash(method.GetMethodBody().GetILAsByteArray())).Replace("-", "").ToLowerInvariant();
                if (actual != expected) throw new InvalidOperationException(method.Name + " differs from the reviewed implementation.");
            }
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod, ILGenerator generator)
        {
            var code = Rewrite(instructions, __originalMethod, generator);
            _patched = true;
            return code;
        }

        private static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator = null)
        {
            var code = new List<CodeInstruction>();
            foreach (var instruction in instructions) code.Add(new CodeInstruction(instruction));
            var locals = original.GetMethodBody().LocalVariables;
            if (locals.Count < 9 || locals[5].LocalType != _bulk.GetParameters()[3].ParameterType ||
                locals[6].LocalType != _bulk.GetParameters()[4].ParameterType || locals[7].LocalType != locals[6].LocalType ||
                locals[8].LocalType != typeof(int)) throw new InvalidOperationException("Unexpected sliced-tile locals.");
            int at = -1;
            for (int i = 0; i < code.Count - 2; i++)
                if (code[i].opcode == OpCodes.Ldc_I4_0 && code[i + 1].opcode == OpCodes.Stloc_S &&
                    code[i + 1].operand is LocalBuilder local && local.LocalIndex == 8)
                { at = i; break; }
            // Harmony's original instruction reader uses LocalVariableInfo in some runtimes.
            if (at < 0)
                for (int i = 0; i < code.Count - 2; i++)
                    if (code[i].opcode == OpCodes.Ldc_I4_0 && code[i + 1].opcode == OpCodes.Stloc_S &&
                        code[i + 1].operand is LocalVariableInfo info && info.LocalIndex == 8)
                    { at = i; break; }
            int switches = 0;
            foreach (var instruction in code)
                if (instruction.opcode == OpCodes.Switch && instruction.operand is Label[] labels && labels.Length == 9) switches++;
            if (at < 0 || switches != 1) throw new InvalidOperationException("Nine-slice loop layout changed.");
            return generator == null ? code : Inject(code, at, generator);
        }

        private static List<CodeInstruction> Inject(List<CodeInstruction> code, int at, ILGenerator generator)
        {
            Label original = generator.DefineLabel();
            var guard = new CodeInstruction(OpCodes.Call, typeof(NineSliceBatchHooks).GetMethod(nameof(ShouldUseBulk), BindingFlags.Static | BindingFlags.NonPublic));
            guard.labels.AddRange(code[at].labels); code[at].labels.Clear(); code[at].labels.Add(original);
            var injected = new List<CodeInstruction>
            {
                guard, new CodeInstruction(OpCodes.Brfalse, original),
                new CodeInstruction(OpCodes.Ldsfld, _tileBatch), CodeInstruction.LoadArgument(4), CodeInstruction.LoadLocal(5),
                new CodeInstruction(OpCodes.Call, _inputGuard), new CodeInstruction(OpCodes.Brfalse, original),
                new CodeInstruction(OpCodes.Ldsfld, _tileBatch), new CodeInstruction(OpCodes.Ldarg_1), CodeInstruction.LoadArgument(4),
                CodeInstruction.LoadLocal(5), CodeInstruction.LoadLocal(6), CodeInstruction.LoadLocal(7),
                new CodeInstruction(OpCodes.Call, typeof(NineSliceBatchHooks).GetMethod(nameof(GetColors), BindingFlags.Static | BindingFlags.NonPublic)),
                new CodeInstruction(OpCodes.Call, _bulk), new CodeInstruction(OpCodes.Ret)
            };
            code.InsertRange(at, injected);
            return code;
        }

        private static bool ShouldUseBulk() => _allowed && _scope && _colors != null;
        private static uint[] GetColors() => _colors;
        private static void BeginDraw(bool __0, bool __1, out DrawState __state)
        {
            __state = new DrawState { PreviousScope = _scope };
            _scope = _allowed && __0 && __1;
            if (_scope && _colors == null) _colors = new uint[9];
        }
        private static Exception EndDraw(Exception __exception, DrawState __state)
        { _scope = __state.PreviousScope; return __exception; }
        private static void Record(bool fast) { if (fast) _fastTiles++; else _boundaryTiles++; }
        public static void LogStatistics()
        {
            if (_attempted) StubLogger.Info($"NineSliceBatch: active={_allowed} fastTiles={_fastTiles} boundaryTiles={_boundaryTiles} (cumulative)");
        }
    }
}
