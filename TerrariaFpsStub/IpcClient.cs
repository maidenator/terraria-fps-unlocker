using System;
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
                            long lastTelemetryTick = Environment.TickCount;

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

                                    HandleCommand(line);
                                    readTask = reader.ReadLineAsync();
                                }

                                int now = Environment.TickCount;
                                if (unchecked(now - lastTelemetryTick) >= 250)
                                {
                                    lastTelemetryTick = now;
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

        private void HandleCommand(string line)
        {
            IpcProtocol.TryParseConfig(line, (key, val) =>
            {
                switch (key)
                {
                    case "fps":
                        if (int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int fps))
                            _settings.TargetFps = fps <= 0 ? 0 : Math.Max(30, Math.Min(1000, fps));
                        break;
                    case "powersave":
                        if (IpcProtocol.TryParseBool(val, out bool powerSave))
                            _settings.PowerSaveEnabled = powerSave;
                        break;
                    case "powersavefps":
                        if (int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int psFps))
                            _settings.PowerSaveFps = Math.Max(10, Math.Min(120, psFps));
                        break;
                    case "interp":
                        if (IpcProtocol.TryParseBool(val, out bool interp))
                            _settings.EnableInterpolation = interp;
                        break;
                    case "interp_ent":
                        if (IpcProtocol.TryParseBool(val, out bool interpEnt))
                            _settings.InterpolateEntities = interpEnt;
                        break;
                    case "interp_gore":
                        if (IpcProtocol.TryParseBool(val, out bool interpGore))
                            _settings.InterpolateGore = interpGore;
                        break;
                    case "frameskip_off":
                        if (IpcProtocol.TryParseBool(val, out bool frameSkipOff))
                            _settings.ForceFrameSkipOff = frameSkipOff;
                        break;
                    case "profiler":
                        if (IpcProtocol.TryParseBool(val, out bool enableProfiler))
                            _settings.EnableProfiler = enableProfiler;
                        break;
                    case "tile_scratch":
                        if (IpcProtocol.TryParseBool(val, out bool tileScratch))
                            _settings.EnableTileScratch = tileScratch;
                        break;
                    case "nine_slice_batch":
                        if (IpcProtocol.TryParseBool(val, out bool nineSliceBatch))
                            _settings.EnableNineSliceBatch = nineSliceBatch;
                        break;
                    case "rt_stagger":
                        if (IpcProtocol.TryParseBool(val, out bool rtStagger))
                            _settings.EnableRtStagger = rtStagger;
                        break;
                    case "rt_slice":
                        if (int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int rtSlice))
                            _settings.RtSliceCount = Math.Max(0, Math.Min(16, rtSlice));
                        break;
                    case "gpu_light":
                        if (IpcProtocol.TryParseBool(val, out bool gpuLight))
                            _settings.EnableGpuLighting = gpuLight;
                        break;
                }
            });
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
