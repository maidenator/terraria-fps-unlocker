using System;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

namespace TerrariaFpsStub
{
    internal static class VSyncHooks
    {
        private static Action<object> _setImmediate;
        private static RuntimeSettings _settings;
        public static bool Applied { get; private set; }

        public static void Install(Harmony harmony, Type gameType, RuntimeSettings settings)
        {
            try
            {
                // Terraria reasserts SynchronizeWithVerticalRetrace in DoUpdate. Override the
                // final parameters instead, after game callbacks and before XNA creates/resets.
                var manager = gameType.Assembly.GetType("Microsoft.Xna.Framework.GraphicsDeviceManager", true);
                var prepare = manager.GetMethod("OnPreparingDeviceSettings", BindingFlags.NonPublic | BindingFlags.Instance);
                if (prepare == null || prepare.GetParameters().Length != 2)
                    throw new MissingMethodException(manager.FullName, "OnPreparingDeviceSettings");

                var arg = Expression.Parameter(typeof(object));
                var args = Expression.Convert(arg, prepare.GetParameters()[1].ParameterType);
                var info = Expression.Property(args, "GraphicsDeviceInformation");
                var parameters = Expression.Property(info, "PresentationParameters");
                var interval = Expression.Property(parameters, "PresentationInterval");
                var immediate = Expression.Constant(Enum.Parse(interval.Type, "Immediate"));
                _setImmediate = Expression.Lambda<Action<object>>(Expression.Assign(interval, immediate), arg).Compile();
                _settings = settings;
                harmony.Patch(prepare, postfix: new HarmonyMethod(typeof(VSyncHooks), nameof(AfterPrepare)));
            }
            catch (Exception ex)
            {
                StubLogger.Warn("VSync override unavailable: " + ex.Message);
            }
        }

        private static void AfterPrepare(object __1)
        {
            try
            {
                _setImmediate(__1);
                Applied = true;
                StubLogger.Info("VSync: requested PresentInterval.Immediate for XNA device creation/reset.");
            }
            catch (Exception ex)
            {
                Applied = false;
                _settings.HookStatus = "Active (degraded: VSync override unavailable)";
                StubLogger.Warn("VSync override failed: " + ex.Message);
            }
        }
    }
}
