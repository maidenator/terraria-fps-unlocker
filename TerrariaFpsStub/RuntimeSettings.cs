using System;
using System.IO;
using System.Threading;

namespace TerrariaFpsStub
{
    internal static class StubLogger
    {
        private static readonly object Sync = new object();
        private static string _logPath;

        public static void Initialize()
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "TerrariaFpsUnlocker");
                Directory.CreateDirectory(dir);
                _logPath = Path.Combine(dir, "stub.log");
                File.WriteAllText(_logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] TerrariaFpsStub initialized{Environment.NewLine}");
            }
            catch
            {
                _logPath = null;
            }
        }

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);
        public static void Error(string message, Exception ex = null)
        {
            string full = ex == null ? message : $"{message}: {ex}";
            Write("ERROR", full);
        }

        private static void Write(string level, string message)
        {
            if (string.IsNullOrEmpty(_logPath)) return;
            try
            {
                lock (Sync)
                {
                    File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}");
                }
            }
            catch
            {
                // Ignore logging failures so the game is never interrupted.
            }
        }
    }

    internal sealed class RuntimeSettings
    {
        public volatile int TargetFps = 144;
        public volatile bool PowerSaveEnabled = true;
        public volatile int PowerSaveFps = 30;
        public volatile bool EnableInterpolation = true;
        public volatile bool InterpolateEntities = true;
        public volatile bool InterpolateGore = true;
        public volatile bool ForceFrameSkipOff = true;

        // Live runtime telemetry updated by the game loop
        public volatile bool IsGameFocused = true;
        public volatile bool IsInGameMenu = true;
        public volatile string HookStatus = "Initializing";

        private double _currentRenderFps;
        private double _currentUpdateTps;

        public double CurrentRenderFps
        {
            get => Volatile.Read(ref _currentRenderFps);
            set => Volatile.Write(ref _currentRenderFps, value);
        }

        public double CurrentUpdateTps
        {
            get => Volatile.Read(ref _currentUpdateTps);
            set => Volatile.Write(ref _currentUpdateTps, value);
        }

        public int GetEffectiveTargetFps()
        {
            if (PowerSaveEnabled && !IsGameFocused)
            {
                return Math.Max(10, PowerSaveFps);
            }
            return TargetFps; // 0 = uncapped
        }
    }
}
