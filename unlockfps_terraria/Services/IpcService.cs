using System.Globalization;
using System.IO.Pipes;
using System.Text;
using unlockfps_terraria.Models;

namespace unlockfps_terraria.Services;

public sealed class IpcService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _writeLock = new();

    private StreamWriter? _activeWriter;
    private Task? _serverTask;
    private bool _disposed;

    public string PipeName { get; } = $"terraria_fps_unlocker_{Environment.ProcessId}";

    public TelemetrySnapshot LatestTelemetry { get; private set; } = TelemetrySnapshot.Disconnected;

    public event Action<TelemetrySnapshot>? TelemetryUpdated;

    public IpcService(ConfigService configService)
    {
        _configService = configService;
        _configService.ConfigChanged += OnConfigChanged;
    }

    public void Start()
    {
        if (_serverTask != null) return;
        _serverTask = Task.Run(() => RunServerLoopAsync(_cts.Token));
    }

    public void PushConfig(Config config)
    {
        string line = BuildConfigLine(config);
        lock (_writeLock)
        {
            if (_activeWriter == null) return;
            try
            {
                _activeWriter.WriteLine(line);
            }
            catch
            {
                // Pipe disconnected; will resend when client reconnects.
            }
        }
    }

    private void OnConfigChanged(Config config)
    {
        PushConfig(config);
    }

    private async Task RunServerLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

                lock (_writeLock)
                {
                    _activeWriter = writer;
                }

                // Immediately push latest config upon stub connection
                PushConfig(_configService.Config);

                while (!token.IsCancellationRequested && server.IsConnected)
                {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    ParseTelemetryLine(line);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient pipe disconnect; reset and accept next connection.
            }
            finally
            {
                lock (_writeLock)
                {
                    _activeWriter = null;
                }

                UpdateTelemetry(TelemetrySnapshot.Disconnected);
            }

            if (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(200, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void ParseTelemetryLine(string line)
    {
        if (!line.StartsWith("TELEMETRY|", StringComparison.OrdinalIgnoreCase))
            return;

        double fps = 0;
        double tps = 0;
        bool focused = true;
        bool menu = false;
        string status = "Active";

        string[] parts = line.Split('|');
        for (int i = 1; i < parts.Length; i++)
        {
            int eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;

            string key = parts[i][..eq];
            string val = parts[i][(eq + 1)..];

            switch (key)
            {
                case "fps":
                    double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out fps);
                    break;
                case "tps":
                    double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out tps);
                    break;
                case "focused":
                    focused = val == "1";
                    break;
                case "menu":
                    menu = val == "1";
                    break;
                case "status":
                    status = val;
                    break;
            }
        }

        UpdateTelemetry(new TelemetrySnapshot(fps, tps, focused, menu, status, true));
    }

    private void UpdateTelemetry(TelemetrySnapshot snapshot)
    {
        LatestTelemetry = snapshot;
        TelemetryUpdated?.Invoke(snapshot);
    }

    private static string BuildConfigLine(Config cfg)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "CONFIG|fps={0}|powersave={1}|powersavefps={2}|interp={3}|interp_ent={4}|interp_gore={5}|frameskip_off={6}",
            cfg.EffectiveConfiguredFps,
            cfg.UsePowerSave ? 1 : 0,
            cfg.PowerSaveFps,
            cfg.EnableInterpolation ? 1 : 0,
            cfg.InterpolateEntities ? 1 : 0,
            cfg.InterpolateGore ? 1 : 0,
            cfg.ForceFrameSkipOff ? 1 : 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configService.ConfigChanged -= OnConfigChanged;

        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        _cts.Dispose();
    }
}
