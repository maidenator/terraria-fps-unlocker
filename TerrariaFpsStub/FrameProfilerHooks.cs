using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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
        private static Func<int> _getRenderCount;
        private static Func<bool> _getRenderNow, _tileOffscreen, _tile2Offscreen;
        private static int _renderTargetDepth;
        private static bool _tileWasOffscreen, _tile2WasOffscreen, _tileContextAvailable;
        private static TileRedrawReason _scheduledReason;
        private static RuntimeSettings _settings;

        public static bool IsInstalled => _installAttempted;
        public static int PatchedCount => _patchedCount;

        public static void EnsureInstalled(Harmony harmony, Assembly terrariaAssembly, FrameProfiler profiler, RuntimeSettings settings)
        {
            if (_installAttempted || harmony == null || terrariaAssembly == null || profiler == null)
                return;

            _installAttempted = true;
            _profiler = profiler;
            _settings = settings;
            _patchedCount = 0;
            _totalCandidates = 0;

            var missing = new List<string>();
            const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            Type mainType = terrariaAssembly.GetType("Terraria.Main", throwOnError: false);
            Type lightingType = terrariaAssembly.GetType("Terraria.Lighting", throwOnError: false);
            Type waterShaderType = terrariaAssembly.GetType("Terraria.GameContent.Shaders.WaterShaderData", throwOnError: false);
            Type filterMgrType = terrariaAssembly.GetType("Terraria.Graphics.Effects.FilterManager", throwOnError: false);
            Type tileDrawingType = terrariaAssembly.GetType("Terraria.GameContent.Drawing.TileDrawing", false);
            Type drawingBaseType = terrariaAssembly.GetType("Terraria.GameContent.Drawing.TileDrawingBase", false);
            Type wallDrawingType = terrariaAssembly.GetType("Terraria.GameContent.Drawing.WallDrawing", false);
            _getRenderCount = BindField<int>(mainType, "renderCount");
            _getRenderNow = BindField<bool>(mainType, "renderNow");
            _tileOffscreen = BindOffscreen(mainType, "tileTarget");
            _tile2Offscreen = BindOffscreen(mainType, "tile2Target");
            if (_getRenderCount == null || _getRenderNow == null || _tileOffscreen == null || _tile2Offscreen == null)
                missing.Add("tile redraw context (unknown reasons will be recorded)");

            // Logic tick (60 Hz in-world)
            PatchZeroArg(harmony, mainType, "DoUpdateInWorld", InstanceAny, nameof(BeginDoUpdate), nameof(EndDoUpdate), missing);
            InstallUpdateSubPassHooks(harmony, mainType, tileDrawingType, wallDrawingType);
            InstallProjectileTypeProfiler(harmony, terrariaAssembly);
            InstallTilesDrawSubPassHooks(harmony, mainType, tileDrawingType);

            // Lighting
            PatchByParamCount(harmony, lightingType, "LightTiles", StaticAny, 1, nameof(BeginLighting), nameof(EndLighting), missing);

            // RenderToTargets + sub-passes
            PatchZeroArg(harmony, mainType, "RenderToTargets", InstanceAny, nameof(BeginRenderTargets), nameof(EndRenderTargets), missing);
            PatchZeroArg(harmony, mainType, "RenderTiles", InstanceAny, nameof(BeginRtTiles), nameof(EndRtTiles), missing);
            PatchZeroArg(harmony, mainType, "RenderTiles2", InstanceAny, nameof(BeginRtTiles2), nameof(EndRtTiles2), missing);
            PatchZeroArg(harmony, mainType, "RenderWalls", InstanceAny, nameof(BeginRtWalls), nameof(EndRtWalls), missing);
            PatchZeroArg(harmony, mainType, "RenderWallsAndBlacks", InstanceAny, nameof(BeginRtWalls), nameof(EndRtWalls), missing);
            PatchZeroArg(harmony, mainType, "RenderWater", InstanceAny, nameof(BeginRtWater), nameof(EndRtWater), missing);
            PatchZeroArg(harmony, mainType, "RenderBackgroundWater", InstanceAny, nameof(BeginRtWater), nameof(EndRtWater), missing);
            PatchZeroArg(harmony, mainType, "RenderBackground", InstanceAny, nameof(BeginRtBackground), nameof(EndRtBackground), missing);
            PatchZeroArg(harmony, mainType, "RenderBlacks", InstanceAny, nameof(BeginRtBackground), nameof(EndRtBackground), missing);

            // Time whole loops / batch boundaries, never each tile or lighting lookup.
            PatchByParamCount(harmony, tileDrawingType, "Draw", InstanceAny, 3, nameof(BeginTileCore), nameof(EndDetail), missing);
            PatchZeroArg(harmony, wallDrawingType, "DrawWalls", InstanceAny, nameof(BeginWallCore), nameof(EndDetail), missing);
            PatchZeroArg(harmony, drawingBaseType, "End", InstanceAny, nameof(BeginBatchFlush), nameof(EndDetail), missing);
            PatchZeroArg(harmony, drawingBaseType, "RestartLayeredBatch", InstanceAny, nameof(BeginBatchFlush), nameof(EndDetail), missing);
            PatchZeroArg(harmony, drawingBaseType, "RestartSpriteBatch", InstanceAny, nameof(BeginBatchFlush), nameof(EndDetail), missing);
            PatchByParamCount(harmony, tileDrawingType, "PrepareForAreaDrawing", InstanceAny, 5, nameof(BeginPrepare), nameof(EndDetail), missing);
            PatchZeroArg(harmony, mainType, "RenderBlacks", InstanceAny, nameof(BeginBlacks), nameof(EndDetail), missing);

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
                if (_settings != null) _settings.HookStatus = "Active (degraded: profiler hooks/context incomplete)";
                StubLogger.Warn($"FrameProfiler hooks installed ({_patchedCount}/{_totalCandidates} methods bound; missing: {string.Join(", ", missing)}).");
            }
            if (!SolidTileSampler.Install(harmony, terrariaAssembly, profiler) && _settings != null)
                _settings.HookStatus = "Active (degraded: solid tile sampling unavailable)";
            GroupedDrawHooks.Install(harmony, terrariaAssembly, profiler, settings);
        }

        private static Func<T> BindField<T>(Type mainType, string name)
        {
            var field = mainType?.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            return field != null && field.FieldType == typeof(T) ? TerrariaHooks.BuildStaticFieldGetter<T>(field) : null;
        }

        private static Func<bool> BindOffscreen(Type mainType, string name)
        {
            try
            {
                var field = mainType?.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var getter = field?.FieldType.GetProperty("IsPartiallyOffscreen")?.GetGetMethod();
                if (getter == null || getter.ReturnType != typeof(bool)) return null;
                var method = new DynamicMethod("ProfileOffscreen_" + name, typeof(bool), Type.EmptyTypes, mainType.Module, true);
                var il = method.GetILGenerator();
                var present = il.DefineLabel();
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brtrue_S, present);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(present);
                il.Emit(OpCodes.Callvirt, getter);
                il.Emit(OpCodes.Ret);
                return (Func<bool>)method.CreateDelegate(typeof(Func<bool>));
            }
            catch { return null; }
        }

        private static void CaptureTileContext()
        {
            if (_profiler == null || !_profiler.Enabled) return;
            _tileContextAvailable = false;
            if (_getRenderNow == null || _getRenderCount == null || _tileOffscreen == null || _tile2Offscreen == null) return;
            try
            {
                _scheduledReason = _getRenderNow() ? TileRedrawReason.Forced :
                    _getRenderCount() == 3 ? TileRedrawReason.Scheduled : 0;
                // UpdateContent changes the target position BEFORE invoking RenderTiles.
                // Sample coverage here, while the old target position is still intact.
                _tileWasOffscreen = _tileOffscreen();
                _tile2WasOffscreen = _tile2Offscreen();
                _tileContextAvailable = true;
            }
            catch (Exception ex)
            {
                _getRenderCount = null; // Stop retrying a failed getter on every frame.
                if (_settings != null) _settings.HookStatus = "Active (degraded: profiler tile redraw context unavailable)";
                StubLogger.Warn("FrameProfiler tile redraw context degraded: " + ex.Message);
            }
        }

        private static void RecordTileReason(bool wasOffscreen)
        {
            if (_profiler == null || !_profiler.Enabled) return;
            TileRedrawReason reason = _tileContextAvailable && _renderTargetDepth > 0 ? _scheduledReason : TileRedrawReason.Unknown;
            if (reason == 0 && RenderTargetPacerHooks.IsScheduledTileExecution) reason = TileRedrawReason.Scheduled;
            if (_tileContextAvailable && _renderTargetDepth > 0 && wasOffscreen) reason |= TileRedrawReason.Offscreen;
            if (reason == 0) reason = TileRedrawReason.Unknown;
            _profiler.RecordTileRedraw(reason);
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
        private static Exception EndDoUpdate(Exception __exception)
        {
            if (_profiler != null && _profiler.Enabled)
            {
                _profiler.End(ProfilePass.DoUpdateInWorld);
                FlushUpdateSubPasses();
            }
            return __exception;
        }

        private static void BeginLighting() => _profiler?.Begin(ProfilePass.Lighting);
        private static Exception EndLighting(Exception __exception) { _profiler?.End(ProfilePass.Lighting); return __exception; }

        private static void BeginRenderTargets()
        {
            if (_profiler == null || !_profiler.Enabled) return;
            if (_renderTargetDepth++ == 0) CaptureTileContext();
            _profiler.Begin(ProfilePass.RenderTargets);
        }
        private static Exception EndRenderTargets(Exception __exception)
        {
            _profiler?.End(ProfilePass.RenderTargets);
            if (_renderTargetDepth > 0) _renderTargetDepth--;
            return __exception;
        }

        private static void BeginRtTiles()
        {
            RecordTileReason(_tileWasOffscreen);
            _profiler?.Begin(ProfilePass.RtTiles);
            _profiler?.Begin(ProfilePass.RtSolidTiles);
            SolidTileSampler.EnterSolid();
        }
        private static void BeginRtTiles2()
        {
            RecordTileReason(_tile2WasOffscreen);
            _profiler?.Begin(ProfilePass.RtTiles);
            _profiler?.Begin(ProfilePass.RtNonSolidTiles);
        }
        private static Exception EndRtTiles(Exception __exception)
        { SolidTileSampler.LeaveSolid(); _profiler?.End(ProfilePass.RtSolidTiles); _profiler?.End(ProfilePass.RtTiles); return __exception; }
        private static Exception EndRtTiles2(Exception __exception)
        { _profiler?.End(ProfilePass.RtNonSolidTiles); _profiler?.End(ProfilePass.RtTiles); return __exception; }

        private static void BeginDetail(ProfilePass pass, out ProfilePass state)
        {
            state = _profiler != null && _profiler.Enabled ? pass : ProfilePass.Count;
            if (state != ProfilePass.Count) _profiler.Begin(state);
        }
        private static void BeginTileCore(out ProfilePass __state) => BeginDetail(
            _profiler != null && _profiler.IsPassActive(ProfilePass.RtTiles) ? ProfilePass.TileDrawCore : ProfilePass.Count, out __state);
        private static void BeginWallCore(out ProfilePass __state) => BeginDetail(
            _profiler != null && _profiler.IsPassActive(ProfilePass.RtWalls) ? ProfilePass.WallDrawCore : ProfilePass.Count, out __state);
        private static void BeginBatchFlush(out ProfilePass __state)
        {
            ProfilePass pass = ProfilePass.Count;
            if (_profiler != null && _profiler.IsPassActive(ProfilePass.RtTiles)) pass = ProfilePass.TileFlush;
            else if (_profiler != null && _profiler.IsPassActive(ProfilePass.RtWalls) && !_profiler.IsPassActive(ProfilePass.RtBlacks)) pass = ProfilePass.WallFlush;
            BeginDetail(pass, out __state);
        }
        private static void BeginPrepare(out ProfilePass __state) => BeginDetail(ProfilePass.TilePrepare, out __state);
        private static void BeginBlacks(out ProfilePass __state) => BeginDetail(
            _profiler != null && _profiler.IsPassActive(ProfilePass.RenderTargets) ? ProfilePass.RtBlacks : ProfilePass.Count, out __state);
        private static Exception EndDetail(Exception __exception, ProfilePass __state)
        {
            if (__state != ProfilePass.Count) _profiler?.End(__state);
            return __exception;
        }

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

        // --- Zero-allocation DoUpdateInWorld sub-pass profiler ---
        private const int UpdPassCount = 14;
        private static readonly string[] UpdPassNames =
        {
            "Players", "NPCs", "Projs", "Dust", "Gores", "Items",
            "SpawnNPCs", "WorldGen", "Time", "Text", "Net", "Particles",
            "TileDraw", "WallDraw"
        };
        private static readonly long[] _updStart = new long[UpdPassCount];
        private static readonly long[] _updTotal = new long[UpdPassCount];
        private static readonly long[] _updMax = new long[UpdPassCount];
        private static readonly int[] _updCalls = new int[UpdPassCount];
        private static int _updTickWindow;
        private static readonly System.Text.StringBuilder _updSb = new System.Text.StringBuilder(256);

        private static void InstallUpdateSubPassHooks(Harmony harmony, Type mainType, Type tileDrawingType, Type wallDrawingType)
        {
            const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            TryPatchUpd(harmony, mainType, "UpdateWorld_Players", InstAny, nameof(BeginUpd0), nameof(EndUpd0));
            TryPatchUpd(harmony, mainType, "UpdateWorld_NPCs", InstAny, nameof(BeginUpd1), nameof(EndUpd1));
            TryPatchUpd(harmony, mainType, "UpdateWorld_Projectiles", InstAny, nameof(BeginUpd2), nameof(EndUpd2));
            TryPatchUpd(harmony, mainType, "UpdateWorld_Dust", InstAny, nameof(BeginUpd3), nameof(EndUpd3));
            TryPatchUpd(harmony, mainType, "UpdateWorld_Gores", InstAny, nameof(BeginUpd4), nameof(EndUpd4));
            TryPatchUpd(harmony, mainType, "UpdateWorld_Items", InstAny, nameof(BeginUpd5), nameof(EndUpd5));
            TryPatchUpd(harmony, mainType, "UpdateWorld_SpawnNPCs", InstAny, nameof(BeginUpd6), nameof(EndUpd6));
            TryPatchUpd(harmony, mainType, "UpdateWorld_WorldGenAndInvasion", InstAny, nameof(BeginUpd7), nameof(EndUpd7));
            TryPatchUpd(harmony, mainType, "UpdateWorld_Time", InstAny, nameof(BeginUpd8), nameof(EndUpd8));
            TryPatchUpd(harmony, mainType, "UpdateWorld_FloatingText", InstAny, nameof(BeginUpd9), nameof(EndUpd9));
            TryPatchUpd(harmony, mainType, "UpdateWorld_ServerOrClient", InstAny, nameof(BeginUpd10), nameof(EndUpd10));
            TryPatchUpd(harmony, mainType, "UpdateParticleSystems_World", InstAny, nameof(BeginUpd11), nameof(EndUpd11));
            TryPatchUpd(harmony, tileDrawingType, "Update", InstAny, nameof(BeginUpd12), nameof(EndUpd12));
            TryPatchUpd(harmony, wallDrawingType, "Update", InstAny, nameof(BeginUpd13), nameof(EndUpd13));
        }

        private static void TryPatchUpd(Harmony harmony, Type type, string name, BindingFlags flags, string pre, string fin)
        {
            try
            {
                MethodInfo m = type?.GetMethod(name, flags, null, Type.EmptyTypes, null);
                if (m == null) return;
                harmony.Patch(
                    m,
                    prefix: new HarmonyMethod(typeof(FrameProfilerHooks), pre),
                    finalizer: new HarmonyMethod(typeof(FrameProfilerHooks), fin));
            }
            catch { }
        }

        private static void BeginUpd(int idx)
        {
            if (_profiler != null && _profiler.Enabled)
                _updStart[idx] = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        private static Exception EndUpd(int idx, Exception ex)
        {
            if (_profiler != null && _profiler.Enabled)
            {
                long start = _updStart[idx];
                if (start != 0)
                {
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                    _updStart[idx] = 0;
                    _updTotal[idx] += dt;
                    if (dt > _updMax[idx]) _updMax[idx] = dt;
                    _updCalls[idx]++;
                }
            }
            return ex;
        }

        private static void FlushUpdateSubPasses()
        {
            if (++_updTickWindow < 180) return;
            int ticks = _updTickWindow;
            _updTickWindow = 0;

            double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double totalSumMs = 0.0;
            _updSb.Clear();
            _updSb.Append("Prof.Update(ms/tick|max/n):");
            for (int i = 0; i < UpdPassCount; i++)
            {
                int n = _updCalls[i];
                if (n > 0)
                {
                    double avg = (_updTotal[i] * ticksToMs) / ticks;
                    double max = _updMax[i] * ticksToMs;
                    totalSumMs += avg;
                    _updSb.Append(' ').Append(UpdPassNames[i]).Append('=')
                          .Append(avg.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('(')
                          .Append(max.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('/')
                          .Append(n).Append(')');
                }
                _updTotal[i] = 0;
                _updMax[i] = 0;
                _updCalls[i] = 0;
                _updStart[i] = 0;
            }
            _updSb.Append(" Sum=").Append(totalSumMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append("ms/tick");
            StubLogger.Info(_updSb.ToString());
            FlushProjectileTypes(ticks, ticksToMs);
            FlushTilesDrawSubPasses(ticksToMs);
        }

        // --- Zero-allocation TilesDraw / PostDrawTiles sub-pass profiler ---
        private const int TdPassCount = 7;
        private static readonly string[] TdPassNames =
        {
            "SolidPass", "NonSolidPass", "PostDraw", "DrawTrees", "DrawGrass", "DrawVines", "DrawMulti"
        };
        private static readonly long[] _tdStart = new long[TdPassCount];
        private static readonly long[] _tdTotal = new long[TdPassCount];
        private static readonly long[] _tdMax = new long[TdPassCount];
        private static readonly int[] _tdCalls = new int[TdPassCount];

        private static void InstallTilesDrawSubPassHooks(Harmony harmony, Type mainType, Type tdType)
        {
            const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            TryPatchTd(harmony, mainType, "DoDraw_Tiles_Solid", InstAny, 0, nameof(BeginTd0), nameof(EndTd0));
            TryPatchTd(harmony, mainType, "DoDraw_Tiles_NonSolid", InstAny, 0, nameof(BeginTd1), nameof(EndTd1));
            TryPatchTd(harmony, tdType, "PostDrawTiles", InstAny, 1, nameof(BeginTd2), nameof(EndTd2));
            TryPatchTd(harmony, tdType, "DrawTrees", InstAny, 0, nameof(BeginTd3), nameof(EndTd3));
            TryPatchTd(harmony, tdType, "DrawGrass", InstAny, 0, nameof(BeginTd4), nameof(EndTd4));
            TryPatchTd(harmony, tdType, "DrawAnyDirectionalGrass", InstAny, 0, nameof(BeginTd4), nameof(EndTd4));
            TryPatchTd(harmony, tdType, "DrawVines", InstAny, 0, nameof(BeginTd5), nameof(EndTd5));
            TryPatchTd(harmony, tdType, "DrawReverseVines", InstAny, 0, nameof(BeginTd5), nameof(EndTd5));
            TryPatchTd(harmony, tdType, "DrawMultiTileVines", InstAny, 0, nameof(BeginTd6), nameof(EndTd6));
            TryPatchTd(harmony, tdType, "DrawMultiTileGrass", InstAny, 0, nameof(BeginTd6), nameof(EndTd6));
        }

        private static void TryPatchTd(Harmony harmony, Type type, string name, BindingFlags flags, int paramCount, string pre, string fin)
        {
            if (type == null) return;
            try
            {
                MethodInfo m = null;
                foreach (MethodInfo cand in type.GetMethods(flags))
                {
                    if (cand.Name == name && cand.GetParameters().Length == paramCount) { m = cand; break; }
                }
                if (m == null) return;
                harmony.Patch(
                    m,
                    prefix: new HarmonyMethod(typeof(FrameProfilerHooks), pre),
                    finalizer: new HarmonyMethod(typeof(FrameProfilerHooks), fin));
            }
            catch { }
        }

        private static void BeginTd(int idx)
        {
            if (_profiler != null && _profiler.Enabled)
                _tdStart[idx] = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        private static Exception EndTd(int idx, Exception ex)
        {
            if (_profiler != null && _profiler.Enabled)
            {
                long start = _tdStart[idx];
                if (start != 0)
                {
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                    _tdStart[idx] = 0;
                    _tdTotal[idx] += dt;
                    if (dt > _tdMax[idx]) _tdMax[idx] = dt;
                    _tdCalls[idx]++;
                }
            }
            return ex;
        }

        private static void FlushTilesDrawSubPasses(double ticksToMs)
        {
            int frames = _tdCalls[0];
            if (frames <= 0) frames = _tdCalls[1];
            if (frames <= 0) return;

            _updSb.Clear();
            _updSb.Append("Prof.TilesDraw(ms/f|max/n):");
            for (int i = 0; i < TdPassCount; i++)
            {
                int n = _tdCalls[i];
                if (n > 0)
                {
                    double msPerFrame = (_tdTotal[i] * ticksToMs) / frames;
                    double max = _tdMax[i] * ticksToMs;
                    _updSb.Append(' ').Append(TdPassNames[i]).Append('=')
                          .Append(msPerFrame.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('(')
                          .Append(max.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('/')
                          .Append(n).Append(')');
                }
                _tdTotal[i] = 0;
                _tdMax[i] = 0;
                _tdCalls[i] = 0;
                _tdStart[i] = 0;
            }
            StubLogger.Info(_updSb.ToString());
        }

        private static void BeginTd0() => BeginTd(0); private static Exception EndTd0(Exception __exception) => EndTd(0, __exception);
        private static void BeginTd1() => BeginTd(1); private static Exception EndTd1(Exception __exception) => EndTd(1, __exception);
        private static void BeginTd2() => BeginTd(2); private static Exception EndTd2(Exception __exception) => EndTd(2, __exception);
        private static void BeginTd3() => BeginTd(3); private static Exception EndTd3(Exception __exception) => EndTd(3, __exception);
        private static void BeginTd4() => BeginTd(4); private static Exception EndTd4(Exception __exception) => EndTd(4, __exception);
        private static void BeginTd5() => BeginTd(5); private static Exception EndTd5(Exception __exception) => EndTd(5, __exception);
        private static void BeginTd6() => BeginTd(6); private static Exception EndTd6(Exception __exception) => EndTd(6, __exception);

        // --- Zero-allocation per-type Projectile.Update profiler ---
        private struct ProjTimingState
        {
            public long Start;
            public int Type;
            public bool Active;
        }

        private const int MaxProjTypes = 2048;
        private static readonly long[] _projTypeTicks = new long[MaxProjTypes];
        private static readonly int[] _projTypeCalls = new int[MaxProjTypes];
        private static readonly int[] _projTypeAiStyle = new int[MaxProjTypes];
        private static readonly int[] _projTopTypesScratch = new int[8];
        private static readonly long[] _projTopTicksScratch = new long[8];
        private static Func<object, bool> _projGetActive;
        private static Func<object, int> _projGetType;
        private static Func<object, int> _projGetAiStyle;
        private static bool _projProfilerInstalled;

        private static void InstallProjectileTypeProfiler(Harmony harmony, Assembly terrariaAssembly)
        {
            if (_projProfilerInstalled || harmony == null || terrariaAssembly == null) return;
            try
            {
                const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type projType = terrariaAssembly.GetType("Terraria.Projectile", false);
                MethodInfo updMethod = projType?.GetMethod("Update", InstAny, null, new[] { typeof(int) }, null);
                FieldInfo fActive = projType?.GetField("active", InstAny);
                FieldInfo fType = projType?.GetField("type", InstAny);
                FieldInfo fAi = projType?.GetField("aiStyle", InstAny);
                if (updMethod == null || fActive == null || fType == null || fAi == null) return;

                _projGetActive = BuildObjFieldGetter<bool>(projType, fActive);
                _projGetType = BuildObjFieldGetter<int>(projType, fType);
                _projGetAiStyle = BuildObjFieldGetter<int>(projType, fAi);
                if (_projGetActive == null || _projGetType == null || _projGetAiStyle == null) return;

                harmony.Patch(
                    updMethod,
                    prefix: new HarmonyMethod(typeof(FrameProfilerHooks), nameof(BeginProjUpdate)),
                    finalizer: new HarmonyMethod(typeof(FrameProfilerHooks), nameof(EndProjUpdate)));
                _projProfilerInstalled = true;
                StubLogger.Info("FrameProfiler: installed per-type Projectile.Update(int) profiler.");
            }
            catch (Exception ex)
            {
                StubLogger.Warn("FrameProfiler: Projectile.Update profiler skipped: " + ex.Message);
            }
        }

        private static Func<object, T> BuildObjFieldGetter<T>(Type owner, FieldInfo field)
        {
            var dm = new DynamicMethod("ProfGet_" + owner.Name + "_" + field.Name, typeof(T), new[] { typeof(object) }, owner, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static void BeginProjUpdate(object __instance, out ProjTimingState __state)
        {
            __state = default;
            if (_profiler == null || !_profiler.Enabled || __instance == null || !_projGetActive(__instance))
                return;

            int t = _projGetType(__instance);
            if ((uint)t < MaxProjTypes)
            {
                _projTypeAiStyle[t] = _projGetAiStyle(__instance);
                __state.Start = System.Diagnostics.Stopwatch.GetTimestamp();
                __state.Type = t;
                __state.Active = true;
            }
        }

        private static Exception EndProjUpdate(Exception __exception, ProjTimingState __state)
        {
            if (__state.Active)
            {
                long dt = System.Diagnostics.Stopwatch.GetTimestamp() - __state.Start;
                int type = __state.Type;
                if (dt >= 0 && (uint)type < MaxProjTypes)
                {
                    _projTypeTicks[type] += dt;
                    _projTypeCalls[type]++;
                }
            }
            return __exception;
        }

        private static void FlushProjectileTypes(int ticks, double ticksToMs)
        {
            if (!_projProfilerInstalled) return;

            Array.Clear(_projTopTypesScratch, 0, _projTopTypesScratch.Length);
            Array.Clear(_projTopTicksScratch, 0, _projTopTicksScratch.Length);
            long totalCalls = 0;
            for (int t = 0; t < MaxProjTypes; t++)
            {
                int c = _projTypeCalls[t];
                if (c == 0) continue;
                totalCalls += c;
                long tk = _projTypeTicks[t];
                if (tk > _projTopTicksScratch[7])
                {
                    int pos = 7;
                    while (pos > 0 && tk > _projTopTicksScratch[pos - 1])
                    {
                        _projTopTicksScratch[pos] = _projTopTicksScratch[pos - 1];
                        _projTopTypesScratch[pos] = _projTopTypesScratch[pos - 1];
                        pos--;
                    }
                    _projTopTicksScratch[pos] = tk;
                    _projTopTypesScratch[pos] = t;
                }
            }

            _updSb.Clear();
            _updSb.Append("Prof.ProjTypes(avgMs/tick|n/tick): active/tick=")
                  .Append((totalCalls / (double)ticks).ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
            for (int i = 0; i < 8 && _projTopTicksScratch[i] > 0; i++)
            {
                int t = _projTopTypesScratch[i];
                double msPerTick = (_projTopTicksScratch[i] * ticksToMs) / ticks;
                double callsPerTick = _projTypeCalls[t] / (double)ticks;
                _updSb.Append(" type").Append(t)
                      .Append("(ai=").Append(_projTypeAiStyle[t]).Append(")=")
                      .Append(msPerTick.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
                      .Append("ms(").Append(callsPerTick.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(')');
            }
            StubLogger.Info(_updSb.ToString());

            Array.Clear(_projTypeTicks, 0, MaxProjTypes);
            Array.Clear(_projTypeCalls, 0, MaxProjTypes);
        }

        private static void BeginUpd0() => BeginUpd(0);   private static Exception EndUpd0(Exception __exception) => EndUpd(0, __exception);
        private static void BeginUpd1() => BeginUpd(1);   private static Exception EndUpd1(Exception __exception) => EndUpd(1, __exception);
        private static void BeginUpd2() => BeginUpd(2);   private static Exception EndUpd2(Exception __exception) => EndUpd(2, __exception);
        private static void BeginUpd3() => BeginUpd(3);   private static Exception EndUpd3(Exception __exception) => EndUpd(3, __exception);
        private static void BeginUpd4() => BeginUpd(4);   private static Exception EndUpd4(Exception __exception) => EndUpd(4, __exception);
        private static void BeginUpd5() => BeginUpd(5);   private static Exception EndUpd5(Exception __exception) => EndUpd(5, __exception);
        private static void BeginUpd6() => BeginUpd(6);   private static Exception EndUpd6(Exception __exception) => EndUpd(6, __exception);
        private static void BeginUpd7() => BeginUpd(7);   private static Exception EndUpd7(Exception __exception) => EndUpd(7, __exception);
        private static void BeginUpd8() => BeginUpd(8);   private static Exception EndUpd8(Exception __exception) => EndUpd(8, __exception);
        private static void BeginUpd9() => BeginUpd(9);   private static Exception EndUpd9(Exception __exception) => EndUpd(9, __exception);
        private static void BeginUpd10() => BeginUpd(10); private static Exception EndUpd10(Exception __exception) => EndUpd(10, __exception);
        private static void BeginUpd11() => BeginUpd(11); private static Exception EndUpd11(Exception __exception) => EndUpd(11, __exception);
        private static void BeginUpd12() => BeginUpd(12); private static Exception EndUpd12(Exception __exception) => EndUpd(12, __exception);
        private static void BeginUpd13() => BeginUpd(13); private static Exception EndUpd13(Exception __exception) => EndUpd(13, __exception);
    }
}
