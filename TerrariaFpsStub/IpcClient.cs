using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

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
                    // Launcher pipe not listening yet; retry briefly.
                }
                catch (IOException)
                {
                    // Pipe disconnected; retry if launcher restarts.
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
            return string.Format(
                CultureInfo.InvariantCulture,
                "TELEMETRY|fps={0:F1}|tps={1:F1}|focused={2}|menu={3}|status={4}",
                _settings.CurrentRenderFps,
                _settings.CurrentUpdateTps,
                _settings.IsGameFocused ? 1 : 0,
                _settings.IsInGameMenu ? 1 : 0,
                (_settings.HookStatus ?? "Unknown").Replace('|', '/').Replace('\n', ' ').Replace('\r', ' '));
        }

        private void HandleCommand(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            string[] parts = line.Split('|');
            if (parts.Length == 0) return;

            if (string.Equals(parts[0], "CONFIG", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 1; i < parts.Length; i++)
                {
                    int eq = parts[i].IndexOf('=');
                    if (eq <= 0) continue;

                    string key = parts[i].Substring(0, eq).Trim();
                    string val = parts[i].Substring(eq + 1).Trim();

                    switch (key)
                    {
                        case "fps":
                            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
                                _settings.TargetFps = fps <= 0 ? 0 : Math.Max(30, Math.Min(1000, fps));
                            break;
                        case "powersave":
                            _settings.PowerSaveEnabled = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "powersavefps":
                            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int psFps))
                                _settings.PowerSaveFps = Math.Max(10, Math.Min(120, psFps));
                            break;
                        case "interp":
                            _settings.EnableInterpolation = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "interp_ent":
                            _settings.InterpolateEntities = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "interp_gore":
                            _settings.InterpolateGore = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "frameskip_off":
                            _settings.ForceFrameSkipOff = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                    }
                }
            }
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
