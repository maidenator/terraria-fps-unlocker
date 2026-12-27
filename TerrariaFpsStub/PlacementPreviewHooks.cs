using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Decouples Terraria's TileObject.DrawPreview (torch/furniture/tile placement preview) from
    /// cached world render targets (tileTarget / tile2Target) and draws it live each frame in
    /// Main.DoDraw_Tiles_Solid instead.
    ///
    /// Why: TileDrawing.Draw invokes TileObject.DrawPreview inside Main.RenderTiles and
    /// Main.RenderTiles2. Under GPU-lit incremental scroll-strip caching (GpuLightingHooks), old
    /// previews are copied forward across frames and new previews stamp on top like a paintbrush
    /// trail until the periodic full rebuild (~3s), and standing still freezes the preview
    /// indefinitely. Under PreserveContents multi-frame slicing (RenderTargetPacerHooks), each
    /// slice stamps an additional overlapping preview. Drawing the preview live after tileTarget
    /// compositing eliminates all ghosting/trails, avoids darkening the preview through the tile
    /// LightMap shader, and keeps placement previews responsive at full render FPS.
    /// </summary>
    internal static class PlacementPreviewHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private static bool _installed;
        private static bool _faulted;
        private static bool _drawingLivePreview;

        private static Func<bool> _getDrawToScreen;
        private static Func<bool> _drawLivePreview;

        public static bool Installed => _installed;
        public static bool Faulted => _faulted;
        public static long SuppressedBakedDraws;
        public static long LiveDraws;

        public static void ResetStats()
        {
            SuppressedBakedDraws = 0;
            LiveDraws = 0;
        }

        internal static void ResetForTests()
        {
            _installed = false;
            _faulted = false;
            _drawingLivePreview = false;
            _getDrawToScreen = null;
            _drawLivePreview = null;
            ResetStats();
        }

        public static void Install(Harmony harmony, Assembly terrariaAsm)
        {
            if (terrariaAsm == null) return;
            Install(
                harmony,
                terrariaAsm.GetType("Terraria.Main", false),
                terrariaAsm.GetType("Terraria.TileObject", false),
                terrariaAsm.GetType("Terraria.Graphics.Capture.CaptureManager", false));
        }

        internal static void Install(Harmony harmony, Type mainType, Type tileObjectType, Type captureMgrType = null)
        {
            if (_installed || harmony == null) return;

            try
            {
                if (mainType == null || tileObjectType == null)
                {
                    StubLogger.Warn("PlacementPreview: Terraria.Main or Terraria.TileObject not found; skipped.");
                    return;
                }

                FieldInfo drawToScreenField = mainType.GetField("drawToScreen", StaticAny);
                FieldInfo sbField = mainType.GetField("spriteBatch", StaticAny);
                FieldInfo objectPreviewField = tileObjectType.GetField("objectPreview", StaticAny);
                FieldInfo cameraField = mainType.GetField("Camera", StaticAny);
                MethodInfo doDrawSolid = mainType.GetMethod("DoDraw_Tiles_Solid", InstAny, null, Type.EmptyTypes, null);

                if (drawToScreenField == null || sbField == null || objectPreviewField == null
                    || cameraField == null || doDrawSolid == null)
                {
                    StubLogger.Warn("PlacementPreview: required Main/TileObject members not found; skipped.");
                    return;
                }

                Type sbType = sbField.FieldType;
                Type previewDataType = objectPreviewField.FieldType;
                MethodInfo getUnscaledPos = cameraField.FieldType.GetProperty("UnscaledPosition", InstAny)?.GetGetMethod(true);
                Type vec2Type = getUnscaledPos?.ReturnType;

                if (vec2Type == null)
                {
                    StubLogger.Warn("PlacementPreview: Camera.UnscaledPosition not found; skipped.");
                    return;
                }

                MethodInfo drawPreviewMethod = tileObjectType.GetMethod(
                    "DrawPreview",
                    StaticAny,
                    null,
                    new[] { sbType, previewDataType, vec2Type, typeof(float) },
                    null);

                if (drawPreviewMethod == null)
                {
                    StubLogger.Warn("PlacementPreview: TileObject.DrawPreview(SpriteBatch, TileObjectPreviewData, Vector2, float) not found; skipped.");
                    return;
                }

                Func<bool> getDrawToScreen = BuildStaticBoolFieldGetter(drawToScreenField);
                Func<bool> drawLivePreview = BuildDrawLivePreview(
                    mainType,
                    captureMgrType,
                    sbField,
                    objectPreviewField,
                    cameraField,
                    getUnscaledPos,
                    drawPreviewMethod);

                if (getDrawToScreen == null || drawLivePreview == null)
                {
                    StubLogger.Warn("PlacementPreview: failed to compile live preview delegate; skipped.");
                    return;
                }

                _getDrawToScreen = getDrawToScreen;
                _drawLivePreview = drawLivePreview;
                _faulted = false;
                _drawingLivePreview = false;

                // Patch DoDraw_Tiles_Solid first (Priority.Low so GpuLightingHooks restores SamplerSlot 1 before we draw).
                var livePostfix = new HarmonyMethod(typeof(PlacementPreviewHooks), nameof(DoDrawTilesSolidPostfix))
                {
                    priority = Priority.Low
                };
                harmony.Patch(doDrawSolid, postfix: livePostfix);

                // Only suppress baked render-target previews after live draw is patched cleanly.
                harmony.Patch(
                    drawPreviewMethod,
                    prefix: new HarmonyMethod(typeof(PlacementPreviewHooks), nameof(DrawPreviewPrefix)));

                _installed = true;
                StubLogger.Info("PlacementPreview: decoupled TileObject.DrawPreview from cached tile targets to live DoDraw_Tiles_Solid.");
            }
            catch (Exception ex)
            {
                _faulted = true;
                StubLogger.Warn("PlacementPreview: failed to install hooks: " + ex.Message);
            }
        }

        private static bool DrawPreviewPrefix()
        {
            if (_faulted || _drawingLivePreview) return true;
            if (_getDrawToScreen != null && _getDrawToScreen()) return true;
            SuppressedBakedDraws++;
            return false;
        }

        private static void DoDrawTilesSolidPostfix()
        {
            if (!_installed || _faulted || _drawLivePreview == null) return;
            if (GraphicsDeviceHooks.Recovery.IsRecovering || GraphicsDeviceHooks.BatchOpen) return;
            if (_getDrawToScreen != null && _getDrawToScreen()) return;

            _drawingLivePreview = true;
            try
            {
                if (_drawLivePreview())
                    LiveDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                StubLogger.Warn("PlacementPreview: disabled live preview after runtime error: " + ex.Message);
            }
            finally
            {
                _drawingLivePreview = false;
            }
        }

        private static Func<bool> BuildStaticBoolFieldGetter(FieldInfo field)
        {
            if (field == null || field.FieldType != typeof(bool)) return null;
            var dm = new DynamicMethod("PlacementPreview_Get_" + field.Name, typeof(bool), Type.EmptyTypes, field.DeclaringType, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
        }

        private static MethodInfo FindSpriteBatchBegin7(
            Type sbType,
            Type samplerType,
            Type rastType,
            Type matrixType,
            out FieldInfo alphaBlendField,
            out FieldInfo depthNoneField)
        {
            alphaBlendField = null;
            depthNoneField = null;

            foreach (MethodInfo m in sbType.GetMethods(InstAny))
            {
                if (m.Name != "Begin") continue;
                ParameterInfo[] p = m.GetParameters();
                if (p.Length != 7) continue;
                if (p[2].ParameterType != samplerType || p[4].ParameterType != rastType || p[6].ParameterType != matrixType)
                    continue;

                FieldInfo ab = p[1].ParameterType.GetField("AlphaBlend", StaticAny);
                FieldInfo dn = p[3].ParameterType.GetField("None", StaticAny);
                if (ab != null && dn != null)
                {
                    alphaBlendField = ab;
                    depthNoneField = dn;
                    return m;
                }
            }

            return null;
        }

        private static Func<bool> BuildDrawLivePreview(
            Type mainType,
            Type captureMgrType,
            FieldInfo sbField,
            FieldInfo objectPreviewField,
            FieldInfo cameraField,
            MethodInfo getUnscaledPos,
            MethodInfo drawPreviewMethod)
        {
            FieldInfo mainInstField = mainType.GetField("instance", StaticAny);
            FieldInfo placementPreviewField = mainType.GetField("placementPreview", StaticAny);
            FieldInfo rastField = mainType.GetField("Rasterizer", StaticAny);
            MethodInfo getLocalPlayer = mainType.GetProperty("LocalPlayer", StaticAny)?.GetGetMethod(true);
            MethodInfo getDefaultSampler = mainType.GetProperty("DefaultSamplerState", StaticAny)?.GetGetMethod(true);
            MethodInfo getTransform = mainType.GetProperty("Transform", StaticAny)?.GetGetMethod(true);
            MethodInfo loadTiles = mainType.GetMethod("LoadTiles", InstAny, null, new[] { typeof(int) }, null);

            Type previewDataType = objectPreviewField.FieldType;
            MethodInfo getPreviewActive = previewDataType.GetProperty("Active", InstAny)?.GetGetMethod(true);
            MethodInfo getPreviewType = previewDataType.GetProperty("Type", InstAny)?.GetGetMethod(true);

            Type playerType = getLocalPlayer?.ReturnType;
            FieldInfo cursorItemIconField = playerType?.GetField("cursorItemIconEnabled", InstAny);
            MethodInfo getPreviewOpacity = playerType?.GetMethod("GetPlacementPreviewOpacity", InstAny, null, Type.EmptyTypes, null);

            // CaptureManager is optional; if present we skip previews during camera captures just like vanilla.
            FieldInfo captureInstField = captureMgrType?.GetField("Instance", StaticAny);
            MethodInfo getCaptureActive = captureMgrType?.GetProperty("Active", InstAny)?.GetGetMethod(true);

            Type sbType = sbField.FieldType;
            Type samplerType = getDefaultSampler?.ReturnType;
            Type rastType = rastField?.FieldType;
            Type matrixType = getTransform?.ReturnType;

            if (mainInstField == null || placementPreviewField == null || rastField == null
                || getLocalPlayer == null || getDefaultSampler == null || getTransform == null
                || loadTiles == null || getPreviewActive == null || getPreviewType == null
                || cursorItemIconField == null || getPreviewOpacity == null
                || samplerType == null || rastType == null || matrixType == null)
            {
                return null;
            }

            MethodInfo sbBegin = FindSpriteBatchBegin7(
                sbType, samplerType, rastType, matrixType,
                out FieldInfo alphaBlend, out FieldInfo depthNone);
            MethodInfo sbEnd = sbType.GetMethod("End", InstAny, null, Type.EmptyTypes, null);

            if (sbBegin == null || sbEnd == null || alphaBlend == null || depthNone == null)
                return null;

            var dm = new DynamicMethod("PlacementPreview_DrawLive", typeof(bool), Type.EmptyTypes, mainType, true);
            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locPreview = il.DeclareLocal(previewDataType);
            LocalBuilder locPlayer = il.DeclareLocal(playerType);
            LocalBuilder locMain = il.DeclareLocal(mainType);
            LocalBuilder locCam = il.DeclareLocal(cameraField.FieldType);
            LocalBuilder locSb = il.DeclareLocal(sbType);
            LocalBuilder locOpacity = il.DeclareLocal(typeof(float));
            LocalBuilder locCapture = (captureInstField != null && getCaptureActive != null)
                ? il.DeclareLocal(captureInstField.FieldType)
                : null;

            System.Reflection.Emit.Label retFalse = il.DefineLabel();

            // var op = TileObject.objectPreview; if (op == null || !op.Active) return false;
            il.Emit(OpCodes.Ldsfld, objectPreviewField);
            il.Emit(OpCodes.Stloc, locPreview);
            il.Emit(OpCodes.Ldloc, locPreview);
            il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldloc, locPreview);
            il.Emit(OpCodes.Callvirt, getPreviewActive);
            il.Emit(OpCodes.Brfalse, retFalse);

            // if (!Main.placementPreview) return false;
            il.Emit(OpCodes.Ldsfld, placementPreviewField);
            il.Emit(OpCodes.Brfalse, retFalse);

            // var player = Main.LocalPlayer; if (player == null || !player.cursorItemIconEnabled) return false;
            il.Emit(OpCodes.Call, getLocalPlayer);
            il.Emit(OpCodes.Stloc, locPlayer);
            il.Emit(OpCodes.Ldloc, locPlayer);
            il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldloc, locPlayer);
            il.Emit(OpCodes.Ldfld, cursorItemIconField);
            il.Emit(OpCodes.Brfalse, retFalse);

            // if (CaptureManager.Instance != null && CaptureManager.Instance.Active) return false;
            if (locCapture != null)
            {
                System.Reflection.Emit.Label captureOk = il.DefineLabel();
                il.Emit(OpCodes.Ldsfld, captureInstField);
                il.Emit(OpCodes.Stloc, locCapture);
                il.Emit(OpCodes.Ldloc, locCapture);
                il.Emit(OpCodes.Brfalse_S, captureOk);
                il.Emit(OpCodes.Ldloc, locCapture);
                il.Emit(OpCodes.Callvirt, getCaptureActive);
                il.Emit(OpCodes.Brtrue, retFalse);
                il.MarkLabel(captureOk);
            }

            // var main = Main.instance; var cam = Main.Camera; var sb = Main.spriteBatch;
            il.Emit(OpCodes.Ldsfld, mainInstField);
            il.Emit(OpCodes.Stloc, locMain);
            il.Emit(OpCodes.Ldloc, locMain);
            il.Emit(OpCodes.Brfalse, retFalse);

            il.Emit(OpCodes.Ldsfld, cameraField);
            il.Emit(OpCodes.Stloc, locCam);
            il.Emit(OpCodes.Ldloc, locCam);
            il.Emit(OpCodes.Brfalse, retFalse);

            il.Emit(OpCodes.Ldsfld, sbField);
            il.Emit(OpCodes.Stloc, locSb);
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Brfalse, retFalse);

            // float opacity = player.GetPlacementPreviewOpacity(); if (opacity <= 0f) return false;
            il.Emit(OpCodes.Ldloc, locPlayer);
            il.Emit(OpCodes.Callvirt, getPreviewOpacity);
            il.Emit(OpCodes.Stloc, locOpacity);
            il.Emit(OpCodes.Ldloc, locOpacity);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ble_Un, retFalse);

            // main.LoadTiles(op.Type);
            il.Emit(OpCodes.Ldloc, locMain);
            il.Emit(OpCodes.Ldloc, locPreview);
            il.Emit(OpCodes.Callvirt, getPreviewType);
            il.Emit(OpCodes.Callvirt, loadTiles);

            // sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldsfld, alphaBlend);
            il.Emit(OpCodes.Call, getDefaultSampler);
            il.Emit(OpCodes.Ldsfld, depthNone);
            il.Emit(OpCodes.Ldsfld, rastField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, getTransform);
            il.Emit(OpCodes.Callvirt, sbBegin);

            il.BeginExceptionBlock();
            // TileObject.DrawPreview(sb, op, cam.UnscaledPosition, opacity);
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Ldloc, locPreview);
            il.Emit(OpCodes.Ldloc, locCam);
            il.Emit(OpCodes.Callvirt, getUnscaledPos);
            il.Emit(OpCodes.Ldloc, locOpacity);
            il.Emit(OpCodes.Call, drawPreviewMethod);

            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldloc, locSb);
            il.Emit(OpCodes.Callvirt, sbEnd);
            il.EndExceptionBlock();

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
        }
    }
}
