#nullable disable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace TerrariaFpsStub
{
    internal static class GraphicsDeviceHooks
    {
        internal static readonly GraphicsRecoveryController Recovery = new GraphicsRecoveryController();
        private static Func<object> _device;
        private static Func<bool> _batchOpen, _ready;
        private static object _current;
        private static bool _guardInstalled, _rendered;
        internal static bool AbortFrame { get; private set; }
        internal static bool BatchOpen => _batchOpen();
        internal static bool Ready => !Recovery.Resetting && _ready();

        internal static bool Install(Harmony harmony, Type main)
        {
            var instance = Expression.Field(null, main.GetField("instance"));
            var device = Expression.Property(instance, "GraphicsDevice");
            _device = Expression.Lambda<Func<object>>(device).Compile();
            var status = Expression.Property(device, "GraphicsDeviceStatus");
            _ready = Expression.Lambda<Func<bool>>(Expression.AndAlso(
                Expression.Not(Expression.Property(device, "IsDisposed")),
                Expression.Equal(status, Expression.Constant(Enum.Parse(status.Type, "Normal"))))).Compile();
            var batch = Expression.Field(null, main.GetField("spriteBatch"));
            _batchOpen = Expression.Lambda<Func<bool>>(Expression.Field(batch, "inBeginEndPair")).Compile();
            harmony.Patch(AccessTools.Method(main, "DoDraw"), transpiler:
                new HarmonyMethod(typeof(GraphicsDeviceHooks), nameof(GuardDraw)));
            return _guardInstalled;
        }

        // Returning false from RenderToTargetsPrefix alone still lets DoDraw issue another
        // Begin. Leave DoDraw at the empty-stack call boundary, preserving its finalizer and
        // Main.Draw's normal bookkeeping. Never End a batch we did not start.
        private static IEnumerable<CodeInstruction> GuardDraw(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            _guardInstalled = false;
            var code = new List<CodeInstruction>(instructions);
            int depth = 0, site = -1;
            for (int i = 0; i < code.Count; i++)
            {
                foreach (var block in code[i].blocks)
                {
                    if (block.blockType == ExceptionBlockType.BeginExceptionBlock) depth++;
                    if (block.blockType == ExceptionBlockType.EndExceptionBlock) depth--;
                }
                if (code[i].opcode != OpCodes.Call || !(code[i].operand is MethodInfo m) ||
                    m.Name != "RenderToTargets" || m.ReturnType != typeof(void)) continue;
                if (depth != 0 || site != -1) return code;
                site = i;
            }
            if (site < 0 || site + 1 >= code.Count) return code;
            var resume = generator.DefineLabel();
            code[site + 1].labels.Add(resume);
            code.InsertRange(site + 1, new[] {
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GraphicsDeviceHooks), nameof(ShouldAbort))),
                new CodeInstruction(OpCodes.Brfalse, resume), new CodeInstruction(OpCodes.Ret) });
            _guardInstalled = true;
            return code;
        }

        internal static void BeginFrame()
        {
            AbortFrame = _rendered = false;
            if (!_guardInstalled) return;
            try
            {
                object device = _device();
                if (ReferenceEquals(device, _current)) return;
                if (_current != null) Recovery.DeviceChanged(false);
                _current = device;
                var type = device.GetType();
                type.GetEvent("DeviceResetting").AddEventHandler(device, new EventHandler<EventArgs>(Resetting));
                type.GetEvent("DeviceReset").AddEventHandler(device, new EventHandler<EventArgs>(Reset));
                type.GetEvent("DeviceLost").AddEventHandler(device, new EventHandler<EventArgs>(Lost));
                type.GetEvent("Disposing").AddEventHandler(device, new EventHandler<EventArgs>(Disposing));
                Describe(device, "attached");
            }
            catch (Exception ex) { StubLogger.Warn("Graphics: device monitoring failed: " + ex.Message); }
        }

        private static void Resetting(object sender, EventArgs e) => Changed(sender, "resetting", true);
        private static void Reset(object sender, EventArgs e) => Changed(sender, "reset complete");
        private static void Lost(object sender, EventArgs e) => Changed(sender, "lost");
        private static void Disposing(object sender, EventArgs e) => Changed(sender, "disposing", true);
        private static void Changed(object device, string reason, bool resetting = false)
        {
            if (!ReferenceEquals(device, _current)) return;
            Recovery.DeviceChanged(resetting);
            Describe(device, reason);
        }

        // Reflection only on lifecycle transitions, never in the steady-state draw path.
        private static void Describe(object device, string reason)
        {
            try
            {
                var p = AccessTools.Property(device.GetType(), "PresentationParameters").GetValue(device);
                var v = AccessTools.Property(device.GetType(), "Viewport").GetValue(device);
                StubLogger.Info($"Graphics: {reason} backbuffer={Read(p,"BackBufferWidth")}x{Read(p,"BackBufferHeight")} fullscreen={Read(p,"IsFullScreen")} viewport={Read(v,"Width")}x{Read(v,"Height")}");
            }
            catch { StubLogger.Info("Graphics: " + reason); }
        }
        private static object Read(object obj, string name) => obj.GetType().GetProperty(name).GetValue(obj);

        private static bool ShouldAbort()
        {
            if (_rendered && Recovery.Stale) AbortFrame = true;
            return AbortFrame;
        }

        internal static void Abort() => AbortFrame = true;
        internal static void MarkRendered() => _rendered = true;
        internal static void EndFrame(bool success)
        {
            if (!_rendered || AbortFrame) return;
            if (!success) Recovery.Invalidate();
            else if (Recovery.CompleteFrame()) StubLogger.Info(Recovery.Disabled
                ? "Graphics: world redraws remain on vanilla for this session." : "Graphics: world redraws resumed.");
        }
    }
}
