#nullable disable
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq.Expressions;
using HarmonyLib;

namespace TerrariaFpsStub
{
    // Advance from the previous deadline so e.g. 60 Hz on a 144 Hz display doesn't become 48 Hz.
    internal struct HudClock
    {
        private int _rate;
        private double _next;

        internal bool Refresh(long now, int rate)
        {
            if (rate <= 0) { _rate = 0; return true; }
            if (_rate == rate && now < _next) return false;
            double step = (double)Stopwatch.Frequency / rate;
            _next = (_rate != rate || now >= _next + step ? now : _next) + step;
            _rate = rate;
            return true;
        }
    }

    // DrawInterface also processes input. Only reuse isolated, deferred sprite ranges, never
    // skip the interface loop or switch render targets. XNA still submits the HUD every frame.
    internal static class HudRefreshHooks
    {
        private static RuntimeSettings _settings;
        private static Func<Batch> _read;
        private static Action<int> _commit;
        private static Layer _bars, _hotbar, _buffs, _info, _chat;
        private static HudClock _clock;
        private static int _frame, _generation, _rate;
        private static bool _enabled, _refresh, _menu;
        private static long _windowStart;
        private static int _frames, _ticks, _hudReplays, _chatReplays;

        #pragma warning disable CS0649 // Populated by the compiled MemberInit expression below.
        private struct Batch
        {
            public Array Sprites, Textures;
            public int Count, Position, Width, Height, MouseX, MouseY;
            public float Scale;
            public bool Eligible, ChatOpen;
        }

        #pragma warning restore CS0649

        private sealed class Layer
        {
            internal readonly Array Sprites, Textures;
            internal int Count, Frame;
            internal Batch Before;
            internal void Clear()
            {
                Array.Clear(Textures, 0, Count);
                Count = 0;
                Before = default;
            }

            internal Layer(Type batch)
            {
                const int capacity = 1024;
                Sprites = Array.CreateInstance(AccessTools.Field(batch, "spriteQueue").FieldType.GetElementType(), capacity);
                Textures = Array.CreateInstance(AccessTools.Field(batch, "spriteTextures").FieldType.GetElementType(), capacity);
            }
        }

        internal static bool Install(Harmony harmony, Type main, RuntimeSettings settings)
        {
            var applied = new List<(MethodBase Target, MethodInfo Patch)>();
            void ApplyPatch(MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod transpiler = null)
            {
                if (target == null) throw new MissingMethodException("Missing HUD refresh target method.");
                harmony.Patch(target, prefix: prefix, postfix: postfix, transpiler: transpiler);
                if (prefix?.method != null) applied.Add((target, prefix.method));
                if (postfix?.method != null) applied.Add((target, postfix.method));
                if (transpiler?.method != null) applied.Add((target, transpiler.method));
            }

            try
            {
                // Bind the XNA 4 deferred queue once. No reflection or per-sprite hooks during play.
                MemberExpression Field(string name) => Expression.Field(null, AccessTools.Field(main, name));
                var batch = Field("spriteBatch");
                MemberExpression Slot(string name) => Expression.Field(batch, name);
                var input = main.Assembly.GetType("Terraria.GameInput.PlayerInput", true);
                Expression eligible = Expression.AndAlso(Slot("inBeginEndPair"), Expression.Equal(
                    Expression.Convert(Slot("spriteSortMode"), typeof(int)), Expression.Constant(0)));
                foreach (string flag in new[] { "playerInventory", "ingameOptionsWindow", "inFancyUI", "hideUI", "mapFullscreen" })
                    eligible = Expression.AndAlso(eligible, Expression.Not(Field(flag)));
                eligible = Expression.AndAlso(eligible, Expression.Not(Expression.Property(null, input, "UsingGamepad")));
                MemberBinding Bind(string name, Expression value) => Expression.Bind(typeof(Batch).GetField(name), value);
                _read = Expression.Lambda<Func<Batch>>(Expression.MemberInit(Expression.New(typeof(Batch)),
                    Bind(nameof(Batch.Sprites), Slot("spriteQueue")), Bind(nameof(Batch.Textures), Slot("spriteTextures")),
                    Bind(nameof(Batch.Count), Slot("spriteQueueCount")), Bind(nameof(Batch.Position), Slot("vertexBufferPosition")),
                    Bind(nameof(Batch.Width), Field("screenWidth")), Bind(nameof(Batch.Height), Field("screenHeight")),
                    Bind(nameof(Batch.MouseX), Field("mouseX")), Bind(nameof(Batch.MouseY), Field("mouseY")),
                    Bind(nameof(Batch.Scale), Expression.Property(null, main, "UIScale")), Bind(nameof(Batch.ChatOpen), Field("drawingPlayerChat")),
                    Bind(nameof(Batch.Eligible), eligible))).Compile();
                var count = Expression.Parameter(typeof(int));
                _commit = Expression.Lambda<Action<int>>(Expression.Assign(Slot("spriteQueueCount"), count), count).Compile();
                _bars = new Layer(batch.Type);
                _hotbar = new Layer(batch.Type);
                _buffs = new Layer(batch.Type);
                _info = new Layer(batch.Type);
                _chat = new Layer(batch.Type);
                var animation = new HarmonyMethod(typeof(HudRefreshHooks), nameof(LimitAnimation));
                ApplyPatch(AccessTools.Method(main, "DrawMenu"), transpiler: animation);
                ApplyPatch(AccessTools.Method(main, "DrawInventory"), transpiler: animation);
                ApplyPatch(AccessTools.Method(main.Assembly.GetType("Terraria.UI.CoinSlot", true), "UpdateSlotAnims"),
                    prefix: new HarmonyMethod(typeof(HudRefreshHooks), nameof(Advance)));
                ApplyPatch(AccessTools.Method(main, "DrawSettingButton"), transpiler: animation);
                ApplyPatch(AccessTools.Method(main.Assembly.GetType("Terraria.IngameOptions", true), "Draw"), transpiler: animation);
                ApplyPatch(AccessTools.Method(main, "DrawPlayerChat"),
                    prefix: new HarmonyMethod(typeof(HudRefreshHooks), nameof(ChatStart)),
                    postfix: new HarmonyMethod(typeof(HudRefreshHooks), nameof(ChatEnd)),
                    transpiler: animation);
                void Patch(Type type, string method, string prefix)
                {
                    var target = AccessTools.Method(type, method, Type.EmptyTypes) ?? throw new MissingMethodException(type.FullName, method);
                    ApplyPatch(target,
                        prefix: new HarmonyMethod(typeof(HudRefreshHooks), prefix),
                        postfix: new HarmonyMethod(typeof(HudRefreshHooks), nameof(Capture)),
                        transpiler: prefix == nameof(Hotbar) ? animation : null);
                }
                Patch(Field("ResourceSetsManager").Type, "Draw", nameof(Bars));
                Patch(main, "GUIHotbarDrawInner", nameof(Hotbar));
                Patch(main, "DrawInterface_Resources_Buffs", nameof(Buffs));
                Patch(main, "DrawInfoAccs", nameof(Info));
                _settings = settings;
                return true;
            }
            catch (Exception ex)
            {
                for (int i = applied.Count - 1; i >= 0; i--)
                {
                    try { harmony.Unpatch(applied[i].Target, applied[i].Patch); } catch { }
                }
                _settings = null;
                _read = null;
                _commit = null;
                _bars = _hotbar = _buffs = _info = _chat = null;
                _enabled = false;
                StubLogger.Warn("UI refresh limit unavailable: " + ex.Message);
                return false;
            }
        }

        internal static void Invalidate()
        {
            _bars?.Clear();
            _hotbar?.Clear();
            _buffs?.Clear();
            _info?.Clear();
            _chat?.Clear();
            _clock = default;
        }

        internal static void BeginFrame(long now)
        {
            if (_settings == null || (!_enabled && _settings.UiFps == 0)) return;
            int rate = _settings.UiFps;
            var recovery = GraphicsDeviceHooks.Recovery;
            bool menu = _settings.IsInGameMenu;
            bool active = rate > 0 && _settings.IsGameFocused && !recovery.IsRecovering;
            int generation = recovery.Generation;
            if (_enabled != active || generation != _generation || menu != _menu || rate != _rate)
            {
                _bars.Clear();
                _hotbar.Clear();
                _buffs.Clear();
                _info.Clear();
                _chat.Clear();
                _clock = default;
                _windowStart = now;
                _frames = _ticks = _hudReplays = _chatReplays = 0;
            }
            _generation = generation;
            _menu = menu;
            _rate = rate;
            _enabled = active;
            _refresh = _clock.Refresh(now, active ? rate : 0);
            _frame++;
            if (active)
            {
                _frames++;
                if (_refresh) _ticks++;
            }
        }

        // The gameplay profiler excludes menus. Keep a matching wall-clock window here so
        // the title screen can be checked even when detailed profiling is off.
        internal static void Report(long now)
        {
            if (!_enabled || _frames == 0 || now <= _windowStart) return;
            double seconds = (now - _windowStart) / (double)Stopwatch.Frequency;
            StubLogger.Info($"Prof.UI: menu={_menu} limit={_rate} renderFps={_frames / seconds:F1} clockHz={_ticks / seconds:F1} " +
                $"frames={_frames} ticks={_ticks} hudReplays={_hudReplays} chatReplays={_chatReplays}");
            _windowStart = now;
            _frames = _ticks = _hudReplays = _chatReplays = 0;
        }

        // Only gate the animation delta. Hit testing, slider changes, typing and clicks run as usual.
        private static bool Advance() => !_enabled || _refresh;
        private static float ScaleStep(float step) => Advance() ? step : 0f;
        private static int BlinkStep() => Advance() ? 1 : 0;

        // Guard just the two self-contained logo animation blocks, not DrawMenu itself.
        // Leave drawing, background movement, focus, input and cursor outside the branches.
        private static void GuardLogo(List<CodeInstruction> code, ILGenerator il, string startField, string endField)
        {
            int start = code.FindIndex(c => c.opcode == OpCodes.Ldsfld && (c.operand as FieldInfo)?.Name == startField);
            int end = code.FindLastIndex(c => (c.opcode == OpCodes.Stfld || c.opcode == OpCodes.Stsfld) &&
                (c.operand as FieldInfo)?.Name == endField);
            if (start < 0 || end <= start || end + 1 >= code.Count || !code[start + 1].Branches(out _))
                throw new InvalidOperationException("Unexpected title animation: " + startField);
            var skip = il.DefineLabel();
            code[end + 1].labels.Add(skip);
            var check = CodeInstruction.Call(typeof(HudRefreshHooks), nameof(Advance)).MoveLabelsFrom(code[start]);
            code.Insert(start, check);
            code.Insert(start + 1, new CodeInstruction(OpCodes.Brfalse, skip));
        }

        private static IEnumerable<CodeInstruction> LimitAnimation(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
        {
            var code = new List<CodeInstruction>(instructions);
            bool menu = original.Name == "DrawMenu";
            bool inventory = original.Name == "DrawInventory";
            if (menu)
            {
                GuardLogo(code, generator, "remixWorldGen", "logoScaleSpeed");
                GuardLogo(code, generator, "dayTime", "LogoT");
            }
            int scales = 0, blinks = 0;
            for (int i = 2; i + 1 < code.Count; i++)
            {
                var op = code[i];
                if (op.opcode == OpCodes.Ldc_I4_1 && code[i - 1].opcode == OpCodes.Ldfld &&
                    (code[i - 1].operand as FieldInfo)?.Name == "textBlinkerCount" && code[i + 1].opcode == OpCodes.Add)
                {
                    op.opcode = OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(HudRefreshHooks), nameof(BlinkStep));
                    blinks++;
                    continue;
                }
                if (op.opcode != OpCodes.Add && op.opcode != OpCodes.Sub) continue;
                if (inventory)
                {
                    if (code[i + 1].opcode != OpCodes.Stsfld || code[i - 2].opcode != OpCodes.Ldsfld ||
                        code[i - 2].operand != code[i + 1].operand || code[i - 1].opcode != OpCodes.Ldc_R4) continue;
                    string field = ((FieldInfo)code[i + 1].operand).Name;
                    if (field != "armorAlpha" && field != "craftingAlpha" && field != "reforgeScale") continue;
                }
                else
                {
                    if (code[i + 1].opcode != OpCodes.Stind_R4 || code[i - 2].opcode != OpCodes.Ldind_R4) continue;
                    if (original.Name == "DrawSettingButton")
                    {
                        if (!(code[i - 1].operand is float step) || step != 0.02f) continue;
                    }
                    else if (i < 6 || !(code[i - 6].operand is FieldInfo array) ||
                        (array.Name != "leftScale" && array.Name != "rightScale" && array.Name != "hotbarScale" &&
                         array.Name != "menuItemScale")) continue;
                }
                code.Insert(i++, CodeInstruction.Call(typeof(HudRefreshHooks), nameof(ScaleStep)));
                scales++;
            }
            bool chat = original.Name == "DrawPlayerChat";
            if (blinks != (menu ? 4 : chat ? 1 : 0) || scales != (inventory ? 6 : chat ? 0 : original.Name == "Draw" ? 4 : 2))
                throw new InvalidOperationException("Unexpected animation code in " + original.Name + ": " + scales + "/" + blinks);
            return code;
        }

        // DrawPlayerChat owns IME and clickable snippets. Let it run, then retain only the
        // scheduled visual update in the deferred queue. Never reuse across opening/closing chat.
        private static void ChatStart(out Batch __state)
        {
            __state = default;
            if (!_enabled) return;
            try { __state = _read(); }
            catch (Exception ex) { Disable(ex); }
        }

        private static void ChatEnd(Batch __state)
        {
            if (!__state.Eligible || !_enabled) return;
            try
            {
                var after = _read();
                if (!Compatible(__state, after) || __state.Position != after.Position || after.Count < __state.Count) return;
                if (CanReplay(_chat, __state))
                {
                    Replay(_chat, __state);
                    int end = __state.Count + _chat.Count;
                    if (after.Count > end) Array.Clear(after.Textures, end, after.Count - end);
                }
                else
                {
                    _chat.Clear();
                    _chat.Before = __state;
                    Capture(_chat);
                }
                _chat.Frame = _frame;
            }
            catch (Exception ex) { Disable(ex); }
        }

        private static bool Compatible(Batch a, Batch b) => b.Eligible && a.Width == b.Width && a.Height == b.Height &&
            a.Scale == b.Scale && a.ChatOpen == b.ChatOpen && a.Sprites == b.Sprites && a.Textures == b.Textures;

        private static bool CanReplay(Layer layer, Batch b) => !_refresh && layer.Frame == _frame - 1 &&
            layer.Count > 0 && Compatible(layer.Before, b) && b.Count + layer.Count <= b.Sprites.Length &&
            b.Count + layer.Count <= b.Textures.Length;

        private static void Replay(Layer layer, Batch b)
        {
            Array.Copy(layer.Sprites, 0, b.Sprites, b.Count, layer.Count);
            Array.Copy(layer.Textures, 0, b.Textures, b.Count, layer.Count);
            _commit(b.Count + layer.Count);
            if (layer == _chat) _chatReplays++; else _hudReplays++;
        }

        private static bool Bars(out Layer __state) => Begin(_bars, out __state);
        private static bool Hotbar(out Layer __state) => Begin(_hotbar, out __state);
        private static bool Buffs(out Layer __state) => Begin(_buffs, out __state);
        private static bool Info(out Layer __state) => Begin(_info, out __state);

        private static bool Begin(Layer layer, out Layer state)
        {
            state = null;
            if (!_enabled) return true;
            try
            {
                var b = _read();
                // These layers implement hover tooltips, item selection and right-click buff removal in Draw.
                // Convert right-anchored screen width into Terraria's scaled UI coordinate space (b.Width / b.Scale)
                // so hit zones remain accurate when UIScale != 1.0.
                float scaledWidth = b.Scale > 0f ? b.Width / b.Scale : b.Width;
                if (!b.Eligible
                    || (layer == _bars && ((b.MouseX >= scaledWidth - 420f && b.MouseY < 150) || (b.MouseX >= scaledWidth - 90f && b.MouseY < 340)))
                    || (layer == _hotbar && b.MouseY < 90 && b.MouseX < 640)
                    || (layer == _buffs && b.MouseX < 480 && b.MouseY >= 68 && b.MouseY < 340)
                    || (layer == _info && b.MouseX >= scaledWidth - 360f))
                    return true;
                bool replay = CanReplay(layer, b);
                layer.Frame = _frame;
                if (replay)
                {
                    Replay(layer, b);
                    return false;
                }
                layer.Clear();
                layer.Before = b;
                state = layer;
            }
            catch (Exception ex) { Disable(ex); }
            return true;
        }

        private static void Capture(Layer __state)
        {
            if (__state == null) return;
            try
            {
                var before = __state.Before;
                var after = _read();
                int count = after.Count - before.Count;
                // A flush or queue resize makes this range unsafe to reuse.
                if (!after.Eligible || before.Position != after.Position || before.Sprites != after.Sprites ||
                    before.Textures != after.Textures || count <= 0 || count > __state.Sprites.Length) return;
                Array.Copy(after.Sprites, before.Count, __state.Sprites, 0, count);
                Array.Copy(after.Textures, before.Count, __state.Textures, 0, count);
                __state.Count = count;
            }
            catch (Exception ex) { Disable(ex); }
        }

        private static void Disable(Exception ex)
        {
            _enabled = false;
            _settings.HookStatus = "Active (degraded: UI refresh limit unavailable)";
            _settings = null;
            StubLogger.Warn("UI refresh limit disabled: " + ex.Message);
        }
    }
}
