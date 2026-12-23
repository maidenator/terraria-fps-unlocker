# AGENTS.md

Guidance for coding agents working in `terraria-fps-unlocker`.

## Workflow Rules

- **Shell**: Only use `bash` for shell commands and scripts (do not use PowerShell syntax or `.ps1` scripts unless explicitly requested).
- **Feature Branches**: Create a dedicated `feature/<name>` branch for each feature. Keep unrelated changes out of the feature branch. Merge it into `main` only after the relevant tests pass and the feature has been verified to work as intended.
- **Release Notes & Changelogs**: Write release notes and changelogs in plain, easy-to-read language for Terraria players. Avoid heavy graphics/engine jargon (such as `RenderTarget2D`, `PEReader`, `transpiler`, `SpriteBatch`, or `IL`) and focus on what players actually feel in-game (smoother movement, faster biomes/boss fights, simpler toggles).

## Build & Test Commands

```bash
# Solution build and tests (same as CI)
dotnet restore terraria-fps-unlocker.sln
dotnet build terraria-fps-unlocker.sln -c Release --no-restore
dotnet test terraria-fps-unlocker.sln -c Release --no-build --verbosity normal

# Full release publish (builds stub, embeds resources, outputs ./out/unlockfps_terraria.exe)
./Build.cmd
```

Notes:
- Building `unlockfps_terraria` automatically builds and stages `TerrariaFpsStub.exe` and `0Harmony.dll` into `unlockfps_terraria/Resources/`.
- `.\Build.cmd` fails cleanly if `out\unlockfps_terraria.exe` is currently running; close the launcher first.

## Universal Invariants

- **Never modify game files on disk**: Never modify or write files inside the user's Terraria installation unless explicitly behind an opt-in, launcher-managed toggle.
- **Keep IPC changes synced**: Update `Shared/IpcProtocol.cs`, `IpcClient.cs`, `IpcService.cs`, `StubLaunchOptions.cs`, `Config.cs`, and `IpcProtocolTests.cs` together. Keep protocol parsing backward-tolerant of missing/unknown keys.

## Documentation & Scoped Rules

- **Architecture & repo layout**: Read `docs/agents/architecture.md` for project overview, directory layout, and cross-project wiring.
- **Optimization roadmap**: Read `ROADMAP.md` only when planning or implementing rendering/performance roadmap features.
- **Domain-specific rules**:
  - `TerrariaFpsStub/AGENTS.md` — `net48` x86 runtime host, Harmony safety, zero-allocation hot paths, and profiling.
  - `Shared/AGENTS.md` — cross-targeted IPC wire contracts (`net48` + `net8.0-windows`).
  - `unlockfps_terraria/AGENTS.md` — `net8.0-windows` WinForms launcher, config sanitization, and runtime storage.
  - `tests/AGENTS.md` — xUnit tests and linked `net48` stub source files.
