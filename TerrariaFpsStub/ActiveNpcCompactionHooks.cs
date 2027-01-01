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
        private const int CandidatePoolDepth = 4;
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
        private static readonly int[][] _candidatePool = CreateCandidatePool();
        private static int _candidateDepth;
        private static readonly bool[] _specialAiStyle = new bool[512];
        private static readonly bool[] _specialProjType = new bool[4096];
        private static bool _broadphaseDisabled;

        private static int _activeCount;
        private static bool _dirty = true;
        private static bool _transpilerMatched;

        internal static bool BroadphaseDisabled => _broadphaseDisabled;
        internal static int CandidateDepth => _candidateDepth;
        internal static bool IsSpecialAiStyle(int aiStyle) => aiStyle >= 0 && aiStyle < _specialAiStyle.Length && _specialAiStyle[aiStyle];
        internal static bool IsSpecialProjType(int projType) => projType >= 0 && projType < _specialProjType.Length && _specialProjType[projType];

        private static int[][] CreateCandidatePool()
        {
            var pool = new int[CandidatePoolDepth][];
            for (int i = 0; i < CandidatePoolDepth; i++)
                pool[i] = new int[MaxNpcCapacity];
            return pool;
        }

        // Diagnostics
        public static long DamagePveCalls;
        public static long BroadphaseCalls;
        public static long NpcSlotsVisited;
        public static long Rebuilds;

        public static void Reset()
        {
            _dirty = true;
            _activeCount = 0;
            _candidateDepth = 0;
        }

        internal static void BindForTest(Type mainType, Type npcType)
        {
            _npcArrayField = mainType.GetField("npc", StaticAny);
            _maxNpcsField = mainType.GetField("maxNPCs", StaticAny);
            _scanActiveNpcs = BuildScanActiveNpcs(mainType, npcType, _npcArrayField, _maxNpcsField);
            _broadphaseDisabled = false;
            Array.Clear(_specialAiStyle, 0, _specialAiStyle.Length);
            Array.Clear(_specialProjType, 0, _specialProjType.Length);
            Reset();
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

                // Track re-entrant Damage_PVE nesting depth via prefix + finalizer so nested
                // projectile hits never overwrite an outer loop's candidate buffer and depth
                // is always restored even if an exception unwinds the call.
                harmony.Patch(
                    damagePve,
                    prefix: new HarmonyMethod(typeof(ActiveNpcCompactionHooks), nameof(DamagePvePrefix)),
                    finalizer: new HarmonyMethod(typeof(ActiveNpcCompactionHooks), nameof(DamagePveFinalizer)));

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
                StubLogger.Info($"ActiveNpc: installed Projectile.Damage_PVE L1 AABB broadphase (broadphase={!_broadphaseDisabled}, specialAiStyles={specialStyles}, specialTypes={specialTypes}, NewNPC={newNpcPatched}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("ActiveNpc: failed to install hooks: " + ex.Message);
            }
        }

        internal static void ScanSpecialCollidingProjectiles(
            MethodInfo colliding,
            FieldInfo projTypeField,
            FieldInfo projAiStyleField,
            out int styleCount,
            out int typeCount)
        {
            _projTypeField = projTypeField;
            _projAiStyleField = projAiStyleField;
            ScanSpecialCollidingProjectiles(colliding, out styleCount, out typeCount);
        }

        private static void ScanSpecialCollidingProjectiles(MethodInfo colliding, out int styleCount, out int typeCount)
        {
            Array.Clear(_specialAiStyle, 0, _specialAiStyle.Length);
            Array.Clear(_specialProjType, 0, _specialProjType.Length);
            _broadphaseDisabled = false;

            // Always mark whips (aiStyle 165) as special.
            _specialAiStyle[165] = true;

            styleCount = 1;
            typeCount = 0;

            try
            {
                var il = PatchProcessor.GetOriginalInstructions(colliding);
                if (il == null || il.Count == 0)
                {
                    _broadphaseDisabled = true;
                    StubLogger.Warn("ActiveNpc: Projectile.Colliding IL unavailable; failing closed (broadphase disabled).");
                    return;
                }

                // Pass 1: discover local variables aliasing this.type or this.aiStyle
                // (e.g. C# switch lowering: `ldfld type; stloc V; ldloc V; ...`).
                var typeLocals = new HashSet<int>();
                var styleLocals = new HashSet<int>();

                for (int i = 0; i < il.Count; i++)
                {
                    if (il[i].opcode != OpCodes.Ldfld) continue;

                    bool isType = Equals(il[i].operand, _projTypeField);
                    bool isStyle = Equals(il[i].operand, _projAiStyleField);
                    if (!isType && !isStyle) continue;

                    if (i + 1 < il.Count && TryGetLocalIndex(il[i + 1], isStore: true, out int directLoc))
                    {
                        if (isType) typeLocals.Add(directLoc);
                        else styleLocals.Add(directLoc);
                    }
                    else if (i + 2 < il.Count && il[i + 1].opcode == OpCodes.Dup
                        && TryGetLocalIndex(il[i + 2], isStore: true, out int dupLoc))
                    {
                        if (isType) typeLocals.Add(dupLoc);
                        else styleLocals.Add(dupLoc);
                    }
                }

                // Propagate simple local-to-local copies (`ldloc src; stloc dst`).
                for (int pass = 0; pass < 4; pass++)
                {
                    bool changed = false;
                    for (int i = 0; i < il.Count - 1; i++)
                    {
                        if (TryGetLocalIndex(il[i], isStore: false, out int srcLoc)
                            && TryGetLocalIndex(il[i + 1], isStore: true, out int dstLoc))
                        {
                            if (typeLocals.Contains(srcLoc) && typeLocals.Add(dstLoc)) changed = true;
                            if (styleLocals.Contains(srcLoc) && styleLocals.Add(dstLoc)) changed = true;
                        }
                    }
                    if (!changed) break;
                }

                var handledSetsFields = new HashSet<FieldInfo>();

                // Pass 2: scan all loads of this.type / this.aiStyle (field or aliased local).
                for (int i = 0; i < il.Count; i++)
                {
                    if (!TryClassifyLoad(il[i], typeLocals, styleLocals, out bool isType, out bool isStyle, out bool isFieldLoad))
                        continue;

                    // 2a. Direct 0-based switch table: `[load]; switch labels`
                    if (i + 1 < il.Count && il[i + 1].opcode == OpCodes.Switch && il[i + 1].operand is Label[] zeroLabels)
                    {
                        for (int k = 0; k < zeroLabels.Length; k++)
                            MarkSpecial(isStyle, isType, k, ref styleCount, ref typeCount);
                        continue;
                    }

                    // 2b. Offset switch table or unsigned range check:
                    //     `[load]; ldc.i4 baseVal; sub; [stloc X; ldloc X | dup; stloc X;] switch labels`
                    //     OR Roslyn range check: `[load]; ldc.i4 baseVal; sub; [stloc X; ldloc X;] ldc.i4 delta; (bgt.un|ble.un|blt.un|bge.un|cgt.un|clt.un)`
                    if (i + 3 < il.Count && TryGetIntConst(il[i + 1], out int baseVal) && il[i + 2].opcode == OpCodes.Sub)
                    {
                        int afterSub = SkipTempStoreReload(il, i + 3);
                        int swIdx = FindNearbySwitch(il, afterSub, 3);
                        if (swIdx >= 0 && il[swIdx].operand is Label[] offsetLabels)
                        {
                            for (int k = 0; k < offsetLabels.Length; k++)
                                MarkSpecial(isStyle, isType, baseVal + k, ref styleCount, ref typeCount);
                            continue;
                        }

                        if (afterSub + 1 < il.Count && TryGetIntConst(il[afterSub], out int delta) && IsUnsignedRangeOp(il[afterSub + 1].opcode))
                        {
                            if (delta >= 0 && delta <= 64)
                            {
                                for (int k = 0; k <= delta; k++)
                                    MarkSpecial(isStyle, isType, baseVal + k, ref styleCount, ref typeCount);
                            }
                            else
                            {
                                _broadphaseDisabled = true;
                            }
                            continue;
                        }
                    }

                    // 2c. Static array / ProjectileID.Sets indexing:
                    //     `ldsfld arrField; [ldarg.0; ldfld type | ldloc typeLoc]; ldelem.*`
                    if (i + 1 < il.Count && IsArrayElementLoad(il[i + 1].opcode))
                    {
                        int arrLoadIdx = isFieldLoad ? i - 2 : i - 1;
                        if (arrLoadIdx >= 0 && il[arrLoadIdx].opcode == OpCodes.Ldsfld && il[arrLoadIdx].operand is FieldInfo arrField)
                        {
                            handledSetsFields.Add(arrField);
                            bool invertCheck = i + 2 < il.Count && (il[i + 2].opcode == OpCodes.Brfalse || il[i + 2].opcode == OpCodes.Brfalse_S);
                            ScanStaticSetField(arrField, isStyle, isType, invertCheck, ref styleCount, ref typeCount);
                            continue;
                        }
                    }

                    // 2d. Classic two-branch range check:
                    //     `[load]; ldc.i4 low; blt/blt.s L; [load]; ldc.i4 high; bgt/bgt.s L`
                    if (TryScanClassicRange(il, i, isType, isStyle, typeLocals, styleLocals, ref styleCount, ref typeCount))
                        continue;

                    // 2e. Direct comparison with constant on RHS: `[load]; ldc.i4 X`
                    if (i + 1 < il.Count && TryGetIntConst(il[i + 1], out int rhsVal))
                    {
                        MarkSpecial(isStyle, isType, rhsVal, ref styleCount, ref typeCount);
                    }

                    // 2f. Constant on LHS: `ldc.i4 X; [ldarg.0; ldfld | ldloc]`
                    int lhsConstIdx = isFieldLoad ? i - 2 : i - 1;
                    if (lhsConstIdx >= 0 && TryGetIntConst(il[lhsConstIdx], out int lhsVal))
                    {
                        MarkSpecial(isStyle, isType, lhsVal, ref styleCount, ref typeCount);
                    }
                }

                // Pass 3: fail-closed sweep for any ProjectileID.Sets field referenced in Colliding
                // that was not directly indexed via pattern 2c (e.g., passed to a helper or complex index).
                for (int i = 0; i < il.Count; i++)
                {
                    if (il[i].opcode == OpCodes.Ldsfld && il[i].operand is FieldInfo fi
                        && !handledSetsFields.Contains(fi)
                        && fi.DeclaringType != null
                        && fi.DeclaringType.Name == "Sets"
                        && fi.DeclaringType.DeclaringType != null
                        && fi.DeclaringType.DeclaringType.Name == "ProjectileID")
                    {
                        ScanStaticSetField(fi, isStyle: false, isType: true, invertCheck: false, ref styleCount, ref typeCount);
                    }
                }

                // Fail closed if Colliding is non-trivial but yielded zero discovered special cases.
                if (!_broadphaseDisabled && il.Count > 50 && styleCount <= 1 && typeCount == 0)
                {
                    _broadphaseDisabled = true;
                    StubLogger.Warn("ActiveNpc: Projectile.Colliding scan found no special projectiles in non-trivial method; failing closed (broadphase disabled).");
                }
            }
            catch (Exception ex)
            {
                _broadphaseDisabled = true;
                StubLogger.Warn("ActiveNpc: Projectile.Colliding scan failed; failing closed (broadphase disabled): " + ex.Message);
            }
        }

        private static bool TryClassifyLoad(
            CodeInstruction ci,
            HashSet<int> typeLocals,
            HashSet<int> styleLocals,
            out bool isType,
            out bool isStyle,
            out bool isFieldLoad)
        {
            if (ci.opcode == OpCodes.Ldfld)
            {
                isType = Equals(ci.operand, _projTypeField);
                isStyle = Equals(ci.operand, _projAiStyleField);
                isFieldLoad = true;
                return isType || isStyle;
            }

            if (TryGetLocalIndex(ci, isStore: false, out int loc))
            {
                isType = typeLocals.Contains(loc);
                isStyle = styleLocals.Contains(loc);
                isFieldLoad = false;
                return isType || isStyle;
            }

            isType = false;
            isStyle = false;
            isFieldLoad = false;
            return false;
        }

        private static int FindNearbySwitch(List<CodeInstruction> il, int start, int maxLookahead)
        {
            int limit = Math.Min(il.Count, start + maxLookahead);
            for (int j = start; j < limit; j++)
            {
                if (il[j].opcode == OpCodes.Switch)
                    return j;
            }
            return -1;
        }

        private static int SkipTempStoreReload(List<CodeInstruction> il, int idx)
        {
            if (idx + 1 < il.Count
                && TryGetLocalIndex(il[idx], isStore: true, out int stLoc)
                && TryGetLocalIndex(il[idx + 1], isStore: false, out int ldLoc)
                && stLoc == ldLoc)
            {
                return idx + 2;
            }
            if (idx + 1 < il.Count
                && il[idx].opcode == OpCodes.Dup
                && TryGetLocalIndex(il[idx + 1], isStore: true, out _))
            {
                return idx + 2;
            }
            return idx;
        }

        private static bool IsUnsignedRangeOp(OpCode op)
        {
            return op == OpCodes.Bgt_Un || op == OpCodes.Bgt_Un_S
                || op == OpCodes.Ble_Un || op == OpCodes.Ble_Un_S
                || op == OpCodes.Blt_Un || op == OpCodes.Blt_Un_S
                || op == OpCodes.Bge_Un || op == OpCodes.Bge_Un_S
                || op == OpCodes.Cgt_Un || op == OpCodes.Clt_Un;
        }

        private static bool IsArrayElementLoad(OpCode op)
        {
            return op == OpCodes.Ldelem_U1 || op == OpCodes.Ldelem_I1
                || op == OpCodes.Ldelem_I2 || op == OpCodes.Ldelem_U2
                || op == OpCodes.Ldelem_I4 || op == OpCodes.Ldelem_U4
                || op == OpCodes.Ldelem_R4 || op == OpCodes.Ldelem_Ref
                || op == OpCodes.Ldelem || op == OpCodes.Ldelema;
        }

        private static bool TryScanClassicRange(
            List<CodeInstruction> il,
            int i,
            bool isType,
            bool isStyle,
            HashSet<int> typeLocals,
            HashSet<int> styleLocals,
            ref int styleCount,
            ref int typeCount)
        {
            if (i + 6 >= il.Count) return false;
            if (!TryGetIntConst(il[i + 1], out int low)) return false;
            OpCode br1 = il[i + 2].opcode;
            if (br1 != OpCodes.Blt && br1 != OpCodes.Blt_S) return false;

            int nextLoad = i + 3;
            if (il[nextLoad].opcode == OpCodes.Ldarg_0 && nextLoad + 1 < il.Count)
                nextLoad++;

            if (nextLoad + 2 >= il.Count) return false;
            if (!TryClassifyLoad(il[nextLoad], typeLocals, styleLocals, out bool t2, out bool s2, out _)) return false;
            if (t2 != isType || s2 != isStyle) return false;
            if (!TryGetIntConst(il[nextLoad + 1], out int high)) return false;
            OpCode br2 = il[nextLoad + 2].opcode;
            if (br2 != OpCodes.Bgt && br2 != OpCodes.Bgt_S) return false;
            if (!SameBranchTarget(il, il[i + 2].operand, il[nextLoad + 2].operand)) return false;

            if (high >= low && high - low <= 64)
            {
                for (int v = low; v <= high; v++)
                    MarkSpecial(isStyle, isType, v, ref styleCount, ref typeCount);
                return true;
            }

            return false;
        }

        private static bool SameBranchTarget(List<CodeInstruction> il, object op1, object op2)
        {
            if (Equals(op1, op2)) return true;
            if (!(op1 is Label l1) || !(op2 is Label l2)) return false;
            int t1 = -1, t2 = -1;
            for (int k = 0; k < il.Count; k++)
            {
                var labels = il[k].labels;
                if (labels.Count == 0) continue;
                if (t1 < 0 && labels.Contains(l1)) t1 = k;
                if (t2 < 0 && labels.Contains(l2)) t2 = k;
                if (t1 >= 0 && t2 >= 0) return t1 == t2;
            }
            return false;
        }

        private static void ScanStaticSetField(
            FieldInfo arrField,
            bool isStyle,
            bool isType,
            bool invertCheck,
            ref int styleCount,
            ref int typeCount)
        {
            try
            {
                object raw = arrField.GetValue(null);
                if (raw is bool[] boolArr && boolArr.Length > 0)
                {
                    bool defaultVal = boolArr[0];
                    if (defaultVal && !invertCheck)
                    {
                        // Default-true set tested for true: fail closed conservatively.
                        _broadphaseDisabled = true;
                        return;
                    }

                    bool targetVal = !defaultVal;
                    for (int idx = 0; idx < boolArr.Length; idx++)
                    {
                        if (boolArr[idx] == targetVal)
                            MarkSpecial(isStyle, isType, idx, ref styleCount, ref typeCount);
                    }
                    return;
                }

                if (raw is int[] intArr && intArr.Length > 0)
                {
                    int defaultVal = intArr[0];
                    for (int idx = 0; idx < intArr.Length; idx++)
                    {
                        if (intArr[idx] != defaultVal)
                            MarkSpecial(isStyle, isType, idx, ref styleCount, ref typeCount);
                    }
                    return;
                }

                if (raw is float[] floatArr && floatArr.Length > 0)
                {
                    float defaultVal = floatArr[0];
                    for (int idx = 0; idx < floatArr.Length; idx++)
                    {
                        if (floatArr[idx] != defaultVal)
                            MarkSpecial(isStyle, isType, idx, ref styleCount, ref typeCount);
                    }
                    return;
                }

                // Uninitialized or unsupported Sets array: fail closed so custom hitboxes are never pruned.
                _broadphaseDisabled = true;
            }
            catch
            {
                _broadphaseDisabled = true;
            }
        }

        private static void MarkSpecial(bool isStyle, bool isType, int val, ref int styleCount, ref int typeCount)
        {
            if (val < 0) return;

            if (isStyle)
            {
                if (val >= _specialAiStyle.Length)
                {
                    _broadphaseDisabled = true;
                    return;
                }
                if (!_specialAiStyle[val])
                {
                    _specialAiStyle[val] = true;
                    styleCount++;
                }
            }
            else if (isType)
            {
                if (val >= _specialProjType.Length)
                {
                    _broadphaseDisabled = true;
                    return;
                }
                if (!_specialProjType[val])
                {
                    _specialProjType[val] = true;
                    typeCount++;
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

        internal static void DamagePvePrefix(out int __state) => __state = _candidateDepth;

        internal static void DamagePveFinalizer(int __state) => _candidateDepth = __state;

        /// <summary>
        /// Called once per Projectile.Damage_PVE invocation from the transpiled loop header.
        /// Returns either a depth-scoped L1-AABB-filtered candidate buffer (for standard projectiles)
        /// or all active NPCs (for special Colliding projectiles, fail-closed mode, or exceeded nesting depth).
        /// </summary>
        internal static int[] GetCandidateIndices(int projType, int projAiStyle, int rx, int ry, int rw, int rh, out int count)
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

            bool isSpecial = _broadphaseDisabled
                || (projAiStyle >= 0 && projAiStyle < _specialAiStyle.Length && _specialAiStyle[projAiStyle])
                || (projType >= 0 && projType < _specialProjType.Length && _specialProjType[projType]);

            if (isSpecial)
            {
                count = activeCount;
                NpcSlotsVisited += activeCount;
                return _activeIndices;
            }

            int depth = _candidateDepth;
            if (depth < 0 || depth >= CandidatePoolDepth)
            {
                // Nesting depth exceeded pool capacity: fall back safely to full active list.
                count = activeCount;
                NpcSlotsVisited += activeCount;
                return _activeIndices;
            }

            _candidateDepth = depth + 1;
            BroadphaseCalls++;
            int pRight = rx + rw;
            int pBottom = ry + rh;
            int outCount = 0;
            NpcBounds[] bounds = _activeBounds;
            int[] dst = _candidatePool[depth];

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
