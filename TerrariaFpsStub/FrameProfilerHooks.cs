using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Lazily binds lightweight Harmony Prefix/Finalizer pairs onto Terraria's major
    /// draw and update passes only when the user enables the Frame Profiler.
    /// Zero hooks are installed when profiling is disabled at launch.
    /// </summary>
    internal static class FrameProfilerHooks
    {
        private static FrameProfiler _profiler;
        private static bool _installAttempted;
        private static int _patchedCount;
        private static int _totalCandidates;

        public static bool IsInstalled => _installAttempted;
        public static int PatchedCount => _patchedCount;

        public static void EnsureInstalled(Harmony harmony, Assembly terrariaAssembly, FrameProfiler profiler)
        {
            if (_installAttempted || harmony == null || terrariaAssembly == null || profiler == null)
                return;

            _installAttempted = true;
            _profiler = profiler;
            _patchedCount = 0;
            _totalCandidates = 0;

            var missing = new List<string>();
            const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            Type mainType = terrariaAssembly.GetType("Terraria.Main", throwOnError: false);
            Type lightingType = terrariaAssembly.GetType("Terraria.Lighting", throwOnError: false);
            Type waterShaderType = terrariaAssembly.GetType("Terraria.GameContent.Shaders.WaterShaderData", throwOnError: false);
            Type filterMgrType = terrariaAssembly.GetType("Terraria.Graphics.Effects.FilterManager", throwOnError: false);

            // Logic tick (60 Hz in-world)
            PatchZeroArg(harmony, mainType, "DoUpdateInWorld", InstanceAny, nameof(BeginDoUpdate), nameof(EndDoUpdate), missing);

            // Lighting
            PatchByParamCount(harmony, lightingType, "LightTiles", StaticAny, 1, nameof(BeginLighting), nameof(EndLighting), missing);

            // RenderToTargets + sub-passes
            PatchZeroArg(harmony, mainType, "RenderToTargets", InstanceAny, nameof(BeginRenderTargets), nameof(EndRenderTargets), missing);
            PatchZeroArg(harmony, mainType, "RenderTiles", InstanceAny, nameof(BeginRtTiles), nameof(EndRtTiles), missing);
            PatchZeroArg(harmony, mainType, "RenderTiles2", InstanceAny, nameof(BeginRtTiles), nameof(EndRtTiles), missing);
            PatchZeroArg(harmony, mainType, "RenderWalls", InstanceAny, nameof(BeginRtWalls), nameof(EndRtWalls), missing);
            PatchZeroArg(harmony, mainType, "RenderWallsAndBlacks", InstanceAny, nameof(BeginRtWalls), nameof(EndRtWalls), missing);
            PatchZeroArg(harmony, mainType, "RenderWater", InstanceAny, nameof(BeginRtWater), nameof(EndRtWater), missing);
            PatchZeroArg(harmony, mainType, "RenderBackgroundWater", InstanceAny, nameof(BeginRtWater), nameof(EndRtWater), missing);
            PatchZeroArg(harmony, mainType, "RenderBackground", InstanceAny, nameof(BeginRtBackground), nameof(EndRtBackground), missing);
            PatchZeroArg(harmony, mainType, "RenderBlacks", InstanceAny, nameof(BeginRtBackground), nameof(EndRtBackground), missing);

            // Top-level world draw passes
            PatchZeroArg(harmony, mainType, "DoDraw_Tiles_Solid", InstanceAny, nameof(BeginTilesDraw), nameof(EndTilesDraw), missing);
            PatchZeroArg(harmony, mainType, "DoDraw_Tiles_NonSolid", InstanceAny, nameof(BeginTilesDraw), nameof(EndTilesDraw), missing);
            PatchZeroArg(harmony, mainType, "DoDraw_WallsAndBlacks", InstanceAny, nameof(BeginWallsDraw), nameof(EndWallsDraw), missing);
            PatchByParamCount(harmony, mainType, "DrawWaters", InstanceAny, 1, nameof(BeginWaterDraw), nameof(EndWaterDraw), missing);
            PatchZeroArg(harmony, waterShaderType, "StepLiquids", InstanceAny, nameof(BeginWaterDraw), nameof(EndWaterDraw), missing);
            PatchByParamCount(harmony, mainType, "DrawBG", InstanceAny, 1, nameof(BeginBackground), nameof(EndBackground), missing);
            PatchZeroArg(harmony, mainType, "DrawBackground", InstanceAny, nameof(BeginBackground), nameof(EndBackground), missing);

            // Entities & particles
            PatchZeroArg(harmony, mainType, "DrawPlayers_BehindNPCs", InstanceAny, nameof(BeginPlayers), nameof(EndPlayers), missing);
            PatchZeroArg(harmony, mainType, "DrawPlayers_AfterProjectiles", InstanceAny, nameof(BeginPlayers), nameof(EndPlayers), missing);
            PatchZeroArg(harmony, mainType, "DoDraw_DrawNPCsBehindTiles", InstanceAny, nameof(BeginNpcs), nameof(EndNpcs), missing);
            PatchZeroArg(harmony, mainType, "DoDraw_DrawNPCsOverTiles", InstanceAny, nameof(BeginNpcs), nameof(EndNpcs), missing);
            PatchZeroArg(harmony, mainType, "DrawProjectiles", InstanceAny, nameof(BeginProjectiles), nameof(EndProjectiles), missing);
            PatchZeroArg(harmony, mainType, "DrawItems", InstanceAny, nameof(BeginItems), nameof(EndItems), missing);
            PatchZeroArg(harmony, mainType, "DrawDust", InstanceAny, nameof(BeginDust), nameof(EndDust), missing);
            PatchZeroArg(harmony, mainType, "DrawGore", InstanceAny, nameof(BeginGore), nameof(EndGore), missing);
            PatchZeroArg(harmony, mainType, "DrawGoreBehind", InstanceAny, nameof(BeginGore), nameof(EndGore), missing);
            PatchZeroArg(harmony, mainType, "DrawBackGore", InstanceAny, nameof(BeginGore), nameof(EndGore), missing);

            // UI & screen filters
            PatchByParamCount(harmony, mainType, "DrawInterface", InstanceAny, 1, nameof(BeginUi), nameof(EndUi), missing);
            if (!TryPatchByParamCount(harmony, filterMgrType, "EndCapture", InstanceAny, 6, nameof(BeginFilters), nameof(EndFilters)))
            {
                PatchByParamCount(harmony, filterMgrType, "EndCapture", InstanceAny, 3, nameof(BeginFilters), nameof(EndFilters), missing);
            }

            if (missing.Count == 0)
            {
                StubLogger.Info($"FrameProfiler hooks installed ({_patchedCount}/{_totalCandidates} methods bound; CSV='{FrameProfiler.DefaultCsvPath}').");
            }
            else
            {
                StubLogger.Warn($"FrameProfiler hooks installed ({_patchedCount}/{_totalCandidates} methods bound; missing: {string.Join(", ", missing)}).");
            }
        }

        private static void PatchZeroArg(
            Harmony harmony,
            Type targetType,
            string methodName,
            BindingFlags flags,
            string prefixName,
            string finalizerName,
            List<string> missing)
        {
            PatchByParamCount(harmony, targetType, methodName, flags, 0, prefixName, finalizerName, missing);
        }

        private static void PatchByParamCount(
            Harmony harmony,
            Type targetType,
            string methodName,
            BindingFlags flags,
            int paramCount,
            string prefixName,
            string finalizerName,
            List<string> missing)
        {
            _totalCandidates++;
            if (!TryPatchByParamCountCore(harmony, targetType, methodName, flags, paramCount, prefixName, finalizerName))
            {
                missing.Add((targetType != null ? targetType.Name : "?") + "." + methodName);
            }
        }

        private static bool TryPatchByParamCount(
            Harmony harmony,
            Type targetType,
            string methodName,
            BindingFlags flags,
            int paramCount,
            string prefixName,
            string finalizerName)
        {
            _totalCandidates++;
            if (TryPatchByParamCountCore(harmony, targetType, methodName, flags, paramCount, prefixName, finalizerName))
                return true;
            _totalCandidates--;
            return false;
        }

        private static bool TryPatchByParamCountCore(
            Harmony harmony,
            Type targetType,
            string methodName,
            BindingFlags flags,
            int paramCount,
            string prefixName,
            string finalizerName)
        {
            if (targetType == null) return false;

            MethodInfo target = null;
            foreach (MethodInfo m in targetType.GetMethods(flags))
            {
                if (m.Name != methodName) continue;
                try
                {
                    if (m.GetParameters().Length == paramCount)
                    {
                        target = m;
                        break;
                    }
                }
                catch
                {
                }
            }

            if (target == null) return false;

            try
            {
                harmony.Patch(
                    target,
                    prefix: new HarmonyMethod(typeof(FrameProfilerHooks), prefixName),
                    finalizer: new HarmonyMethod(typeof(FrameProfilerHooks), finalizerName));
                _patchedCount++;
                return true;
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"FrameProfiler failed to patch {targetType.Name}.{methodName}: {ex.Message}");
                return false;
            }
        }

        // Dedicated zero-allocation Prefix/Finalizer pairs per ProfilePass bucket
        private static void BeginDoUpdate() => _profiler?.Begin(ProfilePass.DoUpdateInWorld);
        private static Exception EndDoUpdate(Exception __exception) { _profiler?.End(ProfilePass.DoUpdateInWorld); return __exception; }

        private static void BeginLighting() => _profiler?.Begin(ProfilePass.Lighting);
        private static Exception EndLighting(Exception __exception) { _profiler?.End(ProfilePass.Lighting); return __exception; }

        private static void BeginRenderTargets() => _profiler?.Begin(ProfilePass.RenderTargets);
        private static Exception EndRenderTargets(Exception __exception) { _profiler?.End(ProfilePass.RenderTargets); return __exception; }

        private static void BeginRtTiles() => _profiler?.Begin(ProfilePass.RtTiles);
        private static Exception EndRtTiles(Exception __exception) { _profiler?.End(ProfilePass.RtTiles); return __exception; }

        private static void BeginRtWalls() => _profiler?.Begin(ProfilePass.RtWalls);
        private static Exception EndRtWalls(Exception __exception) { _profiler?.End(ProfilePass.RtWalls); return __exception; }

        private static void BeginRtWater() => _profiler?.Begin(ProfilePass.RtWater);
        private static Exception EndRtWater(Exception __exception) { _profiler?.End(ProfilePass.RtWater); return __exception; }

        private static void BeginRtBackground() => _profiler?.Begin(ProfilePass.RtBackground);
        private static Exception EndRtBackground(Exception __exception) { _profiler?.End(ProfilePass.RtBackground); return __exception; }

        private static void BeginTilesDraw() => _profiler?.Begin(ProfilePass.TilesDraw);
        private static Exception EndTilesDraw(Exception __exception) { _profiler?.End(ProfilePass.TilesDraw); return __exception; }

        private static void BeginWallsDraw() => _profiler?.Begin(ProfilePass.WallsDraw);
        private static Exception EndWallsDraw(Exception __exception) { _profiler?.End(ProfilePass.WallsDraw); return __exception; }

        private static void BeginWaterDraw() => _profiler?.Begin(ProfilePass.WaterDraw);
        private static Exception EndWaterDraw(Exception __exception) { _profiler?.End(ProfilePass.WaterDraw); return __exception; }

        private static void BeginBackground() => _profiler?.Begin(ProfilePass.Background);
        private static Exception EndBackground(Exception __exception) { _profiler?.End(ProfilePass.Background); return __exception; }

        private static void BeginPlayers() => _profiler?.Begin(ProfilePass.Players);
        private static Exception EndPlayers(Exception __exception) { _profiler?.End(ProfilePass.Players); return __exception; }

        private static void BeginNpcs() => _profiler?.Begin(ProfilePass.Npcs);
        private static Exception EndNpcs(Exception __exception) { _profiler?.End(ProfilePass.Npcs); return __exception; }

        private static void BeginProjectiles() => _profiler?.Begin(ProfilePass.Projectiles);
        private static Exception EndProjectiles(Exception __exception) { _profiler?.End(ProfilePass.Projectiles); return __exception; }

        private static void BeginItems() => _profiler?.Begin(ProfilePass.Items);
        private static Exception EndItems(Exception __exception) { _profiler?.End(ProfilePass.Items); return __exception; }

        private static void BeginDust() => _profiler?.Begin(ProfilePass.Dust);
        private static Exception EndDust(Exception __exception) { _profiler?.End(ProfilePass.Dust); return __exception; }

        private static void BeginGore() => _profiler?.Begin(ProfilePass.Gore);
        private static Exception EndGore(Exception __exception) { _profiler?.End(ProfilePass.Gore); return __exception; }

        private static void BeginUi() => _profiler?.Begin(ProfilePass.Ui);
        private static Exception EndUi(Exception __exception) { _profiler?.End(ProfilePass.Ui); return __exception; }

        private static void BeginFilters() => _profiler?.Begin(ProfilePass.Filters);
        private static Exception EndFilters(Exception __exception) { _profiler?.End(ProfilePass.Filters); return __exception; }
    }
}
