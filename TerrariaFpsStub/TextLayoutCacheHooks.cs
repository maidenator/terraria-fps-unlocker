using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Installs zero-allocation Harmony transpilers on:
    /// 1. ReLogic.Graphics.DynamicSpriteFont.MeasureString(string)
    /// 2. Terraria.UI.Chat.ChatManager.GetStringSize(DynamicSpriteFont, string, Vector2, float)
    ///
    /// Why transpilers instead of Harmony prefixes with `ref object __result`?
    /// `Microsoft.Xna.Framework.Vector2` is a value type not referenced by TerrariaFpsStub at compile time.
    /// Using a transpiler constructs `Vector2(w, h)` directly on the evaluation stack without boxing,
    /// keeping cache hits 100% allocation-free.
    ///
    /// Note: `ChatManager.ParseMessage` returns a mutable `List<TextSnippet>` that multiple callers
    /// mutate in place (e.g. `ConvertNormalSnippets`, `Main.GetInputText`, `LegacyChatMonitor`), so we
    /// cache `ChatManager.GetStringSize` (which wraps `ParseMessage` + `LayoutSnippets` and returns an
    /// immutable `Vector2`) instead of sharing mutable snippet lists.
    ///
    /// Cache invalidation: postfixes on `DynamicSpriteFont.SetPages` and `LanguageManager.SetLanguage`
    /// bump a volatile generation counter so font/resource-pack/language switches clear stale entries.
    /// </summary>
    internal static class TextLayoutCacheHooks
    {
        private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const int MaxTrackedFonts = 16;

        private static readonly TextLayoutCache _cache = new TextLayoutCache(TextLayoutCache.DefaultCapacity);
        private static readonly object[] _fonts = new object[MaxTrackedFonts];
        private static int _fontCount;

        // Main-thread guard: set true during Install() on the game thread; background threads bypass cache safely.
        [ThreadStatic]
        private static bool _isMainThread;

        private static int _invalidationGeneration;
        private static int _seenGeneration;

        private static bool _installed;
        private static bool _measureStringPatched;
        private static bool _getStringSizePatched;

        // Cached XNA Vector2 reflection members for IL transpilation (used at patch time only)
        private static Type _vector2Type;
        private static ConstructorInfo _vector2Ctor;
        private static FieldInfo _vector2X;
        private static FieldInfo _vector2Y;

        public static bool Installed => _installed;
        public static bool MeasureStringPatched => _measureStringPatched;
        public static bool GetStringSizePatched => _getStringSizePatched;

        public static long MeasureHits => _cache.MeasureHits;
        public static long MeasureMisses => _cache.MeasureMisses;
        public static long SizeHits => _cache.SizeHits;
        public static long SizeMisses => _cache.SizeMisses;

        public static void Reset()
        {
            Interlocked.Increment(ref _invalidationGeneration);
        }

        public static void ResetStats()
        {
            _cache.ResetStats();
        }

        public static string FormatDiagnostics()
        {
            long mh = _cache.MeasureHits;
            long mm = _cache.MeasureMisses;
            long mt = mh + mm;
            double mp = mt > 0 ? (mh * 100.0 / mt) : 0.0;

            long sh = _cache.SizeHits;
            long sm = _cache.SizeMisses;
            long st = sh + sm;
            double sp = st > 0 ? (sh * 100.0 / st) : 0.0;

            return $"TextCache: measure={mh}/{mt} ({mp:F1}%), size={sh}/{st} ({sp:F1}%)";
        }

        public static void Install(Harmony harmony, Assembly terrariaAssembly)
        {
            if (_installed || harmony == null || terrariaAssembly == null) return;

            try
            {
                _isMainThread = true;

                Type dsfType = ResolveDynamicSpriteFontType(terrariaAssembly);
                if (dsfType == null)
                {
                    StubLogger.Warn("TextLayoutCache: ReLogic.Graphics.DynamicSpriteFont not found; skipped.");
                    return;
                }

                MethodInfo measureString = dsfType.GetMethod(
                    "MeasureString",
                    InstAny,
                    null,
                    new[] { typeof(string) },
                    null);

                if (measureString == null)
                {
                    StubLogger.Warn("TextLayoutCache: DynamicSpriteFont.MeasureString(string) not found; skipped.");
                    return;
                }

                _vector2Type = measureString.ReturnType;
                _vector2Ctor = _vector2Type?.GetConstructor(new[] { typeof(float), typeof(float) });
                _vector2X = _vector2Type?.GetField("X", InstAny);
                _vector2Y = _vector2Type?.GetField("Y", InstAny);

                if (_vector2Type == null || _vector2Ctor == null || _vector2X == null || _vector2Y == null)
                {
                    StubLogger.Warn("TextLayoutCache: Vector2 constructor/fields not found; skipped.");
                    return;
                }

                // 1. Patch DynamicSpriteFont.MeasureString(string)
                try
                {
                    harmony.Patch(
                        measureString,
                        transpiler: new HarmonyMethod(typeof(TextLayoutCacheHooks), nameof(MeasureStringTranspiler)));
                    _measureStringPatched = true;
                }
                catch (Exception ex)
                {
                    StubLogger.Warn($"TextLayoutCache: failed to patch MeasureString ({ex.Message}).");
                }

                // 2. Patch ChatManager.GetStringSize(DynamicSpriteFont, string, Vector2, float)
                Type chatManagerType = terrariaAssembly.GetType("Terraria.UI.Chat.ChatManager", throwOnError: false);
                if (chatManagerType != null)
                {
                    MethodInfo getStringSize = chatManagerType.GetMethod(
                        "GetStringSize",
                        StaticAny,
                        null,
                        new[] { dsfType, typeof(string), _vector2Type, typeof(float) },
                        null);

                    if (getStringSize != null)
                    {
                        try
                        {
                            harmony.Patch(
                                getStringSize,
                                transpiler: new HarmonyMethod(typeof(TextLayoutCacheHooks), nameof(GetStringSizeTranspiler)));
                            _getStringSizePatched = true;
                        }
                        catch (Exception ex)
                        {
                            StubLogger.Warn($"TextLayoutCache: failed to patch ChatManager.GetStringSize ({ex.Message}).");
                        }
                    }
                    else
                    {
                        StubLogger.Warn("TextLayoutCache: ChatManager.GetStringSize(DynamicSpriteFont, string, Vector2, float) not found.");
                    }
                }

                // 3. Invalidation hooks for font reload (SetPages) and language change (SetLanguage)
                int invalidationHooks = 0;
                if (_measureStringPatched || _getStringSizePatched)
                {
                    var invalidatePostfix = new HarmonyMethod(typeof(TextLayoutCacheHooks), nameof(InvalidatePostfix));

                    MethodInfo setPages = dsfType.GetMethod("SetPages", InstAny);
                    if (setPages != null)
                    {
                        try
                        {
                            harmony.Patch(setPages, postfix: invalidatePostfix);
                            invalidationHooks++;
                        }
                        catch (Exception ex)
                        {
                            StubLogger.Warn($"TextLayoutCache: could not hook SetPages ({ex.Message}).");
                        }
                    }

                    Type langMgrType = terrariaAssembly.GetType("Terraria.Localization.LanguageManager", throwOnError: false);
                    if (langMgrType != null)
                    {
                        foreach (MethodInfo m in langMgrType.GetMethods(InstAny | BindingFlags.DeclaredOnly))
                        {
                            if (m.Name != "SetLanguage") continue;
                            try
                            {
                                harmony.Patch(m, postfix: invalidatePostfix);
                                invalidationHooks++;
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                _installed = _measureStringPatched || _getStringSizePatched;
                StubLogger.Info(
                    $"TextLayoutCache: installed (measureString={_measureStringPatched}, " +
                    $"getStringSize={_getStringSizePatched}, invalidationHooks={invalidationHooks}, " +
                    $"capacity={_cache.Capacity}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"TextLayoutCache: failed to install ({ex.Message}).");
            }
        }

        private static Type ResolveDynamicSpriteFontType(Assembly terrariaAssembly)
        {
            // Preferred: inspect Terraria.GameContent.FontAssets field generic argument (triggers ReLogic load if needed)
            try
            {
                Type fontAssetsType = terrariaAssembly.GetType("Terraria.GameContent.FontAssets", throwOnError: false);
                if (fontAssetsType != null)
                {
                    foreach (FieldInfo f in fontAssetsType.GetFields(StaticAny))
                    {
                        Type ft = f.FieldType;
                        if (ft.IsArray) ft = ft.GetElementType();
                        if (ft != null && ft.IsGenericType)
                        {
                            foreach (Type ga in ft.GetGenericArguments())
                            {
                                if (ga.FullName == "ReLogic.Graphics.DynamicSpriteFont")
                                    return ga;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            // Fallback: scan loaded assemblies
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type t = asm.GetType("ReLogic.Graphics.DynamicSpriteFont", throwOnError: false);
                    if (t != null) return t;
                }
                catch
                {
                }
            }

            return null;
        }

        // --- Harmony Transpilers (zero boxing on Vector2 return values) ---

        private static IEnumerable<CodeInstruction> MeasureStringTranspiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator il)
        {
            var code = new List<CodeInstruction>(instructions);
            if (code.Count == 0 || _vector2Type == null) return code;

            MethodInfo tryGet = typeof(TextLayoutCacheHooks).GetMethod(
                nameof(TryGetMeasure), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo store = typeof(TextLayoutCacheHooks).GetMethod(
                nameof(StoreMeasure), BindingFlags.Static | BindingFlags.NonPublic);

            LocalBuilder locW = il.DeclareLocal(typeof(float));
            LocalBuilder locH = il.DeclareLocal(typeof(float));
            LocalBuilder locRes = il.DeclareLocal(_vector2Type);
            Label missLabel = il.DefineLabel();

            // Move any labels on original instruction 0 to the miss target
            code[0].labels.Add(missLabel);

            var prefix = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldloca, locW),
                new CodeInstruction(OpCodes.Ldloca, locH),
                new CodeInstruction(OpCodes.Call, tryGet),
                new CodeInstruction(OpCodes.Brfalse, missLabel),
                new CodeInstruction(OpCodes.Ldloc, locW),
                new CodeInstruction(OpCodes.Ldloc, locH),
                new CodeInstruction(OpCodes.Newobj, _vector2Ctor),
                new CodeInstruction(OpCodes.Ret)
            };

            var output = new List<CodeInstruction>(code.Count + 24);
            output.AddRange(prefix);

            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction ci = code[i];
                if (ci.opcode == OpCodes.Ret)
                {
                    var stRes = new CodeInstruction(OpCodes.Stloc, locRes);
                    stRes.labels.AddRange(ci.labels);
                    stRes.blocks.AddRange(ci.blocks);

                    output.Add(stRes);
                    output.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    output.Add(new CodeInstruction(OpCodes.Ldarg_1));
                    output.Add(new CodeInstruction(OpCodes.Ldloca, locRes));
                    output.Add(new CodeInstruction(OpCodes.Ldfld, _vector2X));
                    output.Add(new CodeInstruction(OpCodes.Ldloca, locRes));
                    output.Add(new CodeInstruction(OpCodes.Ldfld, _vector2Y));
                    output.Add(new CodeInstruction(OpCodes.Call, store));
                    output.Add(new CodeInstruction(OpCodes.Ldloc, locRes));
                    output.Add(new CodeInstruction(OpCodes.Ret));
                }
                else
                {
                    output.Add(ci);
                }
            }

            return output;
        }

        private static IEnumerable<CodeInstruction> GetStringSizeTranspiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator il)
        {
            var code = new List<CodeInstruction>(instructions);
            if (code.Count == 0 || _vector2Type == null) return code;

            MethodInfo tryGet = typeof(TextLayoutCacheHooks).GetMethod(
                nameof(TryGetStringSize), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo store = typeof(TextLayoutCacheHooks).GetMethod(
                nameof(StoreStringSize), BindingFlags.Static | BindingFlags.NonPublic);

            LocalBuilder locW = il.DeclareLocal(typeof(float));
            LocalBuilder locH = il.DeclareLocal(typeof(float));
            LocalBuilder locRes = il.DeclareLocal(_vector2Type);
            Label missLabel = il.DefineLabel();

            code[0].labels.Add(missLabel);

            var prefix = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)2),
                new CodeInstruction(OpCodes.Ldfld, _vector2X),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)2),
                new CodeInstruction(OpCodes.Ldfld, _vector2Y),
                new CodeInstruction(OpCodes.Ldarg_3),
                new CodeInstruction(OpCodes.Ldloca, locW),
                new CodeInstruction(OpCodes.Ldloca, locH),
                new CodeInstruction(OpCodes.Call, tryGet),
                new CodeInstruction(OpCodes.Brfalse, missLabel),
                new CodeInstruction(OpCodes.Ldloc, locW),
                new CodeInstruction(OpCodes.Ldloc, locH),
                new CodeInstruction(OpCodes.Newobj, _vector2Ctor),
                new CodeInstruction(OpCodes.Ret)
            };

            var output = new List<CodeInstruction>(code.Count + 28);
            output.AddRange(prefix);

            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction ci = code[i];
                if (ci.opcode == OpCodes.Ret)
                {
                    var stRes = new CodeInstruction(OpCodes.Stloc, locRes);
                    stRes.labels.AddRange(ci.labels);
                    stRes.blocks.AddRange(ci.blocks);

                    output.Add(stRes);
                    output.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    output.Add(new CodeInstruction(OpCodes.Ldarg_1));
                    output.Add(new CodeInstruction(OpCodes.Ldarga_S, (byte)2));
                    output.Add(new CodeInstruction(OpCodes.Ldfld, _vector2X));
                    output.Add(new CodeInstruction(OpCodes.Ldarga_S, (byte)2));
                    output.Add(new CodeInstruction(OpCodes.Ldfld, _vector2Y));
                    output.Add(new CodeInstruction(OpCodes.Ldarg_3));
                    output.Add(new CodeInstruction(OpCodes.Ldloca, locRes));
                    output.Add(new CodeInstruction(OpCodes.Ldfld, _vector2X));
                    output.Add(new CodeInstruction(OpCodes.Ldloca, locRes));
                    output.Add(new CodeInstruction(OpCodes.Ldfld, _vector2Y));
                    output.Add(new CodeInstruction(OpCodes.Call, store));
                    output.Add(new CodeInstruction(OpCodes.Ldloc, locRes));
                    output.Add(new CodeInstruction(OpCodes.Ret));
                }
                else
                {
                    output.Add(ci);
                }
            }

            return output;
        }

        // --- Hot-path cache helpers called from transpiled IL (zero allocation) ---

        private static void InvalidatePostfix()
        {
            Interlocked.Increment(ref _invalidationGeneration);
        }

        private static bool TryGetMeasure(object font, string text, out float width, out float height)
        {
            if (!_isMainThread || font == null || string.IsNullOrEmpty(text))
            {
                width = 0f;
                height = 0f;
                return false;
            }

            SyncGeneration();
            int fontId = GetFontId(font);
            if (fontId < 0)
            {
                width = 0f;
                height = 0f;
                return false;
            }

            return _cache.TryGetMeasure(fontId, text, out width, out height);
        }

        private static void StoreMeasure(object font, string text, float width, float height)
        {
            if (!_isMainThread || font == null || string.IsNullOrEmpty(text))
                return;

            SyncGeneration();
            int fontId = GetFontId(font);
            if (fontId >= 0)
                _cache.StoreMeasure(fontId, text, width, height);
        }

        private static bool TryGetStringSize(
            object font,
            string text,
            float scaleX,
            float scaleY,
            float maxWidth,
            out float width,
            out float height)
        {
            if (!_isMainThread || font == null || string.IsNullOrEmpty(text))
            {
                width = 0f;
                height = 0f;
                return false;
            }

            SyncGeneration();
            int fontId = GetFontId(font);
            if (fontId < 0)
            {
                width = 0f;
                height = 0f;
                return false;
            }

            return _cache.TryGetStringSize(fontId, text, scaleX, scaleY, maxWidth, out width, out height);
        }

        private static void StoreStringSize(
            object font,
            string text,
            float scaleX,
            float scaleY,
            float maxWidth,
            float width,
            float height)
        {
            if (!_isMainThread || font == null || string.IsNullOrEmpty(text))
                return;

            SyncGeneration();
            int fontId = GetFontId(font);
            if (fontId >= 0)
                _cache.StoreStringSize(fontId, text, scaleX, scaleY, maxWidth, width, height);
        }

        private static void SyncGeneration()
        {
            int gen = Volatile.Read(ref _invalidationGeneration);
            if (gen != _seenGeneration)
            {
                _seenGeneration = gen;
                _cache.Clear();
                Array.Clear(_fonts, 0, _fontCount);
                _fontCount = 0;
            }
        }

        private static int GetFontId(object font)
        {
            int count = _fontCount;
            for (int i = 0; i < count; i++)
            {
                if (ReferenceEquals(_fonts[i], font))
                    return i;
            }

            if (count < MaxTrackedFonts)
            {
                _fonts[count] = font;
                _fontCount = count + 1;
                return count;
            }

            return -1;
        }
    }
}
