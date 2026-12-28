#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace TerrariaFpsStub
{
    internal static class GraphicsDeviceHooks
    {
        internal static readonly GraphicsRecoveryController Recovery = new GraphicsRecoveryController();
        private static Func<object> _device;
        private static Func<bool> _batchOpen, _ready, _active;
        private static Action _backbuffer, _clearTextures;
        private static bool _suspended, _fullscreen = true;
        private static object _current;
        private static string _display = "display=unknown";
        private static bool? _focus;
        internal static bool Suspended => _suspended;

        internal static void ObserveFocus(bool active)
        {
            if (_focus == active) return;
            _focus = active;
            StubLogger.Info(active ? "Window: focused=True" : "Window: focused=False");
        }

        internal static string Context()
        {
            string focus = "unknown", status = "unknown";
            try { if (_current != null) status = Read(_current, "GraphicsDeviceStatus").ToString(); } catch { }
            try { if (_active != null) focus = _active().ToString(); } catch { }
            return $"{_display} focused={focus} device={status} resetting={Recovery.Resetting} stale={Recovery.Stale} rebuilding={Recovery.Rebuilding} validating={Recovery.Validating} suspended={_suspended} fallback={Recovery.Disabled}";
        }

        internal static RuntimeSettings DrawSettings;
        private static int _preparedGeneration;
        private static bool _guardInstalled, _rendered, _monitorWarning;
        internal static bool AbortFrame { get; private set; }
        internal static bool BatchOpen => _batchOpen != null && _batchOpen();
        internal static bool Ready => !Recovery.Resetting && _ready();

        // Paint can run without an intervening Update. Read Game.IsActive live rather
        // than relying on the previous simulation tick's focus sample.
        internal static bool CanRedraw()
        {
            bool active = _active();
            // A healthy windowed game may still be visible on another monitor.
            // Only fullscreen loss or a pending transition requires a pause.
            if (!Ready || (!active && (_fullscreen || _suspended || Recovery.Stale || Recovery.Validating || Recovery.Rebuilding)))
            {
                if (!_suspended)
                {
                    _suspended = true;
                    Recovery.Invalidate();
                    StubLogger.Info($"Graphics: deferring world redraws (focused={active}).");
                }
                Abort();
                return false;
            }
            _suspended = false;
            return true;
        }

        internal static void ClearWorldTextures() => _clearTextures();

        // The monitor is also useful for vanilla control runs. No rendering patches
        // are needed just to observe the device and window.
        internal static void BindMonitor(Type main)
        {
            var instance = Expression.Field(null, main.GetField("instance"));
            var device = Expression.Property(instance, "GraphicsDevice");
            _active = Expression.Lambda<Func<bool>>(Expression.Property(instance, "IsActive")).Compile();
            _device = Expression.Lambda<Func<object>>(device).Compile();
        }

        private const int GCL_HBRBACKGROUND = -10;
        private const int BLACK_BRUSH = 4;

        [DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int fnObject);

        [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
        private static extern uint SetClassLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
        private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        /// <summary>
        /// Replaces XNA's default light-gray/white WinForms window background and Win32 class brush
        /// with pure black so fullscreen Alt+Tab transitions do not flash white on WM_ERASEBKGND.
        /// </summary>
        internal static void ApplyDarkWindowBackground(object game)
        {
            try
            {
                object window = Read(game, "Window");
                if (window == null) return;
                IntPtr hwnd = (IntPtr)Read(window, "Handle");
                if (hwnd == IntPtr.Zero) return;

                IntPtr blackBrush = GetStockObject(BLACK_BRUSH);
                if (blackBrush != IntPtr.Zero)
                {
                    if (IntPtr.Size == 8) SetClassLongPtr64(hwnd, GCL_HBRBACKGROUND, blackBrush);
                    else SetClassLong32(hwnd, GCL_HBRBACKGROUND, blackBrush.ToInt32());
                }

                // Also set the underlying WinForms Control.BackColor = Color.Black if WinForms is loaded.
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(asm.GetName().Name, "System.Windows.Forms", StringComparison.OrdinalIgnoreCase))
                        continue;
                    Type controlType = asm.GetType("System.Windows.Forms.Control", false);
                    MethodInfo fromHandle = controlType?.GetMethod("FromHandle", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(IntPtr) }, null);
                    object ctrl = fromHandle?.Invoke(null, new object[] { hwnd });
                    PropertyInfo backColorProp = ctrl?.GetType().GetProperty("BackColor", BindingFlags.Public | BindingFlags.Instance);
                    if (backColorProp != null && backColorProp.CanWrite)
                    {
                        PropertyInfo blackProp = backColorProp.PropertyType.GetProperty("Black", BindingFlags.Public | BindingFlags.Static);
                        if (blackProp != null)
                        {
                            backColorProp.SetValue(ctrl, blackProp.GetValue(null, null), null);
                        }
                    }
                    break;
                }
            }
            catch (Exception ex)
            {
                StubLogger.Warn("Graphics: could not set black window background: " + ex.Message);
            }
        }

        internal static void ApplyResolution(object game, int width, int height)
        {
            try
            {
                var device = Read(game, "GraphicsDevice");
                var parameters = Read(device, "PresentationParameters");
                bool fullscreen = (bool)Read(parameters, "IsFullScreen");
                StubLogger.Info($"Resolution: requested {width}x{height} fullscreen={fullscreen}");
                if (fullscreen)
                {
                    var modes = (System.Collections.IEnumerable)Read(Read(device, "Adapter"), "SupportedDisplayModes");
                    if (!modes.Cast<object>().Any(m => (int)Read(m, "Width") == width && (int)Read(m, "Height") == height))
                    {
                        StubLogger.Warn("Resolution: unsupported fullscreen mode; keeping Terraria's resolution.");
                        return;
                    }
                }

                var main = game.GetType();
                var setResolution = main.GetMethod("SetResolution", new[] { typeof(int), typeof(int) });
                if (setResolution == null) throw new MissingMethodException(main.FullName, "SetResolution");
                // Pending borderless resizes otherwise substitute the desktop dimensions.
                if (!fullscreen) main.GetField("screenBorderlessPendingResizes")?.SetValue(null, 0);
                setResolution.Invoke(null, new object[] { width, height });
            }
            catch (Exception ex) { StubLogger.Warn("Resolution override failed: " + ex.GetBaseException().Message); }
        }

        internal static bool Install(Harmony harmony, Type main)
        {
            if (_device == null) BindMonitor(main);
            var instance = Expression.Field(null, main.GetField("instance"));
            var device = Expression.Property(instance, "GraphicsDevice");
            var setTarget = device.Type.GetMethods().Single(m => m.Name == "SetRenderTarget" && m.GetParameters().Length == 1);
            _backbuffer = Expression.Lambda<Action>(Expression.Call(device, setTarget,
                Expression.Constant(null, setTarget.GetParameters()[0].ParameterType))).Compile();
            // Drop stale sprite and lightmap bindings before disposing the old lightmap.
            // Do not overwrite Terraria's sampler modes (some passes intentionally wrap).
            var textures = Expression.Property(device, "Textures");
            var setTexture = textures.Type.GetMethod("set_Item");
            var empty = Expression.Constant(null, setTexture.GetParameters()[1].ParameterType);
            _clearTextures = Expression.Lambda<Action>(Expression.Block(
                Expression.Call(textures, setTexture, Expression.Constant(0), empty),
                Expression.Call(textures, setTexture, Expression.Constant(1), empty))).Compile();
            var status = Expression.Property(device, "GraphicsDeviceStatus");
            _ready = Expression.Lambda<Func<bool>>(Expression.AndAlso(
                Expression.Not(Expression.Property(device, "IsDisposed")),
                Expression.Equal(status, Expression.Constant(Enum.Parse(status.Type, "Normal"))))).Compile();
            var batch = Expression.Field(null, main.GetField("spriteBatch"));
            _batchOpen = Expression.Lambda<Func<bool>>(Expression.Field(batch, "inBeginEndPair")).Compile();
            harmony.Patch(AccessTools.Method(main, "EndDraw"), prefix:
                new HarmonyMethod(typeof(GraphicsDeviceHooks), nameof(AllowPresentation)));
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
            // Run after Harmony prefixes (including BeginFrame), before any Terraria
            // draw work. The later guard still covers resets during world drawing.
            var start = generator.DefineLabel();
            code[0].labels.Add(start);
            code.InsertRange(0, new[] {
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GraphicsDeviceHooks), nameof(PrepareDraw))),
                new CodeInstruction(OpCodes.Brtrue, start), new CodeInstruction(OpCodes.Ret) });
            _guardInstalled = true;
            return code;
        }

        private static bool PrepareDraw()
        {
            if (DrawSettings == null || !DrawSettings.EnableRtStagger) return true;
            try
            {
                if (!CanRedraw()) return false;
                // Do not accept the world generation here: menus and map draws can
                // prepare textures without ever reaching RenderToTargets.
                int generation = Recovery.Generation;
                if (generation == _preparedGeneration) return true;
                if (BatchOpen) { Abort(); return false; }
                InspectBindings("before draw", true);
                ClearWorldTextures();
                if (generation != Recovery.Generation || !Ready) { Abort(); return false; }
                _preparedGeneration = generation;
                StubLogger.Info($"Graphics: cleared sprite and lighting bindings before draw generation={generation}.");
                return true;
            }
            catch (Exception ex)
            {
                // Fail closed for this frame, but don't retry a broken cleanup forever.
                _preparedGeneration = Recovery.Generation;
                StubLogger.Error("Graphics: pre-draw reset cleanup failed; skipping frame.", ex);
                Abort();
                return false;
            }
        }

        // Reset/error path only. Preserve intentional wrapping; detach only invalid
        // Reach texture pairs outside our sprite/lightmap slots, never change samplers.
        internal static void InspectBindings(string stage, bool repair = false)
        {
            try
            {
                if (_current == null || !Ready) return;
                var textures = Read(_current, "Textures");
                var samplers = Read(_current, "SamplerStates");
                var textureItem = textures.GetType().GetProperty("Item");
                var samplerItem = samplers.GetType().GetProperty("Item");
                int count = (int)(AccessTools.Field(textures.GetType(), "_maxTextures")?.GetValue(textures) ?? 2);
                bool reach = Read(_current, "GraphicsProfile").ToString() == "Reach";
                for (int i = 0; i < count; i++)
                {
                    var index = new object[] { i };
                    var texture = textureItem.GetValue(textures, index);
                    if (texture == null) continue;
                    var sampler = samplerItem.GetValue(samplers, index);
                    string u = Read(sampler, "AddressU").ToString(), v = Read(sampler, "AddressV").ToString();
                    int w = (int)(texture.GetType().GetProperty("Width")?.GetValue(texture) ?? 0);
                    int h = (int)(texture.GetType().GetProperty("Height")?.GetValue(texture) ?? 0);
                    bool invalid = reach && ((w & (w - 1)) != 0 || (h & (h - 1)) != 0) && (u != "Clamp" || v != "Clamp");
                    StubLogger.Info($"Graphics: {stage} slot={i} texture={texture.GetType().Name} size={w}x{h} U={u} V={v} incompatible={invalid}");
                    if (repair && invalid && i >= 2) textureItem.SetValue(textures, null, index);
                }
            }
            catch (Exception ex) { StubLogger.Warn("Graphics: binding inspection incomplete: " + ex.Message); }
        }

        internal static void BeginFrame()
        {
            AbortFrame = _rendered = false;
            if (_device == null) return;
            try
            {
                ObserveFocus(_active());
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
                try
                {
                    var adapter = Read(device, "Adapter");
                    var mode = Read(adapter, "CurrentDisplayMode");
                    StubLogger.Info($"Graphics: adapter={Read(adapter,"Description")} profile={Read(device,"GraphicsProfile")} displayMode={Read(mode,"Width")}x{Read(mode,"Height")}");
                }
                catch (Exception ex) { StubLogger.Warn("Graphics: adapter details unavailable: " + ex.Message); }
            }
            catch (Exception ex)
            {
                if (!_monitorWarning) StubLogger.Warn("Graphics: device monitoring failed: " + ex.Message);
                _monitorWarning = true;
            }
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
                _fullscreen = (bool)Read(p, "IsFullScreen");
                var v = AccessTools.Property(device.GetType(), "Viewport").GetValue(device);
                _display = $"backbuffer={Read(p,"BackBufferWidth")}x{Read(p,"BackBufferHeight")} fullscreen={_fullscreen} viewport={Read(v,"Width")}x{Read(v,"Height")}";
                try { _display += " interval=" + Read(p, "PresentationInterval"); } catch { }
            }
            catch { _fullscreen = true; _display = "display=unavailable"; }
            StubLogger.Info($"Graphics: {reason} {Context()}");
        }
        private static object Read(object obj, string name) => obj.GetType().GetProperty(name).GetValue(obj);

        private static bool ShouldAbort()
        {
            if (_rendered && Recovery.Stale) AbortFrame = true;
            if (AbortFrame && _rendered)
            {
                // Last resort if target setup or restoration itself failed. Only touch
                // a live device; never present the incomplete image, even on failure.
                try { if (Ready) _backbuffer(); }
                catch (Exception ex) { StubLogger.Warn("Graphics: backbuffer restore failed: " + ex.Message); }
            }
            return AbortFrame;
        }

        // XNA calls Main.EndDraw even after DoDraw returns early (including WM_PAINT).
        // The existing EndDraw pacing postfix still runs when Harmony skips the original.
        private static bool AllowPresentation() => !AbortFrame;

        internal static void Abort() => AbortFrame = true;
        internal static void MarkRendered() => _rendered = true;
        internal static void EndFrame(bool success)
        {
            if (!success && DrawSettings != null && DrawSettings.EnableRtStagger)
                InspectBindings(_rendered ? "draw failure after world entry" : "draw failure before world entry");
            if (!_rendered || AbortFrame) return;
            if (!success) Recovery.Invalidate();
            else if (Recovery.CompleteFrame()) StubLogger.Info(Recovery.Disabled
                ? "Graphics: world redraws remain on vanilla for this session." : "Graphics: world redraws resumed.");
        }
    }
}
