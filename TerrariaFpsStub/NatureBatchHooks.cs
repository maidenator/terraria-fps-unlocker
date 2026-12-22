using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Harmony hook on Terraria.GameContent.Drawing.NextNatureRenderer.DrawWithoutShader
    /// that stably partitions _entries into [base nature entries, glowmask entries] before
    /// SpriteBatch iterates them. Eliminates per-tile D3D9 texture switches in Ash Wood
    /// forests (Ash Vines & Ash Trees in Hell) with zero per-frame allocations.
    /// </summary>
    internal static class NatureBatchHooks
    {
        private interface INatureBatcher
        {
            int Partition(object renderer);
        }

        private sealed class NatureBatcherAdapter<TEntry> : INatureBatcher
        {
            private readonly Func<object, List<TEntry>> _getEntries;
            private readonly NatureEntryPartitioner<TEntry> _partitioner;

            public NatureBatcherAdapter(FieldInfo entriesField, FieldInfo isGlowMaskField)
            {
                _getEntries = BuildEntriesGetter<TEntry>(entriesField);
                _partitioner = new NatureEntryPartitioner<TEntry>(BuildIsGlowMaskGetter<TEntry>(isGlowMaskField));
            }

            public int Partition(object renderer)
            {
                if (renderer == null) return 0;
                List<TEntry> entries = _getEntries(renderer);
                return _partitioner.Partition(entries);
            }
        }

        private static bool _installed;
        private static bool _faulted;
        private static INatureBatcher _batcher;

        public static bool Installed => _installed;

        public static void Install(Harmony harmony, Assembly terrariaAssembly)
        {
            if (_installed || harmony == null || terrariaAssembly == null) return;

            try
            {
                const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type rendererType = terrariaAssembly.GetType("Terraria.GameContent.Drawing.NextNatureRenderer", throwOnError: false);
                if (rendererType == null)
                {
                    StubLogger.Warn("NatureBatch: NextNatureRenderer not found; skipped.");
                    return;
                }

                FieldInfo entriesField = rendererType.GetField("_entries", InstAny);
                if (entriesField == null ||
                    !entriesField.FieldType.IsGenericType ||
                    entriesField.FieldType.GetGenericTypeDefinition() != typeof(List<>))
                {
                    StubLogger.Warn("NatureBatch: NextNatureRenderer._entries List<T> field not found; skipped.");
                    return;
                }

                Type entryType = entriesField.FieldType.GetGenericArguments()[0];
                FieldInfo isGlowMaskField = entryType.GetField("IsGlowMask", InstAny);
                if (isGlowMaskField == null || isGlowMaskField.FieldType != typeof(bool))
                {
                    StubLogger.Warn("NatureBatch: NextNatureRenderer+Entry.IsGlowMask bool field not found; skipped.");
                    return;
                }

                MethodInfo drawWithoutShader = rendererType.GetMethod("DrawWithoutShader", InstAny);
                if (drawWithoutShader == null)
                {
                    StubLogger.Warn("NatureBatch: NextNatureRenderer.DrawWithoutShader not found; skipped.");
                    return;
                }

                Type adapterType = typeof(NatureBatcherAdapter<>).MakeGenericType(entryType);
                _batcher = (INatureBatcher)Activator.CreateInstance(adapterType, entriesField, isGlowMaskField);
                _faulted = false;

                harmony.Patch(
                    drawWithoutShader,
                    prefix: new HarmonyMethod(typeof(NatureBatchHooks), nameof(DrawWithoutShaderPrefix)));

                _installed = true;
                StubLogger.Info("NatureBatch: installed 2-pass base/glowmask batching on NextNatureRenderer.DrawWithoutShader.");
            }
            catch (Exception ex)
            {
                _batcher = null;
                StubLogger.Warn($"NatureBatch: failed to install ({ex.Message}).");
            }
        }

        private static void DrawWithoutShaderPrefix(object __instance)
        {
            if (_faulted || _batcher == null) return;

            try
            {
                _batcher.Partition(__instance);
            }
            catch (Exception ex)
            {
                _faulted = true;
                StubLogger.Warn($"NatureBatch: disabled after runtime error ({ex.Message}).");
            }
        }

        private static Func<object, List<TEntry>> BuildEntriesGetter<TEntry>(FieldInfo entriesField)
        {
            var dm = new DynamicMethod(
                "NatureBatch_GetEntries",
                typeof(List<TEntry>),
                new[] { typeof(object) },
                entriesField.DeclaringType.Module,
                skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, entriesField.DeclaringType);
            il.Emit(OpCodes.Ldfld, entriesField);
            il.Emit(OpCodes.Ret);

            return (Func<object, List<TEntry>>)dm.CreateDelegate(typeof(Func<object, List<TEntry>>));
        }

        private static Func<TEntry, bool> BuildIsGlowMaskGetter<TEntry>(FieldInfo isGlowMaskField)
        {
            var dm = new DynamicMethod(
                "NatureBatch_GetIsGlowMask",
                typeof(bool),
                new[] { typeof(TEntry) },
                isGlowMaskField.DeclaringType.Module,
                skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();
            if (typeof(TEntry).IsValueType)
            {
                il.Emit(OpCodes.Ldarga_S, (byte)0);
            }
            else
            {
                il.Emit(OpCodes.Ldarg_0);
            }
            il.Emit(OpCodes.Ldfld, isGlowMaskField);
            il.Emit(OpCodes.Ret);

            return (Func<TEntry, bool>)dm.CreateDelegate(typeof(Func<TEntry, bool>));
        }
    }
}
