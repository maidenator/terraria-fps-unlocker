using System.Text.Json;
using unlockfps_terraria.Models;
using unlockfps_terraria.Utility;

namespace unlockfps_terraria.Services;

internal enum UpdateChannel { Stable, Experimental }

public sealed class ConfigService : IDisposable
{
    private const string ConfigFileName = "fps_config.json";
    private const int SaveDebounceMs = 400;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _configPath;
    private readonly string _legacyConfigPath;
    private readonly string _channelPath;
    private readonly bool _experimental;
    internal UpdateChannel Channel { get; private set; }
    private readonly object _sync = new();
    private readonly System.Threading.Timer _saveTimer;

    private bool _savePending;
    private bool _disposed;

    public Config Config { get; private set; } = new();
    public string ConfigPath => _configPath;
    public string? LastSaveError { get; private set; }

    public event Action<Config>? ConfigChanged;
    public event Action<string>? SaveFailed;

    public ConfigService() : this(null, AppVersion.Experimental)
    {
    }

    /// <summary>
    /// Creates a config service rooted at <paramref name="baseDirectory"/> (used by tests).
    /// When null, settings live in %LocalAppData%\TerrariaFpsUnlocker and are migrated from
    /// the legacy location next to the executable on first run.
    /// </summary>
    internal ConfigService(string? baseDirectory, bool experimental = false)
    {
        string configDir = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerrariaFpsUnlocker");
        _experimental = experimental;
        _configPath = Path.Combine(configDir, experimental ? "fps_config.experimental.json" : ConfigFileName);
        _legacyConfigPath = Path.Combine(experimental ? configDir : AppContext.BaseDirectory, ConfigFileName);
        _channelPath = Path.Combine(configDir, "update-channel.txt");
        _saveTimer = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);

        Load();
        try
        {
            if (File.Exists(_channelPath))
                Channel = File.ReadAllText(_channelPath).Trim() == "Experimental" ? UpdateChannel.Experimental : UpdateChannel.Stable;
            else if (experimental)
                SetChannel(UpdateChannel.Experimental);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastSaveError = ex.Message;
        }
    }

    internal void SetChannel(UpdateChannel channel)
    {
        lock (_sync)
        {
            string? dir = Path.GetDirectoryName(_channelPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string temp = _channelPath + ".tmp";
            File.WriteAllText(temp, channel.ToString());
            File.Move(temp, _channelPath, overwrite: true);
            Channel = channel;
        }
    }

    public void Load()
    {
        lock (_sync)
        {
            try
            {
                string? pathToLoad = File.Exists(_configPath)
                    ? _configPath
                    : (!string.Equals(_legacyConfigPath, _configPath, StringComparison.OrdinalIgnoreCase) && File.Exists(_legacyConfigPath)
                        ? _legacyConfigPath
                        : null);

                if (pathToLoad != null)
                {
                    string json = File.ReadAllText(pathToLoad);
                    var loaded = JsonSerializer.Deserialize<Config>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Sanitize();
                        Config = loaded;
                        if (pathToLoad != _configPath)
                        {
                            // Seed a new experimental profile once, without carrying over old trial flags.
                            if (_experimental) Config.DisableVSync = Config.EnableTileScratch = Config.EnableNineSliceBatch = false;
                            _savePending = true;
                            SavePendingInternal();
                        }
                        return;
                    }
                }
            }
            catch
            {
                BackupCorruptConfig();
            }

            Config = new Config();
            Config.Sanitize();
            _savePending = true;
            SavePendingInternal();
        }
    }

    /// <summary>Immediately persists the current config and notifies listeners.</summary>
    public void Save()
    {
        Config snapshot;
        lock (_sync)
        {
            Config.Sanitize();
            _savePending = true;
            SavePendingInternal();
            snapshot = Config.Clone();
        }

        ConfigChanged?.Invoke(snapshot);
    }

    /// <summary>
    /// Updates the in-memory config immediately, notifies listeners right away (so live IPC updates
    /// stay instant), and debounces the disk write so slider drags don't hammer the filesystem.
    /// </summary>
    public void Update(Action<Config> mutator)
    {
        Config snapshot;
        lock (_sync)
        {
            mutator(Config);
            Config.Sanitize();
            _savePending = true;
            _saveTimer.Change(SaveDebounceMs, Timeout.Infinite);
            snapshot = Config.Clone();
        }

        ConfigChanged?.Invoke(snapshot);
    }

    /// <summary>Writes any pending debounced changes immediately.</summary>
    public void Flush()
    {
        lock (_sync)
        {
            try
            {
                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                // Timer callback raced with Dispose; still flush below.
            }

            if (!_savePending) return;
            SavePendingInternal();
        }
    }

    private void SavePendingInternal()
    {
        _savePending = false;
        try
        {
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = _configPath + ".tmp";
            string json = JsonSerializer.Serialize(Config, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _configPath, overwrite: true);
            LastSaveError = null;
        }
        catch (Exception ex)
        {
            LastSaveError = ex.Message;
            SaveFailed?.Invoke(ex.Message);
        }
    }

    private void BackupCorruptConfig()
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            string backupPath = _configPath + ".corrupt.bak";
            File.Copy(_configPath, backupPath, overwrite: true);
        }
        catch
        {
            // Best effort only.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Flush();
        }
        catch
        {
        }
        _saveTimer.Dispose();
    }
}
