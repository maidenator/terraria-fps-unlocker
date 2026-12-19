using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TerrariaFpsStub
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            StubLogger.Initialize();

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

                StubLogger.Info($"Hosting Terraria non-destructively from '{options.GamePath}' (pipe='{options.PipeName}', targetFps={options.TargetFps}).");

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

                AppDomain terrariaDomain = AppDomain.CreateDomain("TerrariaHostDomain", null, domainSetup);
                try
                {
                    var bootstrap = (StubBootstrap)terrariaDomain.CreateInstanceFromAndUnwrap(
                        stubPath,
                        typeof(StubBootstrap).FullName);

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
                        options.ForceFrameSkipOff);

                    int exitCode = terrariaDomain.ExecuteAssembly(options.GamePath, options.GameArgs);
                    bootstrap.Shutdown();
                    return exitCode;
                }
                finally
                {
                    try
                    {
                        AppDomain.Unload(terrariaDomain);
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                StubLogger.Error("Unhandled fatal error in TerrariaFpsStub", ex);
                return 1;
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
            bool forceFrameSkipOff)
        {
            StubLogger.Initialize();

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
            };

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

            var settings = new RuntimeSettings
            {
                TargetFps = targetFps,
                PowerSaveEnabled = powerSaveEnabled,
                PowerSaveFps = powerSaveFps,
                EnableInterpolation = enableInterpolation,
                InterpolateEntities = interpolateEntities,
                InterpolateGore = interpolateGore,
                ForceFrameSkipOff = forceFrameSkipOff
            };

            _ipcClient = new IpcClient(pipeName, settings);
            _ipcClient.Start();

            InstallHooks(settings);
        }

        // Kept in a NoInlining method so Harmony types are JIT-loaded only after AssemblyResolve is registered.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InstallHooks(RuntimeSettings settings)
        {
            TerrariaHooks.Install(_terrariaAssembly, settings);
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

    internal sealed class StubLaunchOptions
    {
        public string GamePath;
        public string PipeName;
        public int TargetFps = 144;
        public bool PowerSaveEnabled = true;
        public int PowerSaveFps = 30;
        public bool EnableInterpolation = true;
        public bool InterpolateEntities = true;
        public bool InterpolateGore = true;
        public bool ForceFrameSkipOff = true;
        public string[] GameArgs = Array.Empty<string>();

        public static StubLaunchOptions Parse(string[] args)
        {
            var opts = new StubLaunchOptions();
            var passthrough = new List<string>();
            bool inPassthrough = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (inPassthrough)
                {
                    passthrough.Add(a);
                    continue;
                }

                if (a == "--")
                {
                    inPassthrough = true;
                    continue;
                }

                if (i + 1 >= args.Length) continue;
                string v = args[i + 1];

                switch (a)
                {
                    case "--game":
                        opts.GamePath = v;
                        i++;
                        break;
                    case "--pipe":
                        opts.PipeName = v;
                        i++;
                        break;
                    case "--fps":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
                            opts.TargetFps = fps;
                        i++;
                        break;
                    case "--powersave":
                        opts.PowerSaveEnabled = v == "1";
                        i++;
                        break;
                    case "--powersavefps":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ps))
                            opts.PowerSaveFps = ps;
                        i++;
                        break;
                    case "--interp":
                        opts.EnableInterpolation = v == "1";
                        i++;
                        break;
                    case "--interp-ent":
                        opts.InterpolateEntities = v == "1";
                        i++;
                        break;
                    case "--interp-gore":
                        opts.InterpolateGore = v == "1";
                        i++;
                        break;
                    case "--frameskip-off":
                        opts.ForceFrameSkipOff = v == "1";
                        i++;
                        break;
                }
            }

            opts.GameArgs = passthrough.ToArray();
            return opts;
        }
    }
}
