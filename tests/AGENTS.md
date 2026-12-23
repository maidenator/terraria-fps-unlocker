# tests/AGENTS.md

Rules for `tests/TerrariaFpsUnlocker.Tests`.

## Target & Conventions

- xUnit test project targeting `net8.0-windows` with `<Nullable>enable</Nullable>` and `<ImplicitUsings>enable</ImplicitUsings>`.

## Linked `net48` Source Files

- `TerrariaFpsUnlocker.Tests.csproj` references `unlockfps_terraria` and directly links pure `net48` files from `TerrariaFpsStub/` (`StubLaunchOptions.cs`, `InterpolationEngine.cs`, `RuntimeSettings.cs`, `FrameProfiler.cs`) and `Shared/IpcProtocol.cs` so stub logic can be tested without Harmony or game binaries.
- Any edits made to those linked source files must preserve strict `.NET Framework 4.8` compatibility (no `Span<T>`, `System.Text.Json`, `Math.Clamp`, `Index`/`Range`, `record`, or modern runtime deps) and keep `#nullable disable`.

## Protocol Tests

- Update `IpcProtocolTests.cs` whenever `Shared/IpcProtocol.cs` changes.
