# Architecture & Repository Layout

## Project Overview

Non-destructive Windows FPS unlocker, high-refresh interpolation engine, and performance runtime host for **Vanilla Terraria** (Steam / GOG, tested on **1.4.6.2**). Game files on disk are never modified or patched; `Terraria.exe` is hosted inside a child `AppDomain` with runtime Harmony patches.

## Repository Layout

- `unlockfps_terraria/` — WinForms launcher (`net8.0-windows`, single-file publish to `out/unlockfps_terraria.exe`).
  - `Models/Config.cs` — persistent config, `TelemetrySnapshot`, `GameRunState`.
  - `Services/` — `ConfigService`, `GameLocatorService`, `IpcService`, `ProcessService`.
  - `UI/` — `MainForm`, `SettingsForm`, `SetupForm`, `AboutForm`, `AppIconFactory`.
  - `Resources/` — embedded `app.ico`, plus staged `TerrariaFpsStub.exe` and `0Harmony.dll` built automatically by MSBuild target `BuildAndStageStub`.
- `TerrariaFpsStub/` — Runtime host (`net48`, `x86`, `Prefer32Bit=true`, stamped `LARGEADDRESSAWARE` for 4 GB address space).
  - `Program.cs` — child `AppDomain` bootstrap, `AssemblyResolve` (stub dir → game dir → embedded resources inside `Terraria.exe`), exit watchdog, `TerminateProcess` shutdown.
  - `TerrariaHooks.cs` — Harmony hooks on `Game.BeginRun`, `Main.Update`, `Main.DoDraw` (pacing, interpolation, 15 Hz Color lighting transpiler, high-FPS mouse refresh).
  - `InterpolationEngine.cs` — compiled IL delegates (`DynamicMethod`) for zero-reflection tick sampling, interpolation, weapon swing, camera pan, mount-transition snapping, and guarded `PostDraw` restore.
  - `FramePacer.cs` & `HighResolutionTimer.cs` — high-resolution waitable timer plus a short spin; falls back to `Sleep` + `SpinWait` with `winmm` 1 ms timer resolution on older Windows.
  - `FrameProfiler.cs` & `FrameProfilerHooks.cs` — opt-in, zero-per-frame-allocation pass profiler with rolling percentiles (`p95`/`p99`) and CSV export (`%LocalAppData%\TerrariaFpsUnlocker\profiler.csv`).
  - `RuntimeSettings.cs` — thread-safe volatile settings/telemetry + cross-AppDomain `StubLogger` (`%LocalAppData%\TerrariaFpsUnlocker\stub.log`).
  - `IpcClient.cs` — client for named pipe `terraria_fps_unlocker`.
  - `StubLaunchOptions.cs` — CLI arg parsing from launcher to stub.
- `Shared/IpcProtocol.cs` — Pipe wire format compiled into **both** `net48` and `net8.0-windows`.
- `tests/TerrariaFpsUnlocker.Tests/` — xUnit test project (`net8.0-windows`) referencing the launcher and **linking pure stub files** (`StubLaunchOptions.cs`, `InterpolationEngine.cs`, `RuntimeSettings.cs`, `FrameProfiler.cs`) so stub logic can be tested without Harmony or game binaries.
- `Build.cmd` — Builds `TerrariaFpsStub` (Release) and publishes single-file `out\unlockfps_terraria.exe` (accepts optional `[version] [assemblyVersion]`).
- `Directory.Build.props` — shared `<Version>` and `<LangVersion>latest</LangVersion>`.
- `.github/workflows/` — `ci.yml` (restore, build, test on `main`/`dev`/PRs) and `release.yml`.
