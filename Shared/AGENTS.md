# Shared/AGENTS.md

Rules for cross-targeted IPC wire contracts shared across projects.

## Dual-Target Compilation (`net48` + `net8.0-windows`)

- `Shared/IpcProtocol.cs` is compiled into **both** `net48` (`TerrariaFpsStub`) and nullable-enabled `net8.0-windows` (`unlockfps_terraria` and `tests/TerrariaFpsUnlocker.Tests`).
- Enforce strict `.NET Framework 4.8` compatibility: avoid `Span<T>`, `System.Text.Json`, `Math.Clamp`, `Index`/`Range`, `record`, target-typed `new` only if supported by the C# compiler without runtime deps, or any modern runtime helper dependencies.
- Keep `#nullable disable` in `Shared/IpcProtocol.cs` so it compiles cleanly under both targets.

## Protocol Changes & Compatibility

- Keep protocol parsing backward-tolerant of missing and unknown keys.
- Whenever changing protocol fields, update all of these together:
  - `Shared/IpcProtocol.cs`
  - `TerrariaFpsStub/IpcClient.cs`
  - `unlockfps_terraria/Services/IpcService.cs`
  - `TerrariaFpsStub/StubLaunchOptions.cs`
  - `unlockfps_terraria/Models/Config.cs`
  - `tests/TerrariaFpsUnlocker.Tests/IpcProtocolTests.cs`
