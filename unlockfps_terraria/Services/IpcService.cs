using System.IO.Pipes;
using System.Text;
using TerrariaFpsShared;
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

    // Fixed session-local pipe name so a restarted launcher can reconnect to a still-running game.
    public string PipeName { get; } = "terraria_fps_unlocker";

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
        if (!IpcProtocol.TryParseTelemetry(line, out IpcTelemetryMessage message))
            return;

        UpdateTelemetry(new TelemetrySnapshot(
            message.Fps,
            message.Tps,
            message.Focused,
            message.Menu,
            message.Status,
            true));
    }

    private void UpdateTelemetry(TelemetrySnapshot snapshot)
    {
        LatestTelemetry = snapshot;
        TelemetryUpdated?.Invoke(snapshot);
    }

    internal static string BuildConfigLine(Config cfg)
    {
        return IpcProtocol.BuildConfig(new IpcConfigMessage
        {
            Fps = cfg.EffectiveConfiguredFps,
            PowerSave = cfg.UsePowerSave,
            PowerSaveFps = cfg.PowerSaveFps,
            UiFps = cfg.UiFps,
            Interpolation = cfg.EnableInterpolation,
            InterpolateEntities = cfg.InterpolateEntities,
            InterpolateGore = cfg.InterpolateGore,
            FrameSkipOff = cfg.ForceFrameSkipOff,
            EnableProfiler = cfg.EnableProfiler,
            EnableTileScratch = cfg.EnableTileScratch,
            EnableNineSliceBatch = cfg.EnableNineSliceBatch,
            EnableRtStagger = cfg.EnableRtStagger,
            RtSliceCount = cfg.RtSliceCount,
            EnableGpuLighting = cfg.EnableGpuLighting,
            EnableWaterOpt = cfg.EnableWaterOpt,
            EnableParticleCache = cfg.EnableParticleCache,
            EnableEntityOpt = cfg.EnableEntityOpt,
            EnableTextCache = cfg.EnableTextCache
        });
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
