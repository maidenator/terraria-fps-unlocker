using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Eliminates redundant fullscreen RenderTarget2D switches, clears, and blits in Main.DoDraw,
    /// FilterManager.EndCapture, and HorizonHelper.UpdateSunVisibility:
    /// 1. Underground/Cavern/Hell: skips skyTarget + screenTarget + screenTargetSwap + HorizonHelper
    ///    capture when ForegroundSunlightEffects is on but no surface sky or screen filter is active.
    /// 2. Surface (0 active filters): composites skyTarget + screenTarget directly to the backbuffer
    ///    in FilterManager.EndCapture, bypassing the redundant screenTargetSwap fullscreen copy.
    /// 3. Surface: throttles HorizonHelper.UpdateSunVisibility (1x1 sun-occlusion downsample) to 30 Hz.
    /// </summary>
    internal static class ScreenPassOptimizationHooks
    {
        private static readonly ScreenPassPolicy _policy = new ScreenPassPolicy(Stopwatch.Frequency);

        private static bool _installed;
        private static bool _sunlightGatePatched;
        private static bool _endCaptureBypassPatched;
        private static bool _horizonThrottlePatched;
        private static bool _endCaptureFaulted;
        private static bool _horizonFaulted;

        // Compiled hot-path getters / helpers
        private static Func<bool> _getForegroundSunlightEffects;
        private static Func<bool> _getGameMenu;
        private static Func<bool> _getShouldDrawSurfaceBackground;

        // EndCapture fast-path delegates
        private static Func<object, bool> _getCaptureThisFrame;
        private static Action<object, bool> _setCaptureThisFrame;
        private static Func<object, int> _getActiveFilterCount;
        private static Func<float> _getLocalPlayerGravDir;
        private static Func<int> _getGameViewEffects;
        private static Func<object> _getSkyTarget;
        private static Action<object, object> _directCompositeToBackbuffer;

        // HorizonHelper throttle delegates
        private static Func<object, bool> _getTargetUpToDate;
        private static Func<object, bool> _getHorizonTargetsValid;
        private static Func<object, bool> _getDebugSunVisibility;

        internal static void Reset() => _policy.Reset();

        public static bool Installed => _installed;
        public static bool SunlightGatePatched => _sunlightGatePatched;
        public static bool EndCaptureBypassPatched => _endCaptureBypassPatched;
        public static bool HorizonThrottlePatched => _horizonThrottlePatched;

        public static void Install(Harmony harmony, Assembly terrariaAssembly)
        {
            if (_installed || harmony == null || terrariaAssembly == null) return;

            try
            {
                const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type mainType = terrariaAssembly.GetType("Terraria.Main", throwOnError: false);
                Type filterManagerType = terrariaAssembly.GetType("Terraria.Graphics.Effects.FilterManager", throwOnError: false);
                Type horizonHelperType = terrariaAssembly.GetType("Terraria.GameContent.Drawing.HorizonHelper", throwOnError: false);

                if (mainType == null)
                {
                    StubLogger.Warn("ScreenPassOpt: Terraria.Main not found; skipped.");
                    return;
                }

                // Bind shared Main static bool getters
                FieldInfo fgSunField = mainType.GetField("ForegroundSunlightEffects", StaticAny);
                FieldInfo gameMenuField = mainType.GetField("gameMenu", StaticAny);
                MethodInfo surfaceBgGetter =
                    mainType.GetProperty("ShouldDrawSurfaceBackground", StaticAny)?.GetGetMethod(nonPublic: true)
                    ?? mainType.GetMethod("ShouldDrawSurfaceBackground", StaticAny, null, Type.EmptyTypes, null);

                if (fgSunField != null) _getForegroundSunlightEffects = BuildStaticFieldGetter<bool>(fgSunField);
                if (gameMenuField != null) _getGameMenu = BuildStaticFieldGetter<bool>(gameMenuField);
                if (surfaceBgGetter != null) _getShouldDrawSurfaceBackground = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), surfaceBgGetter);

                // 1. Gate Main.ForegroundSunlightEffects in Main.DoDraw so Underground/Hell don't capture
                if (_getForegroundSunlightEffects != null && _getGameMenu != null && _getShouldDrawSurfaceBackground != null)
                {
                    MethodInfo doDraw = FindDoDraw(mainType, InstAny);
                    if (doDraw != null)
                    {
                        _sunlightGatePatched = false;
                        harmony.Patch(
                            doDraw,
                            transpiler: new HarmonyMethod(typeof(ScreenPassOptimizationHooks), nameof(DoDrawSunlightGateTranspiler)));
                    }
                }

                // 2. Direct backbuffer composite in FilterManager.EndCapture when 0 filters are active
                if (filterManagerType != null)
                {
                    InstallEndCaptureBypass(harmony, mainType, filterManagerType, StaticAny, InstAny);
                }

                // 3. Throttle HorizonHelper.UpdateSunVisibility to 30 Hz
                if (horizonHelperType != null && _getForegroundSunlightEffects != null)
                {
                    InstallHorizonThrottle(harmony, horizonHelperType, InstAny);
                }

                _installed = _sunlightGatePatched || _endCaptureBypassPatched || _horizonThrottlePatched;
                StubLogger.Info(
                    $"ScreenPassOpt: installed (sunlightGate={_sunlightGatePatched}, " +
                    $"endCaptureBypass={_endCaptureBypassPatched}, horizonThrottle={_horizonThrottlePatched}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"ScreenPassOpt: failed to install ({ex.Message}).");
            }
        }

        private static MethodInfo FindDoDraw(Type mainType, BindingFlags flags)
        {
            foreach (MethodInfo m in mainType.GetMethods(flags))
            {
                if (m.Name == "DoDraw" && m.GetParameters().Length == 1)
                    return m;
            }
            return null;
        }

        /// <summary>
        /// Replaces the `ldsfld Main.ForegroundSunlightEffects` right after `FilterManager.CanCapture()`
        /// in Main.DoDraw with a call to ShouldCaptureForSunlight().
        /// </summary>
        private static IEnumerable<CodeInstruction> DoDrawSunlightGateTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo helper = typeof(ScreenPassOptimizationHooks).GetMethod(
                nameof(ShouldCaptureForSunlight), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            for (int i = 0; i < code.Count - 2; i++)
            {
                if ((code[i].opcode == OpCodes.Callvirt || code[i].opcode == OpCodes.Call) &&
                    code[i].operand is MethodInfo mi &&
                    mi.Name == "CanCapture" &&
                    mi.DeclaringType != null &&
                    mi.DeclaringType.Name == "FilterManager")
                {
                    // Search the next few instructions for ldsfld Main.ForegroundSunlightEffects
                    int searchEnd = Math.Min(code.Count, i + 6);
                    for (int j = i + 1; j < searchEnd; j++)
                    {
                        if (code[j].opcode == OpCodes.Ldsfld &&
                            code[j].operand is FieldInfo fi &&
                            fi.Name == "ForegroundSunlightEffects")
                        {
                            code[j].opcode = OpCodes.Call;
                            code[j].operand = helper;
                            _sunlightGatePatched = true;
                            return code;
                        }
                    }
                }
            }

            StubLogger.Warn("ScreenPassOpt: Main.DoDraw CanCapture/ForegroundSunlightEffects pattern not found; leaving vanilla.");
            return code;
        }

        private static bool ShouldCaptureForSunlight()
        {
            if (GraphicsDeviceHooks.Recovery.IsRecovering)
                return _getForegroundSunlightEffects();
            return ScreenPassPolicy.ShouldCaptureForSunlight(
                _getForegroundSunlightEffects(),
                _getGameMenu(),
                _getShouldDrawSurfaceBackground());
        }

        private static void InstallEndCaptureBypass(
            Harmony harmony,
            Type mainType,
            Type filterManagerType,
            BindingFlags staticAny,
            BindingFlags instAny)
        {
            MethodInfo endCapture6 = null;
            foreach (MethodInfo m in filterManagerType.GetMethods(instAny | BindingFlags.DeclaredOnly))
            {
                if (m.Name == "EndCapture" && m.GetParameters().Length == 6)
                {
                    endCapture6 = m;
                    break;
                }
            }
            if (endCapture6 == null) return;

            FieldInfo captureThisFrameField = filterManagerType.GetField("_captureThisFrame", instAny);
            FieldInfo activeFiltersField = filterManagerType.GetField("_activeFilters", instAny);
            FieldInfo mainInstanceField = mainType.GetField("instance", staticAny);
            FieldInfo spriteBatchField = mainType.GetField("spriteBatch", staticAny);
            FieldInfo skyTargetField = mainType.GetField("skyTarget", staticAny);
            FieldInfo playerField = mainType.GetField("player", staticAny);
            FieldInfo myPlayerField = mainType.GetField("myPlayer", staticAny);
            FieldInfo gameViewMatrixField = mainType.GetField("GameViewMatrix", staticAny);

            if (captureThisFrameField == null || activeFiltersField == null ||
                mainInstanceField == null || spriteBatchField == null || skyTargetField == null ||
                playerField == null || myPlayerField == null || gameViewMatrixField == null)
            {
                StubLogger.Warn("ScreenPassOpt: EndCapture required fields missing; skipping swap bypass.");
                return;
            }

            PropertyInfo activeFiltersCountProp = activeFiltersField.FieldType.GetProperty("Count", instAny);
            MethodInfo activeFiltersCountGet = activeFiltersCountProp?.GetGetMethod(nonPublic: true);
            FieldInfo gravDirField = playerField.FieldType.GetElementType()?.GetField("gravDir", instAny);
            PropertyInfo viewEffectsProp = gameViewMatrixField.FieldType.GetProperty("Effects", instAny);
            MethodInfo viewEffectsGet = viewEffectsProp?.GetGetMethod(nonPublic: true);

            if (activeFiltersCountGet == null || gravDirField == null || viewEffectsGet == null)
            {
                StubLogger.Warn("ScreenPassOpt: EndCapture helper properties missing; skipping swap bypass.");
                return;
            }

            Action<object, object> composite = BuildDirectCompositeDelegate(
                mainType, mainInstanceField, spriteBatchField, skyTargetField, instAny, staticAny);
            if (composite == null)
            {
                StubLogger.Warn("ScreenPassOpt: could not compile direct composite delegate; skipping swap bypass.");
                return;
            }

            _getCaptureThisFrame = BuildInstanceFieldGetter<bool>(captureThisFrameField);
            _setCaptureThisFrame = BuildInstanceFieldSetter<bool>(captureThisFrameField);
            _getActiveFilterCount = BuildCollectionCountGetter(activeFiltersField, activeFiltersCountGet);
            _getLocalPlayerGravDir = BuildLocalPlayerGravDirGetter(playerField, myPlayerField, gravDirField);
            _getGameViewEffects = BuildGameViewEffectsGetter(gameViewMatrixField, viewEffectsGet);
            _getSkyTarget = BuildStaticFieldGetter<object>(skyTargetField);
            _directCompositeToBackbuffer = composite;
            _endCaptureFaulted = false;

            harmony.Patch(
                endCapture6,
                prefix: new HarmonyMethod(typeof(ScreenPassOptimizationHooks), nameof(EndCapturePrefix)));
            _endCaptureBypassPatched = true;
        }

        private static bool EndCapturePrefix(object __instance, object __0, object __1)
        {
            if (_endCaptureFaulted || GraphicsDeviceHooks.Recovery.IsRecovering) return true;

            try
            {
                object finalTexture = __0;
                object screenTarget1 = __1;
                bool captureThisFrame = _getCaptureThisFrame(__instance);
                int activeCount = _getActiveFilterCount(__instance);
                float gravDir = _getLocalPlayerGravDir();
                int viewEffects = _getGameViewEffects();
                object skyTarget = _getSkyTarget();

                if (!ScreenPassPolicy.CanBypassSwapTarget(
                        captureThisFrame,
                        isBackbufferTarget: finalTexture == null,
                        activeFilterCount: activeCount,
                        gravDir: gravDir,
                        viewEffects: viewEffects,
                        hasSkyTarget: skyTarget != null,
                        hasScreenTarget: screenTarget1 != null))
                {
                    return true;
                }

                _directCompositeToBackbuffer(skyTarget, screenTarget1);
                _setCaptureThisFrame(__instance, false);
                return false;
            }
            catch (Exception ex)
            {
                _endCaptureFaulted = true;
                StubLogger.Warn($"ScreenPassOpt: EndCapture bypass disabled after runtime error ({ex.Message}).");
                return true;
            }
        }

        private static void InstallHorizonThrottle(Harmony harmony, Type horizonHelperType, BindingFlags instAny)
        {
            MethodInfo updateSun = horizonHelperType.GetMethod("UpdateSunVisibility", instAny);
            FieldInfo targetUpToDateField = horizonHelperType.GetField("_targetUpToDate", instAny);
            FieldInfo tinyTargetField = horizonHelperType.GetField("_tinyTarget", instAny);
            FieldInfo pixelTargetField = horizonHelperType.GetField("_pixelTarget", instAny);
            FieldInfo debugField = horizonHelperType.GetField("DebugSunVisibility", instAny | BindingFlags.Static);

            if (updateSun == null || targetUpToDateField == null ||
                tinyTargetField == null || pixelTargetField == null || debugField == null)
            {
                StubLogger.Warn("ScreenPassOpt: HorizonHelper fields missing; skipping sun-visibility throttle.");
                return;
            }

            PropertyInfo isContentLostProp = tinyTargetField.FieldType.GetProperty("IsContentLost", instAny);
            MethodInfo isContentLostGet = isContentLostProp?.GetGetMethod(nonPublic: true);
            if (isContentLostGet == null) return;

            _getTargetUpToDate = BuildInstanceFieldGetter<bool>(targetUpToDateField);
            if (debugField.IsStatic)
            {
                Func<bool> staticDebug = BuildStaticFieldGetter<bool>(debugField);
                _getDebugSunVisibility = _ => staticDebug();
            }
            else
            {
                _getDebugSunVisibility = BuildInstanceFieldGetter<bool>(debugField);
            }
            _getHorizonTargetsValid = BuildHorizonTargetsValidGetter(tinyTargetField, pixelTargetField, isContentLostGet);
            _horizonFaulted = false;
            _policy.Reset();

            harmony.Patch(
                updateSun,
                prefix: new HarmonyMethod(typeof(ScreenPassOptimizationHooks), nameof(UpdateSunVisibilityPrefix)));
            _horizonThrottlePatched = true;
        }

        private static bool UpdateSunVisibilityPrefix(object __instance, object __0)
        {
            if (_horizonFaulted || GraphicsDeviceHooks.Recovery.IsRecovering) return true;

            try
            {
                return _policy.ShouldUpdateSunVisibility(
                    Stopwatch.GetTimestamp(),
                    hasBigTarget: __0 != null,
                    foregroundSunlightEffects: _getForegroundSunlightEffects(),
                    targetUpToDate: _getTargetUpToDate(__instance),
                    targetsValid: _getHorizonTargetsValid(__instance),
                    debugSunVisibility: _getDebugSunVisibility(__instance));
            }
            catch (Exception ex)
            {
                _horizonFaulted = true;
                StubLogger.Warn($"ScreenPassOpt: HorizonHelper throttle disabled after runtime error ({ex.Message}).");
                return true;
            }
        }

        // --- Compiled DynamicMethod builders (zero per-frame reflection/allocation) ---

        private static Func<T> BuildStaticFieldGetter<T>(FieldInfo field)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_GetStatic_" + field.Name,
                typeof(T),
                Type.EmptyTypes,
                field.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
        }

        private static Func<object, T> BuildInstanceFieldGetter<T>(FieldInfo field)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_GetInst_" + field.Name,
                typeof(T),
                new[] { typeof(object) },
                field.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, field.DeclaringType);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static Action<object, T> BuildInstanceFieldSetter<T>(FieldInfo field)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_SetInst_" + field.Name,
                typeof(void),
                new[] { typeof(object), typeof(T) },
                field.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, field.DeclaringType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, T>)dm.CreateDelegate(typeof(Action<object, T>));
        }

        private static Func<object, int> BuildCollectionCountGetter(FieldInfo listField, MethodInfo countGetter)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_GetFilterCount",
                typeof(int),
                new[] { typeof(object) },
                listField.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            Label nullLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, listField.DeclaringType);
            il.Emit(OpCodes.Ldfld, listField);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse_S, nullLabel);
            il.Emit(OpCodes.Callvirt, countGetter);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(nullLabel);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
        }

        private static Func<float> BuildLocalPlayerGravDirGetter(
            FieldInfo playerArrayField,
            FieldInfo myPlayerField,
            FieldInfo gravDirField)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_GetGravDir",
                typeof(float),
                Type.EmptyTypes,
                playerArrayField.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder arrLoc = il.DeclareLocal(playerArrayField.FieldType);
            LocalBuilder idxLoc = il.DeclareLocal(typeof(int));
            LocalBuilder playerLoc = il.DeclareLocal(gravDirField.DeclaringType);
            Label fallback = il.DefineLabel();

            il.Emit(OpCodes.Ldsfld, playerArrayField);
            il.Emit(OpCodes.Stloc, arrLoc);
            il.Emit(OpCodes.Ldloc, arrLoc);
            il.Emit(OpCodes.Brfalse_S, fallback);

            il.Emit(OpCodes.Ldsfld, myPlayerField);
            il.Emit(OpCodes.Stloc, idxLoc);
            il.Emit(OpCodes.Ldloc, idxLoc);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt_S, fallback);
            il.Emit(OpCodes.Ldloc, idxLoc);
            il.Emit(OpCodes.Ldloc, arrLoc);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Bge_S, fallback);

            il.Emit(OpCodes.Ldloc, arrLoc);
            il.Emit(OpCodes.Ldloc, idxLoc);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, playerLoc);
            il.Emit(OpCodes.Ldloc, playerLoc);
            il.Emit(OpCodes.Brfalse_S, fallback);

            il.Emit(OpCodes.Ldloc, playerLoc);
            il.Emit(OpCodes.Ldfld, gravDirField);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(fallback);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ret);
            return (Func<float>)dm.CreateDelegate(typeof(Func<float>));
        }

        private static Func<int> BuildGameViewEffectsGetter(FieldInfo gameViewMatrixField, MethodInfo effectsGetter)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_GetViewEffects",
                typeof(int),
                Type.EmptyTypes,
                gameViewMatrixField.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            Label fallback = il.DefineLabel();
            il.Emit(OpCodes.Ldsfld, gameViewMatrixField);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse_S, fallback);
            il.Emit(OpCodes.Callvirt, effectsGetter);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(fallback);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
        }

        private static Func<object, bool> BuildHorizonTargetsValidGetter(
            FieldInfo tinyField,
            FieldInfo pixelField,
            MethodInfo isContentLostGet)
        {
            var dm = new DynamicMethod(
                "ScreenPassOpt_HorizonTargetsValid",
                typeof(bool),
                new[] { typeof(object) },
                tinyField.DeclaringType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder instLoc = il.DeclareLocal(tinyField.DeclaringType);
            LocalBuilder rtLoc = il.DeclareLocal(tinyField.FieldType);
            Label retFalse = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, tinyField.DeclaringType);
            il.Emit(OpCodes.Stloc, instLoc);

            il.Emit(OpCodes.Ldloc, instLoc);
            il.Emit(OpCodes.Ldfld, tinyField);
            il.Emit(OpCodes.Stloc, rtLoc);
            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Brfalse_S, retFalse);
            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Callvirt, isContentLostGet);
            il.Emit(OpCodes.Brtrue_S, retFalse);

            il.Emit(OpCodes.Ldloc, instLoc);
            il.Emit(OpCodes.Ldfld, pixelField);
            il.Emit(OpCodes.Stloc, rtLoc);
            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Brfalse_S, retFalse);
            il.Emit(OpCodes.Ldloc, rtLoc);
            il.Emit(OpCodes.Callvirt, isContentLostGet);
            il.Emit(OpCodes.Brtrue_S, retFalse);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
        }

        /// <summary>
        /// Compiles:
        ///   var gd = Main.instance.GraphicsDevice;
        ///   gd.SetRenderTarget(null);
        ///   gd.Clear(Color.Transparent);
        ///   var sb = Main.spriteBatch;
        ///   sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend);
        ///   sb.Draw((Texture2D)skyTarget, Vector2.Zero, Color.White);
        ///   sb.Draw((Texture2D)screenTarget1, Vector2.Zero, Color.White);
        ///   sb.End();
        ///   gd.Textures[1] = null;
        /// </summary>
        private static Action<object, object> BuildDirectCompositeDelegate(
            Type mainType,
            FieldInfo mainInstanceField,
            FieldInfo spriteBatchField,
            FieldInfo skyTargetField,
            BindingFlags instAny,
            BindingFlags staticAny)
        {
            Type sbType = spriteBatchField.FieldType;
            Type rtType = skyTargetField.FieldType;
            Type tex2DType = rtType.BaseType; // Microsoft.Xna.Framework.Graphics.Texture2D
            Type texBaseType = tex2DType?.BaseType; // Microsoft.Xna.Framework.Graphics.Texture
            Assembly xnaGraphicsAsm = sbType.Assembly;

            PropertyInfo gdProp = mainType.GetProperty("GraphicsDevice", instAny);
            MethodInfo gdGet = gdProp?.GetGetMethod(nonPublic: true);
            Type gdType = gdProp?.PropertyType;

            Type colorType = FindXnaType(sbType, "Microsoft.Xna.Framework.Color");
            Type vec2Type = FindXnaType(sbType, "Microsoft.Xna.Framework.Vector2");
            Type sortModeType = xnaGraphicsAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteSortMode", false);
            Type blendStateType = xnaGraphicsAsm.GetType("Microsoft.Xna.Framework.Graphics.BlendState", false);

            if (gdGet == null || gdType == null || tex2DType == null || texBaseType == null ||
                colorType == null || vec2Type == null || sortModeType == null || blendStateType == null)
                return null;

            MethodInfo setRt = gdType.GetMethod("SetRenderTarget", instAny, null, new[] { rtType }, null);
            MethodInfo clearMethod = gdType.GetMethod("Clear", instAny, null, new[] { colorType }, null);
            PropertyInfo texturesProp = gdType.GetProperty("Textures", instAny);
            MethodInfo texturesGet = texturesProp?.GetGetMethod(nonPublic: true);
            MethodInfo texturesSetItem = texturesProp?.PropertyType.GetMethod("set_Item", instAny, null, new[] { typeof(int), texBaseType }, null);

            MethodInfo sbBegin = sbType.GetMethod("Begin", instAny, null, new[] { sortModeType, blendStateType }, null);
            MethodInfo sbDraw = sbType.GetMethod("Draw", instAny, null, new[] { tex2DType, vec2Type, colorType }, null);
            MethodInfo sbEnd = sbType.GetMethod("End", instAny, null, Type.EmptyTypes, null);

            FieldInfo alphaBlendField = blendStateType.GetField("AlphaBlend", staticAny);
            MethodInfo transparentGet = colorType.GetProperty("Transparent", staticAny)?.GetGetMethod(nonPublic: true);
            MethodInfo whiteGet = colorType.GetProperty("White", staticAny)?.GetGetMethod(nonPublic: true);
            MethodInfo vec2ZeroGet = vec2Type.GetProperty("Zero", staticAny)?.GetGetMethod(nonPublic: true);

            if (setRt == null || clearMethod == null || texturesGet == null || texturesSetItem == null ||
                sbBegin == null || sbDraw == null || sbEnd == null ||
                alphaBlendField == null || transparentGet == null || whiteGet == null || vec2ZeroGet == null)
                return null;

            int spriteSortModeImmediate = Convert.ToInt32(Enum.Parse(sortModeType, "Immediate"));

            var dm = new DynamicMethod(
                "ScreenPassOpt_DirectComposite",
                typeof(void),
                new[] { typeof(object), typeof(object) },
                mainType.Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder gdLoc = il.DeclareLocal(gdType);
            LocalBuilder sbLoc = il.DeclareLocal(sbType);

            // gd = Main.instance.GraphicsDevice
            il.Emit(OpCodes.Ldsfld, mainInstanceField);
            il.Emit(OpCodes.Callvirt, gdGet);
            il.Emit(OpCodes.Stloc, gdLoc);

            // gd.SetRenderTarget(null)
            il.Emit(OpCodes.Ldloc, gdLoc);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, setRt);

            // gd.Clear(Color.Transparent)
            il.Emit(OpCodes.Ldloc, gdLoc);
            il.Emit(OpCodes.Call, transparentGet);
            il.Emit(OpCodes.Callvirt, clearMethod);

            // sb = Main.spriteBatch
            il.Emit(OpCodes.Ldsfld, spriteBatchField);
            il.Emit(OpCodes.Stloc, sbLoc);

            // sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend)
            il.Emit(OpCodes.Ldloc, sbLoc);
            il.Emit(OpCodes.Ldc_I4, spriteSortModeImmediate);
            il.Emit(OpCodes.Ldsfld, alphaBlendField);
            il.Emit(OpCodes.Callvirt, sbBegin);

            il.BeginExceptionBlock();
            // sb.Draw((Texture2D)skyTarget, Vector2.Zero, Color.White)
            il.Emit(OpCodes.Ldloc, sbLoc);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, tex2DType);
            il.Emit(OpCodes.Call, vec2ZeroGet);
            il.Emit(OpCodes.Call, whiteGet);
            il.Emit(OpCodes.Callvirt, sbDraw);

            // sb.Draw((Texture2D)screenTarget1, Vector2.Zero, Color.White)
            il.Emit(OpCodes.Ldloc, sbLoc);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, tex2DType);
            il.Emit(OpCodes.Call, vec2ZeroGet);
            il.Emit(OpCodes.Call, whiteGet);
            il.Emit(OpCodes.Callvirt, sbDraw);

            il.BeginFinallyBlock();
            // sb.End()
            il.Emit(OpCodes.Ldloc, sbLoc);
            il.Emit(OpCodes.Callvirt, sbEnd);

            il.EndExceptionBlock();
            // gd.Textures[1] = null
            il.Emit(OpCodes.Ldloc, gdLoc);
            il.Emit(OpCodes.Callvirt, texturesGet);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, texturesSetItem);

            il.Emit(OpCodes.Ret);

            return (Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>));
        }

        private static Type FindXnaType(Type hintType, string fullName)
        {
            Type t = hintType.Assembly.GetType(fullName, false);
            if (t != null) return t;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                t = a.GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }
    }
}
