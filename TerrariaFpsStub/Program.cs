using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace TerrariaFpsStub
{
    internal static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        // Log and profiler queues are per AppDomain, so exiting has to flush the game domain's as well.
        private static StubBootstrap _bootstrap;

        [STAThread]
        public static int Main(string[] args)
        {
            StubLogger.Initialize(reset: true);

            try
            {
                var options = StubLaunchOptions.Parse(args);
                if (string.IsNullOrWhiteSpace(options.GamePath) || !File.Exists(options.GamePath))
                {
                    StubLogger.Error($"Invalid or missing Terraria.exe path: '{options.GamePath}'");
                    return 2;
                }

                string gameDir = Path.GetDirectoryName(options.GamePath);
                string stubPath = Assembly.GetExecutingAssembly().Location;
                string stubDir = Path.GetDirectoryName(stubPath);
                bool dxvkLoaded = PreloadLocalD3d9IfPresent(stubDir);
                StubLogger.Info($"Runtime identity: path='{stubPath}' mvid={FrameProfiler.RuntimeBuildId} profilerSchema={FrameProfiler.CsvSchemaVersion} profilerColumns={FrameProfiler.CsvHeader.Split(',').Length}.");

                StubLogger.Info($"TerrariaFpsStub v{GetHostVersion()} hosting Terraria non-destructively from '{options.GamePath}' (pipe='{options.PipeName}', targetFps={options.TargetFps}).");

                // Host Terraria inside a child AppDomain whose ApplicationBase is the game directory.
                // This ensures XNA TitleContainer/ContentManager, native DLLs, and Assembly.GetEntryAssembly()
                // behave identically to launching Terraria.exe directly, without modifying any game files on disk.
                var domainSetup = new AppDomainSetup
                {
                    ApplicationBase = gameDir,
                    PrivateBinPath = stubDir
                };

                string configPath = options.GamePath + ".config";
                if (File.Exists(configPath))
                {
                    domainSetup.ConfigurationFile = configPath;
                }

                // Flush default AppDomain startup logs before handing off stub.log writes to the child AppDomain.
                StubLogger.Flush(500);

                StartExitWatchdog();

                AppDomain terrariaDomain = AppDomain.CreateDomain("TerrariaHostDomain", null, domainSetup);
                terrariaDomain.SetData("TerrariaFpsStub.DxvkActive", dxvkLoaded);
                var bootstrap = (StubBootstrap)terrariaDomain.CreateInstanceFromAndUnwrap(
                    stubPath,
                    typeof(StubBootstrap).FullName);

                _bootstrap = bootstrap;

                bootstrap.Initialize(
                    options.GamePath,
                    stubDir,
                    options.PipeName,
                    options.TargetFps,
                    options.PowerSaveEnabled,
                    options.PowerSaveFps,
                    options.EnableInterpolation,
                    options.InterpolateEntities,
                    options.InterpolateGore,
                    options.ForceFrameSkipOff,
                    options.DisableVSync,
                    options.EnableProfiler,
                    options.EnableTileScratch,
                    options.EnableNineSliceBatch,
                    args);

                int exitCode = terrariaDomain.ExecuteAssembly(options.GamePath, options.GameArgs);

                // Do not run Harmony teardown or AppDomain.Unload here. Unloading a domain that
                // hosted XNA/WinForms/Steamworks can block indefinitely, leaving TerrariaFpsStub.exe
                // alive after the game window closes (Steam then keeps showing the game as running).
                // Ending the host process reclaims the domain, patches, pipe and timer state cleanly.
                try { bootstrap.FlushAsyncIo(500); } catch { }
                StubLogger.Info($"Terraria exited (exit code {exitCode}); terminating runtime host.");
                TerminateSelf(exitCode);
                return exitCode;
            }
            catch (Exception ex)
            {
                StubLogger.Error("Unhandled fatal error in TerrariaFpsStub", ex);
                TerminateSelf(1);
                return 1;
            }
        }

        private static bool PreloadLocalD3d9IfPresent(string stubDir)
        {
            if (string.IsNullOrEmpty(stubDir)) return false;
            string localD3d9 = Path.Combine(stubDir, "d3d9.dll");
            if (!File.Exists(localD3d9))
            {
                StubLogger.Info("DXVK: no staged DLL; using system D3D9.");
                return false;
            }

            IntPtr handle = LoadLibrary(localD3d9);
            if (handle != IntPtr.Zero)
            {
                StubLogger.Info($"DXVK: pre-loaded '{localD3d9}' (0x{handle.ToInt64():X}).");
                return true;
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                StubLogger.Warn($"DXVK: failed to pre-load '{localD3d9}' (Win32 error {err}); falling back to system d3d9.dll.");
                return false;
            }
        }

        private static string GetHostVersion()
        {
            try
            {
                Assembly assembly = Assembly.GetExecutingAssembly();
                string informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(informational))
                {
                    return informational;
                }
                return assembly.GetName().Version?.ToString(3) ?? "unknown";
            }
            catch
            {
                return "unknown";
            }
        }

        internal static void TerminateSelf(int exitCode)
        {
            // Flush queued log/profiler disk writes before hard process termination.
            try { _bootstrap?.FlushAsyncIo(500); } catch { }
            try { AsyncIoWriter.ShutdownShared(500); } catch { }

            // Managed shutdown can stall while disposing XNA/WinForms/Steamworks resources.
            // TerminateProcess is immediate; Environment.Exit is only a fallback if it fails.
            try
            {
                TerminateProcess(GetCurrentProcess(), unchecked((uint)exitCode));
            }
            catch
            {
            }
            Environment.Exit(exitCode);
        }

        /// <summary>
        /// Fallback for shutdown paths that stall after the game window closes (for example while
        /// XNA/Steamworks dispose native resources). Normal exit returns from ExecuteAssembly and
        /// terminates immediately; this watchdog force-ends the process if that never happens.
        /// </summary>
        private static void StartExitWatchdog()
        {
            var thread = new Thread(ExitWatchdogLoop)
            {
                Name = "TerrariaFpsStub.ExitWatchdog",
                IsBackground = true
            };
            thread.Start();
        }

        private static void ExitWatchdogLoop()
        {
            try
            {
                IntPtr gameWindow = IntPtr.Zero;
                using (Process current = Process.GetCurrentProcess())
                {
                    while (gameWindow == IntPtr.Zero)
                    {
                        current.Refresh();
                        gameWindow = current.MainWindowHandle;
                        if (gameWindow == IntPtr.Zero)
                        {
                            Thread.Sleep(250);
                        }
                    }
                }

                while (IsWindow(gameWindow))
                {
                    Thread.Sleep(250);
                }

                StubLogger.Info("Terraria window closed; waiting for runtime host exit...");
                Thread.Sleep(5000);
                StubLogger.Warn("Runtime host did not exit after game window closed; forcing process termination.");
                TerminateSelf(0);
            }
            catch
            {
            }
        }
    }

    public sealed class StubBootstrap : MarshalByRefObject
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        private string _gameDir;
        private string _stubDir;
        private Assembly _terrariaAssembly;
        private IpcClient _ipcClient;

        public override object InitializeLifetimeService() => null;

        public void Initialize(
            string gamePath,
            string stubDir,
            string pipeName,
            int targetFps,
            bool powerSaveEnabled,
            int powerSaveFps,
            bool enableInterpolation,
            bool interpolateEntities,
            bool interpolateGore,
            bool forceFrameSkipOff,
            bool disableVSync,
            bool enableProfiler,
            bool enableTileScratch,
            bool enableNineSliceBatch,
            string[] rawArgs)
        {
            // Append to the log already seeded by the default AppDomain (do not truncate it).
            StubLogger.Initialize(reset: false);
            StubLogger.Info($"Terraria version: {ReadGameVersion(gamePath)} (gamePath='{gamePath}')");

            _gameDir = Path.GetDirectoryName(gamePath);
            _stubDir = stubDir;

            Environment.CurrentDirectory = _gameDir;
            try
            {
                SetDllDirectory(_gameDir);
            }
            catch
            {
            }

            // Ensure PATH contains gameDir for Steamworks / native audio / XNA dependencies
            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (currentPath.IndexOf(_gameDir, StringComparison.OrdinalIgnoreCase) < 0)
            {
                Environment.SetEnvironmentVariable("PATH", _gameDir + ";" + currentPath);
            }

            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                StubLogger.Error("AppDomain UnhandledException", e.ExceptionObject as Exception);
                StubLogger.Flush(); // The process is about to die with its background writer.
            };

            AppDomain.CurrentDomain.ProcessExit += (s, e) => StubLogger.Flush();

            // Load Terraria.exe into the default Load context so ExecuteAssembly reuses this exact assembly instance
            try
            {
                AssemblyName terrariaName = AssemblyName.GetAssemblyName(gamePath);
                _terrariaAssembly = Assembly.Load(terrariaName);
            }
            catch
            {
                _terrariaAssembly = Assembly.LoadFrom(gamePath);
            }

            StubLaunchOptions parsedRaw = rawArgs != null ? StubLaunchOptions.Parse(rawArgs) : null;
            bool vanillaBaseline = parsedRaw != null && parsedRaw.VanillaBaseline;
            var settings = new RuntimeSettings
            {
                ResolutionWidth = parsedRaw?.ResolutionWidth ?? 0,
                ResolutionHeight = parsedRaw?.ResolutionHeight ?? 0,
                TargetFps = targetFps,
                PowerSaveEnabled = powerSaveEnabled,
                PowerSaveFps = powerSaveFps,
                UiFps = parsedRaw?.UiFps ?? 0,
                EnableInterpolation = enableInterpolation,
                InterpolateEntities = interpolateEntities,
                InterpolateGore = interpolateGore,
                ForceFrameSkipOff = forceFrameSkipOff,
                DisableVSync = disableVSync,
                EnableProfiler = enableProfiler,
                EnableTileScratch = !vanillaBaseline && enableTileScratch,
                EnableNineSliceBatch = !vanillaBaseline && enableNineSliceBatch,
                EnableRtStagger = !vanillaBaseline && (parsedRaw == null || parsedRaw.EnableRtStagger),
                RtSliceCount = !vanillaBaseline && parsedRaw != null ? parsedRaw.RtSliceCount : 0,
                EnableGpuLighting = !vanillaBaseline && parsedRaw != null && parsedRaw.EnableGpuLighting,
                EnableWaterOpt = !vanillaBaseline && (parsedRaw == null || parsedRaw.EnableWaterOpt),
                EnableParticleCache = !vanillaBaseline && (parsedRaw == null || parsedRaw.EnableParticleCache),
                EnableEntityOpt = !vanillaBaseline && (parsedRaw == null || parsedRaw.EnableEntityOpt),
                EnableTextCache = !vanillaBaseline && (parsedRaw == null || parsedRaw.EnableTextCache),
                VanillaBaseline = vanillaBaseline,
                DxvkActive = Equals(AppDomain.CurrentDomain.GetData("TerrariaFpsStub.DxvkActive"), true),
                Bench = parsedRaw != null ? parsedRaw.Bench : null
            };

            StubLogger.Info(settings.DescribeSettings());
            try
            {
                var cpu = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "unknown");
                var build = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "unknown");
                StubLogger.Info($"Environment: Windows build={build} process={IntPtr.Size * 8}-bit CLR={Environment.Version} CPU={cpu} logicalProcessors={Environment.ProcessorCount}");
            }
            catch (Exception ex) { StubLogger.Warn("Environment details unavailable: " + ex.Message); }

            _ipcClient = new IpcClient(pipeName, settings);
            _ipcClient.Start();

            InstallHooks(settings, gamePath);
        }

        private static string ReadGameVersion(string gamePath)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(gamePath);
                if (!string.IsNullOrWhiteSpace(info.FileVersion)) return info.FileVersion.Trim();
                if (!string.IsNullOrWhiteSpace(info.ProductVersion)) return info.ProductVersion.Trim();
            }
            catch
            {
            }
            return "unknown";
        }

        // Kept in a NoInlining method so Harmony types are JIT-loaded only after AssemblyResolve is registered.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InstallHooks(RuntimeSettings settings, string gamePath)
        {
            TerrariaHooks.Install(_terrariaAssembly, settings, gamePath);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void FlushAsyncIo(int timeoutMs = 500)
        {
            try { AsyncIoWriter.ShutdownShared(timeoutMs); } catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Shutdown()
        {
            try
            {
                TerrariaHooks.Uninstall();
            }
            catch
            {
            }

            try
            {
                _ipcClient?.Dispose();
            }
            catch
            {
            }

            try
            {
                AsyncIoWriter.ShutdownShared(200);
            }
            catch
            {
            }
        }

        private Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string simpleName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(simpleName)) return null;

                // 1. Check stub runtime directory (e.g. 0Harmony.dll)
                if (!string.IsNullOrEmpty(_stubDir))
                {
                    string stubCandidate = Path.Combine(_stubDir, simpleName + ".dll");
                    if (File.Exists(stubCandidate))
                    {
                        return Assembly.LoadFrom(stubCandidate);
                    }
                }

                // 2. Check Terraria game directory
                if (!string.IsNullOrEmpty(_gameDir))
                {
                    string gameCandidate = Path.Combine(_gameDir, simpleName + ".dll");
                    if (File.Exists(gameCandidate))
                    {
                        return Assembly.LoadFrom(gameCandidate);
                    }
                }

                // 3. Check embedded DLL resources inside Terraria.exe (ReLogic, Newtonsoft.Json, Steamworks.NET, etc.)
                if (_terrariaAssembly != null)
                {
                    string suffix = "." + simpleName + ".dll";
                    foreach (string resName in _terrariaAssembly.GetManifestResourceNames())
                    {
                        if (resName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        {
                            using (Stream stream = _terrariaAssembly.GetManifestResourceStream(resName))
                            {
                                if (stream == null) continue;
                                byte[] buffer = new byte[stream.Length];
                                int offset = 0;
                                while (offset < buffer.Length)
                                {
                                    int read = stream.Read(buffer, offset, buffer.Length - offset);
                                    if (read <= 0) break;
                                    offset += read;
                                }
                                return Assembly.Load(buffer);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"AssemblyResolve warning for '{args.Name}': {ex.Message}");
            }

            return null;
        }
    }
}
