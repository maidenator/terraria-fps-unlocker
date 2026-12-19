using System.Text.Json;
using unlockfps_terraria.Models;

namespace unlockfps_terraria.Services;

public sealed class ConfigService
{
    private const string ConfigFileName = "fps_config.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _configPath;
    private readonly object _sync = new();

    public Config Config { get; private set; } = new();

    public event Action<Config>? ConfigChanged;

    public ConfigService()
    {
        _configPath = Path.Combine(AppContext.BaseDirectory, ConfigFileName);
        Load();
    }

    public void Load()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    string json = File.ReadAllText(_configPath);
                    var loaded = JsonSerializer.Deserialize<Config>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Sanitize();
                        Config = loaded;
                        return;
                    }
                }
            }
            catch
            {
                // Fall back to defaults if config file is corrupted.
            }

            Config = new Config();
            Config.Sanitize();
            SaveInternal();
        }
    }

    public void Save()
    {
        Config snapshot;
        lock (_sync)
        {
            Config.Sanitize();
            SaveInternal();
            snapshot = Config.Clone();
        }

        ConfigChanged?.Invoke(snapshot);
    }

    public void Update(Action<Config> mutator)
    {
        Config snapshot;
        lock (_sync)
        {
            mutator(Config);
            Config.Sanitize();
            SaveInternal();
            snapshot = Config.Clone();
        }

        ConfigChanged?.Invoke(snapshot);
    }

    private void SaveInternal()
    {
        try
        {
            string tempPath = _configPath + ".tmp";
            string json = JsonSerializer.Serialize(Config, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _configPath, overwrite: true);
        }
        catch
        {
            // Ignore write errors if directory is read-only.
        }
    }
}
