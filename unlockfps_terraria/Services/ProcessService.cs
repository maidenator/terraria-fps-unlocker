using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using unlockfps_terraria.Models;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.Services;

public sealed class ProcessService : IDisposable
{
    private const string StubExeResourceName = "unlockfps_terraria.Resources.TerrariaFpsStub.exe";
    private const string HarmonyDllResourceName = "unlockfps_terraria.Resources.0Harmony.dll";

    private readonly ConfigService _configService;
    private readonly IpcService _ipcService;
    private readonly object _sync = new();

    private Process? _gameProcess;
    private CancellationTokenSource? _monitorCts;
    private GameRunState _state = GameRunState.Idle;

    public GameRunState State => _state;
    public string StubLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerrariaFpsUnlocker", "stub.log");
    public string ProfilerCsvPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerrariaFpsUnlocker", "profiler.csv");

    public event Action<GameRunState>? StateChanged;
    public event Action? GameExited;
    public event Action<string>? LaunchFailed;

    public ProcessService(ConfigService configService, IpcService ipcService)
    {
        _configService = configService;
        _ipcService = ipcService;
        _configService.ConfigChanged += OnConfigChanged;
    }

    public bool IsXnaFrameworkInstalled(string gamePath)
    {
        try
        {
            string? gameDir = Path.GetDirectoryName(gamePath);
            if (!string.IsNullOrEmpty(gameDir) && File.Exists(Path.Combine(gameDir, "Microsoft.Xna.Framework.dll")))
                return true;

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string gac32Net4 = Path.Combine(winDir, "Microsoft.NET", "assembly", "GAC_32", "Microsoft.Xna.Framework");
            string gac32Legacy = Path.Combine(winDir, "assembly", "GAC_32", "Microsoft.Xna.Framework");
            return Directory.Exists(gac32Net4) || Directory.Exists(gac32Legacy);
        }
        catch
        {
            return true; // Do not block launch if check itself fails
        }
    }

    public string? FindXnaInstaller(string gamePath)
    {
        string? gameDir = Path.GetDirectoryName(gamePath);
        if (string.IsNullOrEmpty(gameDir)) return null;
        string msi = Path.Combine(gameDir, "xnafx40_redist.msi");
        return File.Exists(msi) ? msi : null;
    }

    public (bool Success, string? ErrorMessage) StartGame()
    {
        lock (_sync)
        {
            if (_gameProcess != null && !_gameProcess.HasExited)
            {
                return (false, "Terraria is already running via the unlocker.");
            }
        }

        Config cfg = _configService.Config.Clone();
        if (!GameLocatorService.IsValidGamePath(cfg.GamePath))
        {
            return (false, "Terraria.exe path is not configured or does not exist. Open Settings to select Terraria.exe.");
        }

        if (IsVanillaTerrariaAlreadyRunning())
        {
            return (false, "Terraria is already running. Please close the existing Terraria window first so the unlocker can launch it cleanly.");
        }

        ProcessStartInfo psi;
        try
        {
            psi = PrepareRuntime(cfg, Path.GetDirectoryName(_configService.ConfigPath)!);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to prepare runtime: {ex.Message}");
        }

        foreach (string arg in BuildStubArgumentList(cfg, _ipcService.PipeName))
        {
            psi.ArgumentList.Add(arg);
        }

        // Ensure Steam Terraria initializes Steamworks directly without Steam restarting Terraria.exe outside the stub
        psi.Environment["SteamAppId"] = "105600";
        psi.Environment["SteamGameId"] = "105600";

        try
        {
            SetState(GameRunState.Launching);

            var proc = Process.Start(psi);
            if (proc == null)
            {
                SetState(GameRunState.Idle);
                return (false, "Failed to start Terraria runtime host process.");
            }

            CancellationTokenSource monitorCts;
            lock (_sync)
            {
                _gameProcess = proc;
                _monitorCts?.Cancel();
                _monitorCts?.Dispose();
                _monitorCts = new CancellationTokenSource();
                monitorCts = _monitorCts;
            }

            ApplyPrioritySafe(proc, cfg.Priority);
            _ = Task.Run(() => MonitorProcessAsync(proc, cfg, monitorCts.Token));

            return (true, null);
        }
        catch (Exception ex)
        {
            SetState(GameRunState.Idle);
            return (false, $"Failed to launch Terraria: {ex.Message}");
        }
    }

    public void FocusGameWindow()
    {
        lock (_sync)
        {
            if (_gameProcess == null || _gameProcess.HasExited) return;
            try
            {
                _gameProcess.Refresh();
                if (_gameProcess.MainWindowHandle != IntPtr.Zero)
                {
                    Native.SetForegroundWindow(_gameProcess.MainWindowHandle);
                }
            }
            catch
            {
            }
        }
    }

    public void StopGame()
    {
        lock (_sync)
        {
            if (_gameProcess == null || _gameProcess.HasExited) return;
            try
            {
                if (!_gameProcess.CloseMainWindow())
                {
                    _gameProcess.Kill();
                }
            }
            catch
            {
            }
        }
    }

    private void OnConfigChanged(Config cfg)
    {
        lock (_sync)
        {
            if (_gameProcess != null && !_gameProcess.HasExited)
            {
                ApplyPrioritySafe(_gameProcess, cfg.Priority);
            }
        }
    }

    private async Task MonitorProcessAsync(Process proc, Config launchCfg, CancellationToken token)
    {
        bool reachedRunning = false;
        int exitCode = 0;
        bool hasExitCode = false;

        try
        {
            // Wait up to 20 seconds for Terraria's game window to appear
            IntPtr hwnd = IntPtr.Zero;
            var sw = Stopwatch.StartNew();
            while (!proc.HasExited && sw.Elapsed < TimeSpan.FromSeconds(20) && !token.IsCancellationRequested)
            {
                proc.Refresh();
                hwnd = proc.MainWindowHandle;
                if (hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd))
                {
                    break;
                }
                await Task.Delay(200, token).ConfigureAwait(false);
            }

            if (!proc.HasExited)
            {
                reachedRunning = true;
                SetState(GameRunState.Running);

                if (hwnd != IntPtr.Zero && (launchCfg.PopupWindow || launchCfg.UseCustomRes))
                {
                    await Task.Delay(350, token).ConfigureAwait(false);
                    if (!proc.HasExited)
                    {
                        Native.ApplyWindowStyle(
                            hwnd,
                            launchCfg.PopupWindow,
                            launchCfg.UseCustomRes,
                            launchCfg.CustomResX,
                            launchCfg.CustomResY,
                            launchCfg.MonitorNum);
                    }
                }
            }

            await proc.WaitForExitAsync(token).ConfigureAwait(false);
            exitCode = proc.ExitCode;
            hasExitCode = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_gameProcess, proc))
                {
                    _gameProcess = null;
                }
            }

            try
            {
                proc.Dispose();
            }
            catch
            {
            }

            SetState(GameRunState.Idle);

            if (hasExitCode && (!reachedRunning || exitCode != 0))
            {
                string detail = ReadLastStubError();
                string msg = string.IsNullOrWhiteSpace(detail)
                    ? $"Terraria exited unexpectedly (exit code {exitCode}). Check Options → Open Stub Log for details."
                    : $"Terraria failed to start (exit code {exitCode}):\n\n{detail}\n\nOpen Options → Open Stub Log for the full log.";
                LaunchFailed?.Invoke(msg);
            }
            else
            {
                GameExited?.Invoke();
            }
        }
    }

    private string ReadLastStubError()
    {
        try
        {
            if (!File.Exists(StubLogPath)) return string.Empty;
            string[] lines = File.ReadAllLines(StubLogPath);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i].Contains("[ERROR]", StringComparison.OrdinalIgnoreCase))
                {
                    return lines[i].Trim();
                }
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    private void SetState(GameRunState newState)
    {
        if (_state == newState) return;
        _state = newState;
        StateChanged?.Invoke(newState);
    }

    internal static bool IsVanillaTerrariaAlreadyRunning()
    {
        return HasProcessByName("Terraria") || HasProcessByName("TerrariaFpsStub");
    }

    private static bool HasProcessByName(string processName)
    {
        try
        {
            Process[] processes = Process.GetProcessesByName(processName);
            bool any = processes.Length > 0;
            foreach (Process p in processes)
            {
                try { p.Dispose(); } catch { }
            }
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyPrioritySafe(Process proc, int priorityIndex)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.PriorityClass = Native.MapPriority(priorityIndex);
            }
        }
        catch
        {
        }
    }

    // Temporarily disabled while DXVK stability issues are investigated.
    internal const bool DxvkFeatureEnabled = false;

    internal static ProcessStartInfo PrepareRuntime(Config cfg, string dataDir)
        => PrepareRuntime(cfg, dataDir, DxvkFeatureEnabled);

    internal static ProcessStartInfo PrepareRuntime(Config cfg, string dataDir, bool allowDxvk)
    {
        string version = AppVersion.Display;
        byte[] stub = ReadRuntimeResource(StubExeResourceName);
        byte[] harmony = ReadRuntimeResource(HarmonyDllResourceName);
        string runtimeDir = Path.Combine(dataDir, "runtime", version, GetRuntimeBuildId(stub, harmony));
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetDirectoryName(cfg.GamePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false
        };

        // Windows searches the host executable directory before the game directory.
        // Keep the proxy out of the default host directory even after a crash.
        if (allowDxvk && cfg.EnableDxvk)
        {
            string sourceDir = Path.Combine(dataDir, "dxvk");
            Directory.CreateDirectory(sourceDir);
            string source = Path.Combine(sourceDir, "d3d9.dll");
            byte[] dll = ReadDxvk(source);
            runtimeDir = Path.Combine(runtimeDir, "dxvk");
            Directory.CreateDirectory(runtimeDir);
            ExtractResourceToFile(dll, Path.Combine(runtimeDir, "d3d9.dll"));
            psi.Environment["DXVK_LOG_PATH"] = sourceDir;
            psi.Environment["DXVK_STATE_CACHE_PATH"] = sourceDir;
            psi.Environment["DXVK_SHADER_CACHE_PATH"] = sourceDir;
        }
        else
        {
            Directory.CreateDirectory(runtimeDir);
        }

        string stubExePath = Path.Combine(runtimeDir, "TerrariaFpsStub.exe");
        string harmonyDllPath = Path.Combine(runtimeDir, "0Harmony.dll");

        ExtractResourceToFile(stub, stubExePath);
        ExtractResourceToFile(harmony, harmonyDllPath);

        psi.FileName = stubExePath;
        return psi;
    }

    internal static string GetDxvkSourcePath(string dataDir) => Path.Combine(dataDir, "dxvk", "d3d9.dll");

    internal static bool IsValidDxvkDll(byte[] dll)
    {
        if (dll == null || dll.Length == 0) return false;
        try
        {
            using var image = new PEReader(new MemoryStream(dll, writable: false));
            var headers = image.PEHeaders;
            return headers.IsDll && headers.CoffHeader.Machine == Machine.I386 &&
                   headers.PEHeader is { Magic: PEMagic.PE32, ExportTableDirectory.Size: >= 40 } &&
                   headers.CorHeader == null && ExportsDirect3DCreate9(image);
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static byte[] ReadDxvk(string source)
    {
        const string help = "Use the official DXVK x32/d3d9.dll or turn off DXVK in Settings.";
        if (!File.Exists(source))
            throw new FileNotFoundException($"Missing '{source}'. {help}");

        byte[] dll = File.ReadAllBytes(source);
        if (IsValidDxvkDll(dll))
            return dll;
        throw new InvalidDataException($"'{source}' is not a valid 32-bit Direct3D 9 DLL. {help}");
    }

    // Inspect export names without loading third-party native code in the launcher.
    private static bool ExportsDirect3DCreate9(PEReader image)
    {
        int rva = image.PEHeaders.PEHeader!.ExportTableDirectory.RelativeVirtualAddress;
        if (rva <= 0) return false;
        var exports = image.GetSectionData(rva).GetReader();
        if (exports.Length < 40) return false;
        exports.Offset = 24; // IMAGE_EXPORT_DIRECTORY.NumberOfNames
        int count = exports.ReadInt32();
        exports.ReadInt32(); // AddressOfFunctions
        int namesRva = exports.ReadInt32();
        if (namesRva <= 0) return false;
        var names = image.GetSectionData(namesRva).GetReader();
        if (count > names.Length / sizeof(int)) return false;
        const string entry = "Direct3DCreate9\0";
        for (int i = 0; i < count; i++)
        {
            int nameRva = names.ReadInt32();
            if (nameRva <= 0) return false;
            var name = image.GetSectionData(nameRva).GetReader();
            if (name.Length >= entry.Length && name.ReadUTF8(entry.Length) == entry) return true;
        }
        return false;
    }

    internal static string GetRuntimeBuildId(byte[] stub, byte[] harmony)
    {
        ArgumentNullException.ThrowIfNull(stub);
        ArgumentNullException.ThrowIfNull(harmony);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(stub.Length));
        hash.AppendData(stub);
        hash.AppendData(harmony);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static byte[] ReadRuntimeResource(string resourceName)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            throw new FileNotFoundException($"Embedded resource '{resourceName}' was not found. Rebuild the solution so TerrariaFpsStub is embedded.");
        }

        byte[] payload = new byte[stream.Length];
        int offset = 0;
        while (offset < payload.Length)
        {
            int read = stream.Read(payload, offset, payload.Length - offset);
            if (read <= 0) break;
            offset += read;
        }
        if (offset != payload.Length) throw new EndOfStreamException($"Embedded runtime resource '{resourceName}' is incomplete.");
        return payload;
    }

    private static void ExtractResourceToFile(byte[] payload, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            try
            {
                byte[] existing = File.ReadAllBytes(targetPath);
                if (existing.AsSpan().SequenceEqual(payload))
                {
                    return;
                }
            }
            catch
            {
            }
        }

        // Write atomically so a partially written stub is never executed.
        string tempPath = targetPath + ".tmp";
        File.WriteAllBytes(tempPath, payload);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    internal static List<string> BuildStubArgumentList(Config cfg, string pipeName)
    {
        var args = new List<string>
        {
            "--game", cfg.GamePath,
            "--pipe", pipeName,
            "--fps", cfg.EffectiveConfiguredFps.ToString(CultureInfo.InvariantCulture),
            "--powersave", cfg.UsePowerSave ? "1" : "0",
            "--ui-fps", cfg.UiFps.ToString(CultureInfo.InvariantCulture),
            "--powersavefps", cfg.PowerSaveFps.ToString(CultureInfo.InvariantCulture),
            "--interp", cfg.EnableInterpolation ? "1" : "0",
            "--interp-ent", cfg.InterpolateEntities ? "1" : "0",
            "--interp-gore", cfg.InterpolateGore ? "1" : "0",
            "--frameskip-off", cfg.ForceFrameSkipOff ? "1" : "0",
            "--disable-vsync", cfg.DisableVSync ? "1" : "0",
            "--profiler", cfg.EnableProfiler ? "1" : "0",
            "--tile-scratch", cfg.EnableTileScratch ? "1" : "0",
            "--nine-slice-batch", cfg.EnableNineSliceBatch ? "1" : "0",
            "--rt-stagger", cfg.EnableRtStagger ? "1" : "0",
            "--rt-slice", cfg.RtSliceCount.ToString(CultureInfo.InvariantCulture),
            "--gpu-light", cfg.EnableGpuLighting ? "1" : "0",
            "--water-opt", cfg.EnableWaterOpt ? "1" : "0",
            "--particle-cache", cfg.EnableParticleCache ? "1" : "0",
            "--entity-opt", cfg.EnableEntityOpt ? "1" : "0",
            "--text-cache", cfg.EnableTextCache ? "1" : "0"
        };

        if (cfg.UseCustomRes)
        {
            args.Add("--resolution");
            args.Add(FormattableString.Invariant($"{cfg.CustomResX}x{cfg.CustomResY}"));
        }

        if (!string.IsNullOrWhiteSpace(cfg.AdditionalCommandLine))
        {
            args.Add("--");
            args.AddRange(SplitCommandLine(cfg.AdditionalCommandLine));
        }

        return args;
    }

    /// <summary>
    /// Splits a Windows-style command line into arguments, honoring double quotes and
    /// backslash-escaped quotes. Keeps user-supplied extra launch arguments intact.
    /// </summary>
    internal static List<string> SplitCommandLine(string commandLine)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine)) return args;

        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int slashCount = 1;
                while (i + 1 < commandLine.Length && commandLine[i + 1] == '\\')
                {
                    slashCount++;
                    i++;
                }

                if (i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('\\', slashCount / 2);
                    if (slashCount % 2 == 1)
                    {
                        current.Append('"');
                        i++;
                    }
                    hasToken = true;
                }
                else
                {
                    current.Append('\\', slashCount);
                    hasToken = true;
                }
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            args.Add(current.ToString());
        }
        return args;
    }

    public void Dispose()
    {
        _configService.ConfigChanged -= OnConfigChanged;
        try
        {
            _monitorCts?.Cancel();
            _monitorCts?.Dispose();
        }
        catch
        {
        }
    }
}
