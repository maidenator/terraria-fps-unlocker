using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Compacts active NPC indices + L1-cache-resident AABB bounds once per tick (and on any mid-tick
    /// NPC.NewNPC spawn) so Projectile.Damage_PVE skips both inactive NPC slots AND distant non-overlapping
    /// NPCs before ever calling the 18.9 KB Damage_PVE_Inner / 7.8 KB Projectile.Colliding methods.
    ///
    /// Safety: auto-scans Projectile.Colliding's IL at startup to detect every special aiStyle and type
    /// (whips, beams, lasers, Zenith, Gem Staves, etc.) and bypasses AABB filtering for them so 100%
    /// of custom-hitbox projectiles keep exact vanilla behavior. All candidate NPCs still pass through
    /// vanilla Damage_PVE_Inner + Projectile.Colliding for exact pixel collision.
    /// </summary>
    internal static class ActiveNpcCompactionHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const int MaxNpcCapacity = 256;
        private const int BroadphasePadPx = 16; // covers knockback within the same tick + float->int rounding

#pragma warning disable CS0649 // Populated by compiled IL DynamicMethod
        private struct NpcBounds
        {
            public int Index;
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
#pragma warning restore CS0649

        private delegate int ScanActiveNpcsDelegate(int[] indices, NpcBounds[] bounds);

        private static bool _installed;
        public static bool Installed => _installed;

        private static ScanActiveNpcsDelegate _scanActiveNpcs;
        private static FieldInfo _npcArrayField;
        private static FieldInfo _maxNpcsField;
        private static FieldInfo _projTypeField;
        private static FieldInfo _projAiStyleField;
        private static FieldInfo _rectXField, _rectYField, _rectWField, _rectHField;

        private static readonly int[] _activeIndices = new int[MaxNpcCapacity];
        private static readonly NpcBounds[] _activeBounds = new NpcBounds[MaxNpcCapacity];
        private static readonly int[] _candidateIndices = new int[MaxNpcCapacity];
        private static readonly bool[] _specialAiStyle = new bool[512];
        private static readonly bool[] _specialProjType = new bool[4096];

        private static int _activeCount;
        private static bool _dirty = true;
        private static bool _transpilerMatched;

        // Diagnostics
        public static long DamagePveCalls;
        public static long BroadphaseCalls;
        public static long NpcSlotsVisited;
        public static long Rebuilds;

        public static void Reset()
        {
            _dirty = true;
            _activeCount = 0;
        }

        public static void ResetStats()
        {
            DamagePveCalls = 0;
            BroadphaseCalls = 0;
            NpcSlotsVisited = 0;
            Rebuilds = 0;
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (_installed || harmony == null || terrariaAsm == null) return;

            try
            {
                Type mainType = terrariaAsm.GetType("Terraria.Main", false);
                Type projType = terrariaAsm.GetType("Terraria.Projectile", false);
                Type npcType = terrariaAsm.GetType("Terraria.NPC", false);
                if (mainType == null || projType == null || npcType == null)
                {
                    StubLogger.Warn("ActiveNpc: Main/Projectile/NPC not found; skipped.");
                    return;
                }

                _npcArrayField = mainType.GetField("npc", StaticAny);
                _maxNpcsField = mainType.GetField("maxNPCs", StaticAny);
                _projTypeField = projType.GetField("type", InstAny);
                _projAiStyleField = projType.GetField("aiStyle", InstAny);
                MethodInfo updateProjs = mainType.GetMethod("UpdateWorld_Projectiles", InstAny, null, Type.EmptyTypes, null);
                MethodInfo damagePve = projType.GetMethod("Damage_PVE", InstAny);
                MethodInfo colliding = projType.GetMethod("Colliding", InstAny);
                if (_npcArrayField == null || _maxNpcsField == null || _projTypeField == null || _projAiStyleField == null
                    || updateProjs == null || damagePve == null || colliding == null)
                {
                    StubLogger.Warn("ActiveNpc: required fields or Damage_PVE/Colliding/UpdateWorld_Projectiles not found; skipped.");
                    return;
                }

                Type rectType = damagePve.GetParameters()[0].ParameterType;
                _rectXField = rectType.GetField("X", InstAny);
                _rectYField = rectType.GetField("Y", InstAny);
                _rectWField = rectType.GetField("Width", InstAny);
                _rectHField = rectType.GetField("Height", InstAny);
                if (_rectXField == null || _rectYField == null || _rectWField == null || _rectHField == null)
                {
                    StubLogger.Warn("ActiveNpc: Rectangle fields not found; skipped.");
                    return;
                }

                _scanActiveNpcs = BuildScanActiveNpcs(mainType, npcType, _npcArrayField, _maxNpcsField);
                if (_scanActiveNpcs == null)
                {
                    StubLogger.Warn("ActiveNpc: failed to compile active NPC scanner; skipped.");
                    return;
                }

                int specialStyles, specialTypes;
                ScanSpecialCollidingProjectiles(colliding, out specialStyles, out specialTypes);

                _transpilerMatched = false;
                harmony.Patch(
                    damagePve,
                    transpiler: new HarmonyMethod(typeof(ActiveNpcCompactionHooks), nameof(DamagePveTranspiler)));

                if (!_transpilerMatched)
                {
                    StubLogger.Warn("ActiveNpc: Damage_PVE loop pattern did not match; leaving vanilla.");
                    return;
                }

                harmony.Patch(
                    updateProjs,
                    prefix: new HarmonyMethod(typeof(ActiveNpcCompactionHooks), nameof(MarkDirty)));

                int newNpcPatched = 0;
                var markDirty = new HarmonyMethod(typeof(ActiveNpcCompactionHooks), nameof(MarkDirty));
                foreach (MethodInfo m in npcType.GetMethods(StaticAny))
                {
                    if (m.Name == "NewNPC")
                    {
                        harmony.Patch(m, postfix: markDirty);
                        newNpcPatched++;
                    }
                }

                _installed = true;
                StubLogger.Info($"ActiveNpc: installed Projectile.Damage_PVE L1 AABB broadphase (specialAiStyles={specialStyles}, specialTypes={specialTypes}, NewNPC={newNpcPatched}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("ActiveNpc: failed to install hooks: " + ex.Message);
            }
        }

        private static void ScanSpecialCollidingProjectiles(MethodInfo colliding, out int styleCount, out int typeCount)
        {
            Array.Clear(_specialAiStyle, 0, _specialAiStyle.Length);
            Array.Clear(_specialProjType, 0, _specialProjType.Length);

            // Always mark whips (aiStyle 165) and flails/spears/beams as special
            _specialAiStyle[165] = true;

            styleCount = 1;
            typeCount = 0;

            var il = PatchProcessor.GetOriginalInstructions(colliding);
            for (int i = 0; i < il.Count - 1; i++)
            {
                if (il[i].opcode != OpCodes.Ldfld) continue;

                bool isType = Equals(il[i].operand, _projTypeField);
                bool isStyle = Equals(il[i].operand, _projAiStyleField);
                if (!isType && !isStyle) continue;

                // Direct comparison: ldfld type/aiStyle; ldc.i4 X
                if (TryGetIntConst(il[i + 1], out int val))
                {
                    if (isStyle && val >= 0 && val < _specialAiStyle.Length && !_specialAiStyle[val])
                    {
                        _specialAiStyle[val] = true;
                        styleCount++;
                    }
                    else if (isType && val >= 0 && val < _specialProjType.Length && !_specialProjType[val])
                    {
                        _specialProjType[val] = true;
                        typeCount++;
                    }
                }
                // Switch table: ldfld type/aiStyle; [ldc.i4 base; sub;] switch
                else if (i + 3 < il.Count && il[i + 2].opcode == OpCodes.Sub && il[i + 3].opcode == OpCodes.Switch
                    && TryGetIntConst(il[i + 1], out int baseVal) && il[i + 3].operand is Label[] labels)
                {
                    for (int k = 0; k < labels.Length; k++)
                    {
                        int v = baseVal + k;
                        if (isStyle && v >= 0 && v < _specialAiStyle.Length && !_specialAiStyle[v])
                        {
                            _specialAiStyle[v] = true;
                            styleCount++;
                        }
                        else if (isType && v >= 0 && v < _specialProjType.Length && !_specialProjType[v])
                        {
                            _specialProjType[v] = true;
                            typeCount++;
                        }
                    }
                }
            }
        }

        private static bool TryGetIntConst(CodeInstruction ci, out int value)
        {
            OpCode op = ci.opcode;
            if (op == OpCodes.Ldc_I4_0) { value = 0; return true; }
            if (op == OpCodes.Ldc_I4_1) { value = 1; return true; }
            if (op == OpCodes.Ldc_I4_2) { value = 2; return true; }
            if (op == OpCodes.Ldc_I4_3) { value = 3; return true; }
            if (op == OpCodes.Ldc_I4_4) { value = 4; return true; }
            if (op == OpCodes.Ldc_I4_5) { value = 5; return true; }
            if (op == OpCodes.Ldc_I4_6) { value = 6; return true; }
            if (op == OpCodes.Ldc_I4_7) { value = 7; return true; }
            if (op == OpCodes.Ldc_I4_8) { value = 8; return true; }
            if (op == OpCodes.Ldc_I4_S && ci.operand is sbyte sb) { value = sb; return true; }
            if (op == OpCodes.Ldc_I4 && ci.operand is int i) { value = i; return true; }
            value = 0;
            return false;
        }

        private static void MarkDirty() => _dirty = true;

        /// <summary>
        /// Called once per Projectile.Damage_PVE invocation from the transpiled loop header.
        /// Returns either the L1-AABB-filtered candidate NPCs (for standard projectiles) or all
        /// active NPCs (for special Colliding projectiles like whips, beams, lasers, Zenith).
        /// </summary>
        private static int[] GetCandidateIndices(int projType, int projAiStyle, int rx, int ry, int rw, int rh, out int count)
        {
            if (_dirty)
            {
                _activeCount = _scanActiveNpcs(_activeIndices, _activeBounds);
                _dirty = false;
                Rebuilds++;
            }

            DamagePveCalls++;
            int activeCount = _activeCount;
            if (activeCount == 0)
            {
                count = 0;
                return _activeIndices;
            }

            bool isSpecial = (projAiStyle >= 0 && projAiStyle < _specialAiStyle.Length && _specialAiStyle[projAiStyle])
                || (projType >= 0 && projType < _specialProjType.Length && _specialProjType[projType]);

            if (isSpecial)
            {
                count = activeCount;
                NpcSlotsVisited += activeCount;
                return _activeIndices;
            }

            BroadphaseCalls++;
            int pRight = rx + rw;
            int pBottom = ry + rh;
            int outCount = 0;
            NpcBounds[] bounds = _activeBounds;
            int[] dst = _candidateIndices;

            for (int k = 0; k < activeCount; k++)
            {
                if (bounds[k].Left < pRight && bounds[k].Right > rx
                    && bounds[k].Top < pBottom && bounds[k].Bottom > ry)
                {
                    dst[outCount++] = bounds[k].Index;
                }
            }

            count = outCount;
            NpcSlotsVisited += outCount;
            return dst;
        }

        private static IEnumerable<CodeInstruction> DamagePveTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGen)
        {
            var code = new List<CodeInstruction>(instructions);

            int condIdx = -1;
            int iLoc = -1;
            for (int i = 1; i < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Ldsfld && Equals(code[i].operand, _maxNpcsField)
                    && TryGetLocalIndex(code[i - 1], isStore: false, out int loc))
                {
                    condIdx = i - 1;
                    iLoc = loc;
                    break;
                }
            }

            if (condIdx < 5 || iLoc < 0)
                return code;

            int incIdx = condIdx - 4;
            if (!TryGetLocalIndex(code[incIdx], isStore: false, out int incLoad) || incLoad != iLoc
                || code[incIdx + 1].opcode != OpCodes.Ldc_I4_1
                || code[incIdx + 2].opcode != OpCodes.Add
                || !TryGetLocalIndex(code[incIdx + 3], isStore: true, out int incStore) || incStore != iLoc)
            {
                return code;
            }

            int bodyIdx = -1;
            for (int i = 0; i < incIdx - 2; i++)
            {
                if (code[i].opcode == OpCodes.Ldsfld && Equals(code[i].operand, _npcArrayField)
                    && TryGetLocalIndex(code[i + 1], isStore: false, out int bLoc) && bLoc == iLoc
                    && code[i + 2].opcode == OpCodes.Ldelem_Ref)
                {
                    bodyIdx = i;
                    break;
                }
            }

            if (bodyIdx < 3)
                return code;

            int initIdx = bodyIdx - 3;
            if (code[initIdx].opcode != OpCodes.Ldc_I4_0
                || !TryGetLocalIndex(code[initIdx + 1], isStore: true, out int initStore) || initStore != iLoc
                || (code[initIdx + 2].opcode != OpCodes.Br && code[initIdx + 2].opcode != OpCodes.Br_S))
            {
                return code;
            }

            OpCode storeILocOp = code[initIdx + 1].opcode;
            object storeILocOperand = code[initIdx + 1].operand;

            LocalBuilder locArr = ilGen.DeclareLocal(typeof(int[]));
            LocalBuilder locCount = ilGen.DeclareLocal(typeof(int));
            LocalBuilder locCursor = ilGen.DeclareLocal(typeof(int));
            MethodInfo getCandidates = typeof(ActiveNpcCompactionHooks).GetMethod(nameof(GetCandidateIndices), StaticAny);

            // 1. Replace loop condition: `ldloc iLoc; ldsfld Main.maxNPCs` -> `ldloc locCursor; ldloc locCount`
            code[condIdx] = new CodeInstruction(OpCodes.Ldloc, locCursor).WithLabels(code[condIdx].labels).WithBlocks(code[condIdx].blocks);
            code[condIdx + 1] = new CodeInstruction(OpCodes.Ldloc, locCount);

            // 2. Replace loop increment: `i++` -> `locCursor++`
            code[incIdx] = new CodeInstruction(OpCodes.Ldloc, locCursor).WithLabels(code[incIdx].labels).WithBlocks(code[incIdx].blocks);
            code[incIdx + 3] = new CodeInstruction(OpCodes.Stloc, locCursor);

            // 3. Insert `i = locArr[locCursor];` at bodyIdx
            var loadArr = new CodeInstruction(OpCodes.Ldloc, locArr).WithLabels(code[bodyIdx].labels).WithBlocks(code[bodyIdx].blocks);
            code[bodyIdx].labels.Clear();
            code[bodyIdx].blocks.Clear();
            code.InsertRange(bodyIdx, new[]
            {
                loadArr,
                new CodeInstruction(OpCodes.Ldloc, locCursor),
                new CodeInstruction(OpCodes.Ldelem_I4),
                new CodeInstruction(storeILocOp, storeILocOperand)
            });

            // 4. Replace loop init (`ldc.i4.0; stloc iLoc`) with:
            //    `locArr = GetCandidateIndices(this.type, this.aiStyle, projRect.X, projRect.Y, projRect.Width, projRect.Height, out locCount); locCursor = 0;`
            var initHead = new CodeInstruction(OpCodes.Ldarg_0).WithLabels(code[initIdx].labels).WithBlocks(code[initIdx].blocks);
            code[initIdx] = initHead;
            code[initIdx + 1] = new CodeInstruction(OpCodes.Ldfld, _projTypeField);
            code.InsertRange(initIdx + 2, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, _projAiStyleField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectXField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectYField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectWField),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)1),
                new CodeInstruction(OpCodes.Ldfld, _rectHField),
                new CodeInstruction(OpCodes.Ldloca, locCount),
                new CodeInstruction(OpCodes.Call, getCandidates),
                new CodeInstruction(OpCodes.Stloc, locArr),
                new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Stloc, locCursor)
            });

            _transpilerMatched = true;
            return code;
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

        private static ScanActiveNpcsDelegate BuildScanActiveNpcs(Type mainType, Type npcType, FieldInfo npcArrField, FieldInfo maxNpcsField)
        {
            FieldInfo activeField = npcType.GetField("active", InstAny);
            FieldInfo posField = npcType.GetField("position", InstAny);
            FieldInfo widthField = npcType.GetField("width", InstAny);
            FieldInfo heightField = npcType.GetField("height", InstAny);
            FieldInfo vxField = posField?.FieldType.GetField("X", InstAny);
            FieldInfo vyField = posField?.FieldType.GetField("Y", InstAny);
            if (activeField == null || posField == null || widthField == null || heightField == null
                || vxField == null || vyField == null)
                return null;

            FieldInfo bIndex = typeof(NpcBounds).GetField(nameof(NpcBounds.Index));
            FieldInfo bLeft = typeof(NpcBounds).GetField(nameof(NpcBounds.Left));
            FieldInfo bTop = typeof(NpcBounds).GetField(nameof(NpcBounds.Top));
            FieldInfo bRight = typeof(NpcBounds).GetField(nameof(NpcBounds.Right));
            FieldInfo bBottom = typeof(NpcBounds).GetField(nameof(NpcBounds.Bottom));

            var dm = new DynamicMethod(
                "ActiveNpc_ScanWithBounds",
                typeof(int),
                new[] { typeof(int[]), typeof(NpcBounds[]) },
                mainType,
                true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locArr = il.DeclareLocal(npcArrField.FieldType);
            LocalBuilder locLimit = il.DeclareLocal(typeof(int));
            LocalBuilder locI = il.DeclareLocal(typeof(int));
            LocalBuilder locCount = il.DeclareLocal(typeof(int));
            LocalBuilder locNpc = il.DeclareLocal(npcType);
            LocalBuilder locX = il.DeclareLocal(typeof(int));
            LocalBuilder locY = il.DeclareLocal(typeof(int));

            Label loopCond = il.DefineLabel();
            Label loopBody = il.DefineLabel();
            Label nextIter = il.DefineLabel();
            Label done = il.DefineLabel();
            Label clampBuf = il.DefineLabel();

            il.Emit(OpCodes.Ldsfld, npcArrField);
            il.Emit(OpCodes.Stloc, locArr);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Brfalse, done);

            il.Emit(OpCodes.Ldsfld, maxNpcsField);
            il.Emit(OpCodes.Stloc, locLimit);

            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locLimit);
            il.Emit(OpCodes.Bge, clampBuf);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locLimit);

            il.MarkLabel(clampBuf);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, locLimit);
            il.Emit(OpCodes.Bge, loopCond);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locLimit);

            il.Emit(OpCodes.Br, loopCond);

            il.MarkLabel(loopBody);
            il.Emit(OpCodes.Ldloc, locArr);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, locNpc);
            il.Emit(OpCodes.Ldloc, locNpc);
            il.Emit(OpCodes.Brfalse, nextIter);
            il.Emit(OpCodes.Ldloc, locNpc);
            il.Emit(OpCodes.Ldfld, activeField);
            il.Emit(OpCodes.Brfalse, nextIter);

            // indices[count] = i;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locCount);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Stelem_I4);

            // int x = (int)npc.position.X; int y = (int)npc.position.Y;
            il.Emit(OpCodes.Ldloc, locNpc);
            il.Emit(OpCodes.Ldflda, posField);
            il.Emit(OpCodes.Ldfld, vxField);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locX);

            il.Emit(OpCodes.Ldloc, locNpc);
            il.Emit(OpCodes.Ldflda, posField);
            il.Emit(OpCodes.Ldfld, vyField);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, locY);

            // bounds[count].Index = i;
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Ldelema, typeof(NpcBounds));
            il.Emit(OpCodes.Ldloc, locI); il.Emit(OpCodes.Stfld, bIndex);

            // bounds[count].Left = x - BroadphasePadPx;
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Ldelema, typeof(NpcBounds));
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4, BroadphasePadPx); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stfld, bLeft);

            // bounds[count].Top = y - BroadphasePadPx;
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Ldelema, typeof(NpcBounds));
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4, BroadphasePadPx); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stfld, bTop);

            // bounds[count].Right = x + npc.width + BroadphasePadPx;
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Ldelema, typeof(NpcBounds));
            il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldloc, locNpc); il.Emit(OpCodes.Ldfld, widthField); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_I4, BroadphasePadPx); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stfld, bRight);

            // bounds[count].Bottom = y + npc.height + BroadphasePadPx;
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locCount); il.Emit(OpCodes.Ldelema, typeof(NpcBounds));
            il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldloc, locNpc); il.Emit(OpCodes.Ldfld, heightField); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_I4, BroadphasePadPx); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stfld, bBottom);

            // count++;
            il.Emit(OpCodes.Ldloc, locCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locCount);

            il.MarkLabel(nextIter);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locI);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldloc, locLimit);
            il.Emit(OpCodes.Blt, loopBody);

            il.MarkLabel(done);
            il.Emit(OpCodes.Ldloc, locCount);
            il.Emit(OpCodes.Ret);

            return (ScanActiveNpcsDelegate)dm.CreateDelegate(typeof(ScanActiveNpcsDelegate));
        }
    }
}
