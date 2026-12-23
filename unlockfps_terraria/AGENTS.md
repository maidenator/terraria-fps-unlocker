# unlockfps_terraria/AGENTS.md

Rules for the `unlockfps_terraria` WinForms launcher.

## Target & C# Conventions

- Targets `net8.0-windows` with `<Nullable>enable</Nullable>` and `<ImplicitUsings>enable</ImplicitUsings>`.
- Published as a single-file executable to `out/unlockfps_terraria.exe`.
- Building `unlockfps_terraria` automatically builds and stages `TerrariaFpsStub.exe` and `0Harmony.dll` into `unlockfps_terraria/Resources/` via the MSBuild target `BuildAndStageStub`.

## Config, Storage & IPC Sync

- Keep `Config.Sanitize()` in `Models/Config.cs` in sync with any new options.
- When changing IPC options or telemetry, update `Shared/IpcProtocol.cs`, `IpcClient.cs`, `IpcService.cs`, `StubLaunchOptions.cs`, `Config.cs`, and `IpcProtocolTests.cs` together.
- Never modify or write files inside the user's Terraria installation unless explicitly behind an opt-in, launcher-managed toggle.
- Keep extracted runtime binaries under `%LocalAppData%\TerrariaFpsUnlocker\runtime\<version>\`.
