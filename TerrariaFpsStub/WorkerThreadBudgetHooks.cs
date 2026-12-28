using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Tunes ReLogic.Threading.FastParallel concurrency and main render-thread priority
    /// according to CPU core count and whether DXVK is active.
    /// - Low-core CPUs (or 3-4 cores with DXVK): forces FastParallel.ForceTasksOnCallingThread = true
    ///   to avoid ThreadPool oversubscription and render-thread preemption.
    /// - Higher-core CPUs: installs a lightweight Harmony prefix on FastParallel.For that dispatches
    ///   through a pre-allocated BoundedParallelDispatcher (zero steady-state allocations), running
    ///   small ranges inline and capping active worker threads to MaxFastParallelThreads.
    /// </summary>
    internal static class WorkerThreadBudgetHooks
    {
        private static readonly RenderThreadPriorityController _priorityController = new RenderThreadPriorityController();

        private static BoundedParallelDispatcher _dispatcher;
        private static Action<object, int, int, object> _invokeCallback;
        private static Func<bool> _getForceTasksOnCallingThread;

        private static int _maxFastParallelThreads = WorkerThreadBudget.ComputeFastParallelMaxThreads(Environment.ProcessorCount, false);
        private static int _recommendedBackgroundWorkers = WorkerThreadBudget.ComputeBackgroundWorkerCount(Environment.ProcessorCount, false);
        private static bool _forceCallingThread = WorkerThreadBudget.ShouldForceFastParallelOnCallingThread(Environment.ProcessorCount, false);
        private static bool _installed;

        public static int MaxFastParallelThreads => _maxFastParallelThreads;
        public static int RecommendedBackgroundWorkers => _recommendedBackgroundWorkers;
        public static bool Installed => _installed;
        public static bool ForceCallingThread => _forceCallingThread;
        public static bool IsRenderThreadElevated => _priorityController.IsElevated;

        public static long FastParallelCalls => _dispatcher != null ? _dispatcher.TotalCalls : 0L;
        public static long InlineCalls => _dispatcher != null ? _dispatcher.InlineCalls : 0L;
        public static long CappedParallelCalls => _dispatcher != null ? _dispatcher.CappedParallelCalls : 0L;

        public static void Install(Harmony harmony, Assembly terrariaAssembly, bool dxvkActive)
        {
            if (_installed) return;

            int cpuCount = Environment.ProcessorCount;
            _maxFastParallelThreads = WorkerThreadBudget.ComputeFastParallelMaxThreads(cpuCount, dxvkActive);
            _recommendedBackgroundWorkers = WorkerThreadBudget.ComputeBackgroundWorkerCount(cpuCount, dxvkActive);
            _forceCallingThread = WorkerThreadBudget.ShouldForceFastParallelOnCallingThread(cpuCount, dxvkActive);

            try
            {
                Type fastParallelType = ResolveFastParallelType(terrariaAssembly);
                if (fastParallelType == null)
                {
                    StubLogger.Warn("WorkerBudget: ReLogic.Threading.FastParallel not found; thread budget tuning unavailable.");
                    return;
                }

                const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                if (_forceCallingThread)
                {
                    if (TrySetForceTasksOnCallingThread(fastParallelType, StaticAny, true))
                    {
                        _installed = true;
                        StubLogger.Info(
                            $"WorkerBudget: installed (cpus={cpuCount}, dxvk={dxvkActive}, " +
                            $"maxFastParallel={_maxFastParallelThreads}, bgWorkers={_recommendedBackgroundWorkers}, " +
                            "mode=ForceTasksOnCallingThread).");
                        return;
                    }

                    StubLogger.Warn("WorkerBudget: ForceTasksOnCallingThread setter unavailable; falling back to inline FastParallel.For prefix.");
                }
                else if (!WorkerThreadBudget.ShouldCapFastParallel(cpuCount, dxvkActive))
                {
                    _installed = true;
                    StubLogger.Info(
                        $"WorkerBudget: installed (cpus={cpuCount}, dxvk={dxvkActive}, " +
                        $"maxFastParallel={_maxFastParallelThreads}, bgWorkers={_recommendedBackgroundWorkers}, " +
                        "mode=NativeFastParallel).");
                    return;
                }

                if (harmony == null)
                {
                    StubLogger.Warn("WorkerBudget: Harmony instance is null; skipped FastParallel.For patch.");
                    return;
                }

                MethodInfo forMethod = FindFastParallelForMethod(fastParallelType, StaticAny);
                if (forMethod == null)
                {
                    StubLogger.Warn("WorkerBudget: ReLogic.Threading.FastParallel.For(int, int, ParallelForAction, object) not found; skipped.");
                    return;
                }

                Type callbackType = forMethod.GetParameters()[2].ParameterType;
                Action<object, int, int, object> invoker = BuildParallelForActionInvoker(callbackType);
                if (invoker == null)
                {
                    StubLogger.Warn($"WorkerBudget: could not compile invoker for '{callbackType.FullName}'; skipped.");
                    return;
                }

                _invokeCallback = invoker;
                _getForceTasksOnCallingThread = BuildForceCallingThreadGetter(fastParallelType, StaticAny);
                _dispatcher = new BoundedParallelDispatcher(_maxFastParallelThreads);

                harmony.Patch(
                    forMethod,
                    prefix: new HarmonyMethod(typeof(WorkerThreadBudgetHooks), nameof(FastParallelForPrefix)));

                _installed = true;
                StubLogger.Info(
                    $"WorkerBudget: installed (cpus={cpuCount}, dxvk={dxvkActive}, " +
                    $"maxFastParallel={_maxFastParallelThreads}, bgWorkers={_recommendedBackgroundWorkers}, " +
                    $"mode={(_forceCallingThread ? "InlinePrefix" : "BoundedDispatcher")}).");
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"WorkerBudget: failed to install ({ex.Message}).");
            }
        }

        public static void UpdateRenderThreadPriority(bool isFocused, bool inMenu, bool isRecovering)
        {
            _priorityController.Update(isFocused, inMenu, isRecovering);
        }

        public static void RestorePriority()
        {
            _priorityController.Restore();
        }

        public static void Shutdown()
        {
            RestorePriority();

            BoundedParallelDispatcher dispatcher = _dispatcher;
            if (dispatcher != null)
            {
                try
                {
                    dispatcher.Shutdown();
                }
                catch
                {
                }
            }
        }

        private static bool FastParallelForPrefix(int __0, int __1, object __2, object __3)
        {
            BoundedParallelDispatcher dispatcher = _dispatcher;
            Action<object, int, int, object> invoker = _invokeCallback;
            if (dispatcher == null || invoker == null || __2 == null)
            {
                return true;
            }

            if (_forceCallingThread || (_getForceTasksOnCallingThread != null && _getForceTasksOnCallingThread()))
            {
                dispatcher.ForInline(__0, __1, invoker, __2, __3);
                return false;
            }

            dispatcher.For(__0, __1, invoker, __2, __3);
            return false;
        }

        private static Type ResolveFastParallelType(Assembly terrariaAssembly)
        {
            const string TypeName = "ReLogic.Threading.FastParallel";

            if (terrariaAssembly != null)
            {
                try
                {
                    Type direct = terrariaAssembly.GetType(TypeName, throwOnError: false);
                    if (direct != null) return direct;
                }
                catch
                {
                }
            }

            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                Assembly asm = loaded[i];
                if (asm == null) continue;
                try
                {
                    string name = asm.GetName().Name;
                    if (!string.Equals(name, "ReLogic", StringComparison.OrdinalIgnoreCase)) continue;
                    Type found = asm.GetType(TypeName, throwOnError: false);
                    if (found != null) return found;
                }
                catch
                {
                }
            }

            for (int i = 0; i < loaded.Length; i++)
            {
                Assembly asm = loaded[i];
                if (asm == null) continue;
                try
                {
                    Type found = asm.GetType(TypeName, throwOnError: false);
                    if (found != null) return found;
                }
                catch
                {
                }
            }

            try
            {
                Assembly reLogic = Assembly.Load("ReLogic");
                if (reLogic != null)
                {
                    return reLogic.GetType(TypeName, throwOnError: false);
                }
            }
            catch
            {
            }

            return null;
        }

        private static bool TrySetForceTasksOnCallingThread(Type fastParallelType, BindingFlags staticAny, bool value)
        {
            try
            {
                PropertyInfo prop = fastParallelType.GetProperty("ForceTasksOnCallingThread", staticAny);
                MethodInfo setter = prop?.GetSetMethod(nonPublic: true);
                if (setter != null && prop.PropertyType == typeof(bool))
                {
                    setter.Invoke(null, new object[] { value });
                    return true;
                }

                FieldInfo backingField = fastParallelType.GetField("<ForceTasksOnCallingThread>k__BackingField", staticAny);
                if (backingField != null && backingField.FieldType == typeof(bool))
                {
                    backingField.SetValue(null, value);
                    return true;
                }
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"WorkerBudget: failed to set ForceTasksOnCallingThread ({ex.Message}).");
            }

            return false;
        }

        private static MethodInfo FindFastParallelForMethod(Type fastParallelType, BindingFlags staticAny)
        {
            MethodInfo[] methods = fastParallelType.GetMethods(staticAny);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "For" || m.ReturnType != typeof(void)) continue;

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 4 &&
                    ps[0].ParameterType == typeof(int) &&
                    ps[1].ParameterType == typeof(int) &&
                    typeof(Delegate).IsAssignableFrom(ps[2].ParameterType) &&
                    ps[3].ParameterType == typeof(object))
                {
                    return m;
                }
            }

            return null;
        }

        private static Action<object, int, int, object> BuildParallelForActionInvoker(Type delegateType)
        {
            try
            {
                MethodInfo invokeMethod = delegateType.GetMethod("Invoke", BindingFlags.Instance | BindingFlags.Public);
                if (invokeMethod == null || invokeMethod.ReturnType != typeof(void)) return null;

                ParameterInfo[] ps = invokeMethod.GetParameters();
                if (ps.Length != 3 ||
                    ps[0].ParameterType != typeof(int) ||
                    ps[1].ParameterType != typeof(int) ||
                    ps[2].ParameterType != typeof(object))
                {
                    return null;
                }

                var dm = new DynamicMethod(
                    "WorkerBudget_InvokeParallelForAction",
                    typeof(void),
                    new[] { typeof(object), typeof(int), typeof(int), typeof(object) },
                    delegateType.Module,
                    skipVisibility: true);

                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, delegateType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Callvirt, invokeMethod);
                il.Emit(OpCodes.Ret);

                return (Action<object, int, int, object>)dm.CreateDelegate(typeof(Action<object, int, int, object>));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"WorkerBudget: DynamicMethod invoker build failed ({ex.Message}).");
                return null;
            }
        }

        private static Func<bool> BuildForceCallingThreadGetter(Type fastParallelType, BindingFlags staticAny)
        {
            try
            {
                PropertyInfo prop = fastParallelType.GetProperty("ForceTasksOnCallingThread", staticAny);
                MethodInfo getter = prop?.GetGetMethod(nonPublic: true);
                if (getter != null && prop.PropertyType == typeof(bool))
                {
                    var dm = new DynamicMethod(
                        "WorkerBudget_GetForceCallingThread",
                        typeof(bool),
                        Type.EmptyTypes,
                        fastParallelType.Module,
                        skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Call, getter);
                    il.Emit(OpCodes.Ret);
                    return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
                }

                FieldInfo backingField = fastParallelType.GetField("<ForceTasksOnCallingThread>k__BackingField", staticAny);
                if (backingField != null && backingField.FieldType == typeof(bool))
                {
                    var dm = new DynamicMethod(
                        "WorkerBudget_GetForceCallingThreadField",
                        typeof(bool),
                        Type.EmptyTypes,
                        fastParallelType.Module,
                        skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldsfld, backingField);
                    il.Emit(OpCodes.Ret);
                    return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
                }
            }
            catch
            {
            }

            return null;
        }
    }
}
