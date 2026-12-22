using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    internal static class TileDrawScratchHooks
    {
        private static Func<object> _create;
        private static Action<object> _reset;
        private static Type _infoType;
        private static bool _attempted, _installed, _allowed, _patchedConstructor;
        private static RuntimeSettings _settings;
        private static bool _warnedVersion;
        [ThreadStatic] private static TileDrawScratchPool _pool;
        [ThreadStatic] private static bool _scopeEnabled;
        private struct DrawState
        {
            public bool PreviousScope;
            public TileDrawScratchPool Pool;
        }

        public static bool Active => _allowed;

        public static void Refresh(Harmony harmony, Assembly game, RuntimeSettings settings,
            bool supportedVersion, int lightingMode, bool menu)
        {
            _settings = settings;
            if (settings.EnableTileScratch && !supportedVersion && !_warnedVersion)
            {
                _warnedVersion = true;
                settings.HookStatus = "Active (degraded: tile scratch requires tested Terraria version)";
                StubLogger.Warn("Tile scratch reuse skipped: Terraria version has not been verified.");
            }
            bool requested = settings.EnableTileScratch && supportedVersion && lightingMode == 3 && !menu;
            if (requested && !_attempted)
            {
                _attempted = true;
                try
                {
                    _infoType = game.GetType("Terraria.DataStructures.TileDrawInfo", true);
                    var constructor = _infoType.GetConstructor(Type.EmptyTypes);
                    var arrayField = _infoType.GetField("colorSlices");
                    var code = new List<CodeInstruction>(PatchProcessor.GetOriginalInstructions(constructor));
                    // Do not assume a constructor with extra initialization has zero defaults.
                    if (code.Count != 7 || code[0].opcode != OpCodes.Ldarg_0 ||
                        code[1].opcode != OpCodes.Ldc_I4_S || Convert.ToInt32(code[1].operand) != 9 ||
                        code[2].opcode != OpCodes.Newarr || code[2].operand as Type != arrayField?.FieldType.GetElementType() ||
                        code[3].opcode != OpCodes.Stfld || !Equals(code[3].operand, arrayField) ||
                        code[4].opcode != OpCodes.Ldarg_0 || code[5].opcode != OpCodes.Call ||
                        !Equals(code[5].operand, typeof(object).GetConstructor(Type.EmptyTypes)) || code[6].opcode != OpCodes.Ret)
                        throw new InvalidOperationException("TileDrawInfo constructor layout changed.");
                    TileDrawScratchPool.BuildAccessors(_infoType, arrayField, out _create, out _reset);
                    Type main = game.GetType("Terraria.Main", true);
                    Type drawing = game.GetType("Terraria.GameContent.Drawing.TileDrawing", true);
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var drawTiles = main.GetMethod("DrawTiles", flags, null, new[] { typeof(bool), typeof(bool), typeof(int) }, null);
                    MethodInfo single = null;
                    foreach (var method in drawing.GetMethods(flags))
                        if (method.Name == "DrawSingleTile" && method.GetParameters().Length == 4) single = method;
                    if (drawTiles == null || single == null) throw new MissingMethodException("Tile drawing entry points missing.");
                    // The outer finalizer runs after Main.DrawTiles' finally flushes its batches.
                    harmony.Patch(drawTiles, prefix: new HarmonyMethod(typeof(TileDrawScratchHooks), nameof(BeginDraw)),
                        finalizer: new HarmonyMethod(typeof(TileDrawScratchHooks), nameof(EndDraw)));
                    harmony.Patch(single, transpiler: new HarmonyMethod(typeof(TileDrawScratchHooks), nameof(ReplaceConstructor)));
                    _installed = _patchedConstructor;
                    if (!_installed) throw new InvalidOperationException("Expected exactly one TileDrawInfo allocation.");
                    StubLogger.Info("Tile scratch reuse installed (Color render-target draws only; capacity=8192 per thread).");
                }
                catch (Exception ex)
                {
                    settings.HookStatus = "Active (degraded: tile scratch reuse unavailable)";
                    StubLogger.Warn("Tile scratch reuse unavailable; vanilla allocations retained: " + ex.Message);
                }
            }
            bool allowed = requested && _installed;
            if (allowed != _allowed)
            {
                _allowed = allowed;
                StubLogger.Info("Tile scratch reuse " + (allowed ? "enabled." : "disabled."));
            }
            if (!allowed) _pool?.Clear();
        }

        private static IEnumerable<CodeInstruction> ReplaceConstructor(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int found = -1, count = 0;
            for (int i = 0; i < code.Count; i++)
                if (code[i].opcode == OpCodes.Newobj && code[i].operand is ConstructorInfo ctor && ctor.DeclaringType == _infoType)
                { found = i; count++; }
            if (count != 1) return code;
            // Preserve labels and exception boundaries on the existing instruction.
            code[found].opcode = OpCodes.Call;
            code[found].operand = typeof(TileDrawScratchHooks).GetMethod(nameof(Rent), BindingFlags.Static | BindingFlags.NonPublic);
            code.Insert(found + 1, new CodeInstruction(OpCodes.Castclass, _infoType));
            _patchedConstructor = true;
            return code;
        }

        private static object Rent() => _scopeEnabled && _pool != null ? _pool.Rent() : _create();

        private static void BeginDraw(bool __1, out DrawState __state)
        {
            __state = new DrawState { PreviousScope = _scopeEnabled };
            _scopeEnabled = _allowed && __1;
            if (!_scopeEnabled) return;
            if (_pool == null) _pool = new TileDrawScratchPool(_create, _reset);
            __state.Pool = _pool;
            _pool.Begin();
        }

        private static Exception EndDraw(Exception __exception, DrawState __state)
        {
            __state.Pool?.End();
            _scopeEnabled = __state.PreviousScope;
            if (__state.Pool != null && __state.Pool.ResetFailed && _installed)
            {
                _allowed = _installed = false;
                _settings.HookStatus = "Active (degraded: tile scratch reset failed)";
                StubLogger.Warn("Tile scratch reset failed; reverting to vanilla allocations.");
            }
            return __exception;
        }

        public static void LogStatistics()
        {
            if (_pool == null) return;
            StubLogger.Info($"TileScratch: active={_allowed} created={_pool.Created} reused={_pool.Reused} fallback={_pool.Fallback} (cumulative)");
        }
    }
}
