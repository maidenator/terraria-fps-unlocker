#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using TerrariaFpsShared;

namespace TerrariaFpsStub
{
    internal sealed class IpcClient : IDisposable
    {
        private readonly string _pipeName;
        private readonly RuntimeSettings _settings;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private Thread _workerThread;

        public IpcClient(string pipeName, RuntimeSettings settings)
        {
            _pipeName = pipeName;
            _settings = settings;
        }

        public void Start()
        {
            if (string.IsNullOrWhiteSpace(_pipeName))
            {
                StubLogger.Warn("No IPC pipe name provided; running with initial CLI settings only.");
                return;
            }

            _workerThread = new Thread(RunLoop)
            {
                Name = "TerrariaFpsStub.IPC",
                IsBackground = true
            };
            _workerThread.Start();
        }

        private void RunLoop()
        {
            var token = _cts.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                    {
                        pipe.Connect(2000);
                        StubLogger.Info($"Connected to launcher IPC pipe '{_pipeName}'.");

                        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true))
                        using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                        {
                            var readTask = reader.ReadLineAsync();
                            long telemetryIntervalTicks = Stopwatch.Frequency / 4; // 250 ms
                            long lastTelemetryStamp = Stopwatch.GetTimestamp();

                            while (!token.IsCancellationRequested && pipe.IsConnected)
                            {
                                if (readTask.IsCompleted)
                                {
                                    string line = readTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion
                                        ? readTask.Result
                                        : null;

                                    if (line == null)
                                    {
                                        break; // Pipe closed by launcher
                                    }

                                    string changes = HandleCommand(line);
                                    if (changes != null) StubLogger.Info("Settings: IPC " + changes);
                                    readTask = reader.ReadLineAsync();
                                }

                                long now = Stopwatch.GetTimestamp();
                                if (now - lastTelemetryStamp >= telemetryIntervalTicks)
                                {
                                    lastTelemetryStamp = now;
                                    string telemetry = BuildTelemetryLine();
                                    writer.WriteLine(telemetry);
                                }

                                Thread.Sleep(25);
                            }
                        }
                    }
                }
                catch (TimeoutException)
                {
                    // Launcher pipe not listening yet; retry.
                }
                catch (IOException)
                {
                    // Pipe disconnected; retry so a restarted launcher can reconnect.
                }
                catch (Exception ex)
                {
                    StubLogger.Warn($"IPC loop notice: {ex.Message}");
                }

                if (!token.IsCancellationRequested)
                {
                    Thread.Sleep(500);
                }
            }
        }

        private string BuildTelemetryLine()
        {
            return IpcProtocol.BuildTelemetry(new IpcTelemetryMessage
            {
                Fps = _settings.CurrentRenderFps,
                Tps = _settings.CurrentUpdateTps,
                Focused = _settings.IsGameFocused,
                Menu = _settings.IsInGameMenu,
                Status = _settings.HookStatus ?? "Unknown"
            });
        }

        // Only record recognized, sanitized values. Reconnects resend the entire config.
        internal string HandleCommand(string line)
        {
            StringBuilder changes = null;
            void Record(string text)
            {
                if (changes == null) changes = new StringBuilder();
                else changes.Append("; ");
                changes.Append(text);
            }
            IpcProtocol.TryParseConfig(line, (key, val) =>
            {
                bool Toggle(string name, bool previous)
                {
                    if (!IpcProtocol.TryParseBool(val, out bool next))
                    {
                        Record($"{name} rejected (invalid boolean)");
                        return previous;
                    }
                    if (next != previous) Record($"{name}: {previous} -> {next}");
                    return next;
                }
                int Number(string name, int previous, int min, int max)
                {
                    if (!int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value))
                    {
                        Record($"{name} rejected (invalid integer)");
                        return previous;
                    }
                    int next = key == "fps" && value <= 0 ? 0 : Math.Max(min, Math.Min(max, value));
                    if (next != previous) Record($"{name}: {previous} -> {next}");
                    return next;
                }
                switch (key)
                {
                    case "fps": _settings.TargetFps = Number(nameof(_settings.TargetFps), _settings.TargetFps, 30, 1000); break;
                    case "powersave": _settings.PowerSaveEnabled = Toggle(nameof(_settings.PowerSaveEnabled), _settings.PowerSaveEnabled); break;
                    case "ui_fps": _settings.UiFps = Number(nameof(_settings.UiFps), _settings.UiFps, 0, 1000); break;
                    case "powersavefps": _settings.PowerSaveFps = Number(nameof(_settings.PowerSaveFps), _settings.PowerSaveFps, 10, 120); break;
                    case "interp": _settings.EnableInterpolation = Toggle(nameof(_settings.EnableInterpolation), _settings.EnableInterpolation); break;
                    case "interp_ent": _settings.InterpolateEntities = Toggle(nameof(_settings.InterpolateEntities), _settings.InterpolateEntities); break;
                    case "interp_gore": _settings.InterpolateGore = Toggle(nameof(_settings.InterpolateGore), _settings.InterpolateGore); break;
                    case "frameskip_off": _settings.ForceFrameSkipOff = Toggle(nameof(_settings.ForceFrameSkipOff), _settings.ForceFrameSkipOff); break;
                    case "profiler": _settings.EnableProfiler = Toggle(nameof(_settings.EnableProfiler), _settings.EnableProfiler); break;
                    case "tile_scratch": _settings.EnableTileScratch = Toggle(nameof(_settings.EnableTileScratch), _settings.EnableTileScratch); break;
                    case "nine_slice_batch": _settings.EnableNineSliceBatch = Toggle(nameof(_settings.EnableNineSliceBatch), _settings.EnableNineSliceBatch); break;
                    case "rt_stagger": _settings.EnableRtStagger = Toggle(nameof(_settings.EnableRtStagger), _settings.EnableRtStagger); break;
                    case "rt_slice": _settings.RtSliceCount = Number(nameof(_settings.RtSliceCount), _settings.RtSliceCount, 0, 16); break;
                    case "gpu_light": _settings.EnableGpuLighting = Toggle(nameof(_settings.EnableGpuLighting), _settings.EnableGpuLighting); break;
                    case "water_opt": _settings.EnableWaterOpt = Toggle(nameof(_settings.EnableWaterOpt), _settings.EnableWaterOpt); break;
                    case "particle_cache": _settings.EnableParticleCache = Toggle(nameof(_settings.EnableParticleCache), _settings.EnableParticleCache); break;
                    case "entity_opt": _settings.EnableEntityOpt = Toggle(nameof(_settings.EnableEntityOpt), _settings.EnableEntityOpt); break;
                    case "text_cache": _settings.EnableTextCache = Toggle(nameof(_settings.EnableTextCache), _settings.EnableTextCache); break;
                }
            });
            return changes?.ToString();
        }

        public void Dispose()
        {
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
}
