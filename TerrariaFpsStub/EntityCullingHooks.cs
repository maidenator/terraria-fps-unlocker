using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Tightens Terraria's oversized off-screen frustum culling rectangles in Main.DrawDust.
    /// In Terraria 1.4.6.2, Main.DrawDust constructs local 1 with (500, 50, 1000, 100) and then
    /// immediately overwrites local 1 with (1000, 1050, 2000, 2100) and copies it to local 2,
    /// so every dust uses the second rectangle. Tightening the active rectangle to a safe
    /// screen-aligned margin (128x128px) cuts off-screen Lighting.GetColor, transform, and
    /// SpriteBatch.Draw calls without popping visible or long-trail particles at 100%-200% zoom.
    /// </summary>
    internal static class EntityCullingHooks
    {
        private const int NormalPadX = 64;
        private const int NormalPadY = 50;
        private const int ActivePadX = 128;
        private const int ActivePadY = 128;

        private static bool _installed;
        public static bool Installed => _installed;

        public static void Install(Harmony harmony, Assembly terrariaAssembly)
        {
            if (_installed || harmony == null || terrariaAssembly == null) return;

            try
            {
                const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type mainType = terrariaAssembly.GetType("Terraria.Main", throwOnError: false);
                MethodInfo drawDust = mainType?.GetMethod("DrawDust", InstAny, null, Type.EmptyTypes, null);
                if (drawDust == null)
                {
                    StubLogger.Warn("EntityCulling: Main.DrawDust not found; skipped.");
                    return;
                }

                harmony.Patch(
                    drawDust,
                    transpiler: new HarmonyMethod(typeof(EntityCullingHooks), nameof(DrawDustTranspiler)));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"EntityCulling: failed to patch Main.DrawDust ({ex.Message}).");
            }
        }

        private static IEnumerable<CodeInstruction> DrawDustTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int normalIdx = FindRectPattern(code, 0, 500, 50, 1000, 100, out int[] nPos);
            int[] sPos = null;
            int specialIdx = normalIdx >= 0
                ? FindRectPattern(code, normalIdx + 1, 1000, 1050, 2000, 2100, out sPos)
                : -1;

            if (normalIdx < 0 || specialIdx < 0)
            {
                StubLogger.Warn("EntityCulling: Main.DrawDust culling rectangle pattern did not match; leaving vanilla.");
                return code;
            }

            SetIntConst(code[nPos[0]], NormalPadX);
            SetIntConst(code[nPos[1]], NormalPadY);
            SetIntConst(code[nPos[2]], NormalPadX * 2);
            SetIntConst(code[nPos[3]], NormalPadY * 2);

            SetIntConst(code[sPos[0]], ActivePadX);
            SetIntConst(code[sPos[1]], ActivePadY);
            SetIntConst(code[sPos[2]], ActivePadX * 2);
            SetIntConst(code[sPos[3]], ActivePadY * 2);

            if (!_installed)
            {
                _installed = true;
                StubLogger.Info(
                    $"EntityCulling: tightened Main.DrawDust frustum rects " +
                    $"(rect1: 500x50 -> {NormalPadX}x{NormalPadY}px; active rect2: 1000x1050 -> {ActivePadX}x{ActivePadY}px).");
            }
            return code;
        }

        private static int FindRectPattern(List<CodeInstruction> code, int start, int p0, int p1, int p2, int p3, out int[] positions)
        {
            positions = new int[4];
            int state = 0;
            int[] expected = { p0, p1, p2, p3 };

            int limit = Math.Min(code.Count, start + 160);
            for (int i = start; i < limit; i++)
            {
                if (TryGetIntConst(code[i], out int val) && val == expected[state])
                {
                    positions[state] = i;
                    state++;
                    if (state == 4)
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        private static bool TryGetIntConst(CodeInstruction ci, out int value)
        {
            if (ci.opcode == OpCodes.Ldc_I4 && ci.operand is int i)
            {
                value = i;
                return true;
            }
            if (ci.opcode == OpCodes.Ldc_I4_S && ci.operand is sbyte sb)
            {
                value = sb;
                return true;
            }
            value = 0;
            return false;
        }

        private static void SetIntConst(CodeInstruction ci, int value)
        {
            if (value >= sbyte.MinValue && value <= sbyte.MaxValue)
            {
                ci.opcode = OpCodes.Ldc_I4_S;
                ci.operand = (sbyte)value;
            }
            else
            {
                ci.opcode = OpCodes.Ldc_I4;
                ci.operand = value;
            }
        }
    }
}
