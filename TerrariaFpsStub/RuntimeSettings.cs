using System;
using System.IO;
using System.Text;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// File logger shared across the launcher stub's two AppDomains.
    /// The first domain resets the log; the game domain appends without truncating.
    /// Writes are serialized with a session-local named mutex so both domains can append safely.
    /// </summary>
    internal static class StubLogger
    {
        private const string LogMutexName = @"Local\TerrariaFpsUnlocker_StubLog";
        private static readonly object Sync = new object();
        private static string _logPath;

        public static string LogDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerrariaFpsUnlocker");

        public static string LogPath => Path.Combine(LogDirectory, "stub.log");

        public static void Initialize(bool reset = false)
        {
            try
            {
                string dir = LogDirectory;
                Directory.CreateDirectory(dir);
                _logPath = Path.Combine(dir, "stub.log");
                if (reset)
                {
                    File.WriteAllText(
                        _logPath,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] TerrariaFpsStub initialized{Environment.NewLine}");
                }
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
            string path = _logPath;
            if (string.IsNullOrEmpty(path)) return;

            string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
            lock (Sync)
            {
                try
                {
                    using (var mutex = new Mutex(false, LogMutexName))
                    {
                        bool acquired = false;
                        try
                        {
                            try
                            {
                                acquired = mutex.WaitOne(1000);
                            }
                            catch (AbandonedMutexException)
                            {
                                acquired = true;
                            }

                            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                            {
                                writer.Write(line);
                            }
                        }
                        finally
                        {
                            if (acquired)
                            {
                                try { mutex.ReleaseMutex(); } catch { }
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore logging failures so the game is never interrupted.
                }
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
        public volatile bool EnableProfiler = false;
        public volatile bool EnableTileScratch = false;
        public bool DisableVSync = false; // Launch only, before XNA creates the device.
        public volatile bool EnableNineSliceBatch = false;
        public volatile bool EnableRtStagger = true;
        public volatile int RtSliceCount = 0;
        public volatile bool EnableGpuLighting = false;
        public bool VanillaBaseline = false; // Launch only: disables all perf opts (lighting cadence, GC latency, RT stagger/slice, GPU light, scratch/9-slice).
        public BenchLaunchOptions Bench = null; // Launch only, null during normal play.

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
