using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Label = System.Reflection.Emit.Label;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Computes the highest active player index + 1 (PlayerLoopLimit) once per tick and replaces
    /// verified `for (int i = 0; i < 255; i++)` active-player scan bounds in hot NPC/Projectile
    /// methods (CheckActive, TargetClosest, FindClosestPlayer, GetActivePlayerCount, TownEntities,
    /// Fighters, Worms, HallowBoss, Damage_PVP) with a single static field load of PlayerLoopLimit.
    ///
    /// In singleplayer, PlayerLoopLimit == 1 (cutting 255-slot player scans by 255x).
    /// In multiplayer, PlayerLoopLimit == maxActivePlayerIndex + 1 (100% identical to vanilla).
    /// </summary>
    internal static class ActivePlayerCompactionHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // Read directly via ldsfld by transpiled NPC/Projectile loops (zero call overhead).
        public static int PlayerLoopLimit = 255;

        private static bool _installed;
        public static bool Installed => _installed;

        private static Func<int> _scanMaxActivePlayerPlusOne;
        private static FieldInfo _playerArrField;
        private static FieldInfo _limitField;
        private static int _patchedLoops;

        public static int PatchedLoops => _patchedLoops;

        public static void Reset()
        {
            PlayerLoopLimit = 255;
        }

        internal static void BindForTest(FieldInfo playerArrField)
        {
            _playerArrField = playerArrField;
            _limitField = typeof(ActivePlayerCompactionHooks).GetField(nameof(PlayerLoopLimit), StaticAny);
            _patchedLoops = 0;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (_installed || harmony == null || terrariaAsm == null) return;

            try
            {
                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                Type npcType = terrariaAsm.GetType("Terraria.NPC", false);
                Type projType = terrariaAsm.GetType("Terraria.Projectile", false);
                Type playerType = terrariaAsm.GetType("Terraria.Player", false);
                if (mainType == null || npcType == null || projType == null || playerType == null)
                {
                    StubLogger.Warn("ActivePlayer: Main/NPC/Projectile/Player not found; skipped.");
                    return;
                }

                FieldInfo playerArrField = mainType.GetField("player", StaticAny);
                MethodInfo updateNpcs = mainType.GetMethod("UpdateWorld_NPCs", InstAny, null, Type.EmptyTypes, null);
                MethodInfo updateProjs = mainType.GetMethod("UpdateWorld_Projectiles", InstAny, null, Type.EmptyTypes, null);
                if (playerArrField == null || updateNpcs == null)
                {
                    StubLogger.Warn("ActivePlayer: Main.player or UpdateWorld_NPCs not found; skipped.");
                    return;
                }

                _playerArrField = playerArrField;
                _scanMaxActivePlayerPlusOne = BuildScanPlayerLimit(mainType, playerType, playerArrField);
                _limitField = typeof(ActivePlayerCompactionHooks).GetField(nameof(PlayerLoopLimit), StaticAny);
                if (_scanMaxActivePlayerPlusOne == null || _limitField == null)
                {
                    StubLogger.Warn("ActivePlayer: failed to compile player limit scanner; skipped.");
                    return;
                }

                _patchedLoops = 0;
                var transpiler = new HarmonyMethod(typeof(ActivePlayerCompactionHooks), nameof(ReplacePlayerLoop255Transpiler));

                TryPatchMethod(harmony, npcType, "CheckActive", InstAny, Type.EmptyTypes, transpiler);
                TryPatchMethod(harmony, npcType, "TargetClosest", InstAny, new[] { typeof(bool) }, transpiler);
                TryPatchMethod(harmony, npcType, "FindClosestPlayer", InstAny, null, transpiler);
                TryPatchMethod(harmony, npcType, "GetActivePlayerCount", StaticAny, Type.EmptyTypes, transpiler);
                TryPatchMethod(harmony, npcType, "AI_007_TownEntities", InstAny, Type.EmptyTypes, transpiler);
                TryPatchMethod(harmony, npcType, "AI_003_Fighters", InstAny, Type.EmptyTypes, transpiler);
                TryPatchMethod(harmony, npcType, "AI_006_Worms", InstAny, Type.EmptyTypes, transpiler);
                TryPatchMethod(harmony, npcType, "AI_120_HallowBoss", InstAny, Type.EmptyTypes, transpiler);
                TryPatchMethod(harmony, projType, "Damage_PVP", InstAny, null, transpiler);

                if (_patchedLoops == 0)
                {
                    StubLogger.Warn("ActivePlayer: no `i < 255` loops matched; skipped.");
                    return;
                }

                var refresh = new HarmonyMethod(typeof(ActivePlayerCompactionHooks), nameof(RefreshPlayerLimit));
                harmony.Patch(updateNpcs, prefix: refresh);
                if (updateProjs != null)
                {
                    harmony.Patch(updateProjs, prefix: refresh);
                }

                _installed = true;
                StubLogger.Info($"ActivePlayer: patched {_patchedLoops} `i < 255` player scan loop(s).");
            }
            catch (Exception ex)
            {
                PlayerLoopLimit = 255;
                StubLogger.Warn("ActivePlayer: failed to install hooks: " + ex.Message);
            }
        }

        private static void TryPatchMethod(Harmony harmony, Type type, string name, BindingFlags flags, Type[] paramTypes, HarmonyMethod transpiler)
        {
            try
            {
                MethodInfo m = paramTypes != null
                    ? type.GetMethod(name, flags, null, paramTypes, null)
                    : type.GetMethod(name, flags);
                if (m != null)
                {
                    harmony.Patch(m, transpiler: transpiler);
                }
            }
            catch { }
        }

        private static void RefreshPlayerLimit()
        {
            try
            {
                int limit = _scanMaxActivePlayerPlusOne();
                if (limit < 1) limit = 1;
                else if (limit > 255) limit = 255;
                PlayerLoopLimit = limit;
            }
            catch
            {
                PlayerLoopLimit = 255;
            }
        }

        internal static IEnumerable<CodeInstruction> ReplacePlayerLoop255Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int localPatched = 0;
            if (_playerArrField == null || _limitField == null)
                return code;

            // Track locals that cache Main.player (`ldsfld Main.player; stloc L`).
            var playerArrLocals = new HashSet<int>();
            for (int i = 0; i < code.Count - 1; i++)
            {
                if (code[i].opcode == OpCodes.Ldsfld && Equals(code[i].operand, _playerArrField)
                    && TryGetLocalIndex(code[i + 1], isStore: true, out int arrLoc))
                {
                    playerArrLocals.Add(arrLoc);
                }
            }

            // Match strictly: `ldloc X; ldc.i4.1; add; stloc X; ldloc X; ldc.i4 255; (blt|blt.s|clt)`
            // AND verify the loop body actually indexes `Main.player[X]` before rewriting,
            // so we NEVER touch non-player loops or non-loop checks (`alpha < 255`, `target < 255`).
            for (int i = 5; i < code.Count - 1; i++)
            {
                if (code[i].opcode == OpCodes.Ldc_I4 && code[i].operand is int val && val == 255)
                {
                    OpCode nextOp = code[i + 1].opcode;
                    if (nextOp != OpCodes.Blt && nextOp != OpCodes.Blt_S && nextOp != OpCodes.Clt)
                        continue;

                    if (TryGetLocalIndex(code[i - 1], isStore: false, out int condLoc)
                        && TryGetLocalIndex(code[i - 2], isStore: true, out int storeLoc) && storeLoc == condLoc
                        && code[i - 3].opcode == OpCodes.Add
                        && code[i - 4].opcode == OpCodes.Ldc_I4_1
                        && TryGetLocalIndex(code[i - 5], isStore: false, out int incLoc) && incLoc == condLoc
                        && LoopReferencesMainPlayer(code, i, condLoc, playerArrLocals))
                    {
                        code[i].opcode = OpCodes.Ldsfld;
                        code[i].operand = _limitField;
                        localPatched++;
                    }
                }
            }

            _patchedLoops += localPatched;
            return code;
        }

        private static bool LoopReferencesMainPlayer(
            List<CodeInstruction> code,
            int const255Index,
            int loopVarLoc,
            HashSet<int> playerArrLocals)
        {
            // Find the loop body entry label from the branch instruction following `ldc.i4 255`.
            Label? bodyLabel = null;
            OpCode cmpOp = code[const255Index + 1].opcode;
            if ((cmpOp == OpCodes.Blt || cmpOp == OpCodes.Blt_S) && code[const255Index + 1].operand is Label directLabel)
            {
                bodyLabel = directLabel;
            }
            else if (cmpOp == OpCodes.Clt)
            {
                if (const255Index + 2 < code.Count
                    && (code[const255Index + 2].opcode == OpCodes.Brtrue || code[const255Index + 2].opcode == OpCodes.Brtrue_S)
                    && code[const255Index + 2].operand is Label cltLabel)
                {
                    bodyLabel = cltLabel;
                }
                else if (const255Index + 4 < code.Count
                    && TryGetLocalIndex(code[const255Index + 2], isStore: true, out int flagStore)
                    && TryGetLocalIndex(code[const255Index + 3], isStore: false, out int flagLoad) && flagLoad == flagStore
                    && (code[const255Index + 4].opcode == OpCodes.Brtrue || code[const255Index + 4].opcode == OpCodes.Brtrue_S)
                    && code[const255Index + 4].operand is Label debugLabel)
                {
                    bodyLabel = debugLabel;
                }
            }

            if (!bodyLabel.HasValue)
                return false;

            int bodyStart = -1;
            for (int k = 0; k < const255Index - 5; k++)
            {
                if (code[k].labels.Contains(bodyLabel.Value))
                {
                    bodyStart = k;
                    break;
                }
            }

            if (bodyStart < 0)
                return false;

            int bodyEnd = const255Index - 5;
            for (int j = bodyStart; j + 2 < bodyEnd; j++)
            {
                bool loadsPlayerArr =
                    (code[j].opcode == OpCodes.Ldsfld && Equals(code[j].operand, _playerArrField))
                    || (TryGetLocalIndex(code[j], isStore: false, out int arrLoc) && playerArrLocals.Contains(arrLoc));
                if (!loadsPlayerArr)
                    continue;

                if (TryGetLocalIndex(code[j + 1], isStore: false, out int idxLoc) && idxLoc == loopVarLoc
                    && code[j + 2].opcode == OpCodes.Ldelem_Ref)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetLocalIndex(CodeInstruction ci, bool isStore, out int index)
        {
            if (isStore)
            {
                if (ci.opcode == OpCodes.Stloc_0) { index = 0; return true; }
                if (ci.opcode == OpCodes.Stloc_1) { index = 1; return true; }
                if (ci.opcode == OpCodes.Stloc_2) { index = 2; return true; }
                if (ci.opcode == OpCodes.Stloc_3) { index = 3; return true; }
                if (ci.opcode == OpCodes.Stloc_S || ci.opcode == OpCodes.Stloc)
                {
                    if (ci.operand is LocalBuilder lb) { index = lb.LocalIndex; return true; }
                    if (ci.operand is byte b) { index = b; return true; }
                    if (ci.operand is int i) { index = i; return true; }
                }
            }
            else
            {
                if (ci.opcode == OpCodes.Ldloc_0) { index = 0; return true; }
                if (ci.opcode == OpCodes.Ldloc_1) { index = 1; return true; }
                if (ci.opcode == OpCodes.Ldloc_2) { index = 2; return true; }
                if (ci.opcode == OpCodes.Ldloc_3) { index = 3; return true; }
                if (ci.opcode == OpCodes.Ldloc_S || ci.opcode == OpCodes.Ldloc)
                {
                    if (ci.operand is LocalBuilder lb) { index = lb.LocalIndex; return true; }
                    if (ci.operand is byte b) { index = b; return true; }
                    if (ci.operand is int i) { index = i; return true; }
                }
            }
            index = -1;
            return false;
        }

        internal static Func<int> BuildScanPlayerLimit(Type mainType, Type playerType, FieldInfo playerArrField)
        {
            FieldInfo activeField = playerType.GetField("active", InstAny);
            if (activeField == null) return null;

            var dm = new DynamicMethod("ActivePlayer_ScanLimit", typeof(int), Type.EmptyTypes, mainType, true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locArr = il.DeclareLocal(playerArrField.FieldType);
            LocalBuilder locI = il.DeclareLocal(typeof(int));
            LocalBuilder locP = il.DeclareLocal(playerType);

            Label loopCond = il.DefineLabel();
            Label loopBody = il.DefineLabel();
            Label nextIter = il.DefineLabel();
            Label ret255 = il.DefineLabel();
            Label lenOk = il.DefineLabel();

            il.Emit(OpCodes.Ldsfld, playerArrField);
            il.Emit(OpCodes.Stloc, locArr);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Brfalse_S, ret255);

            // Scan backwards from min(arr.Length, 255) - 1 down to 0 so short arrays never throw
            // IndexOutOfRangeException and multiplayer finds the highest active slot immediately.
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locI);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4, 255);
            il.Emit(OpCodes.Ble_S, lenOk);
            il.Emit(OpCodes.Ldc_I4, 255);
            il.Emit(OpCodes.Stloc, locI);
            il.MarkLabel(lenOk);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, locI);
            il.Emit(OpCodes.Br_S, loopCond);

            il.MarkLabel(loopBody);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, locP);
            il.Emit(OpCodes.Ldloc, locP);
            il.Emit(OpCodes.Brfalse_S, nextIter);
            il.Emit(OpCodes.Ldloc, locP);
            il.Emit(OpCodes.Ldfld, activeField);
            il.Emit(OpCodes.Brfalse_S, nextIter);

            // Found highest active player at locI -> return locI + 1
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(nextIter);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, locI);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge_S, loopBody);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(ret255);
            il.Emit(OpCodes.Ldc_I4, 255);
            il.Emit(OpCodes.Ret);

            return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
        }
    }
}
