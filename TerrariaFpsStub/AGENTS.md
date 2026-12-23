# TerrariaFpsStub/AGENTS.md

Rules for the `TerrariaFpsStub` runtime host (`net48`, `x86`, `Prefer32Bit=true`, `LARGEADDRESSAWARE`).

## Strict `.NET Framework 4.8` Compatibility

- Avoid modern BCL APIs unavailable on .NET Framework 4.8 (e.g., `Span<T>`, `System.Text.Json`, `Math.Clamp`, `Index`/`Range`, `record`, target-typed `new` only if supported by the C# compiler without runtime deps, or any C# feature requiring newer runtime helpers).
- Keep `#nullable disable` in pure linked stub files (`StubLaunchOptions.cs`, `InterpolationEngine.cs`, `RuntimeSettings.cs`, `FrameProfiler.cs`) that compile into both `net48` and nullable-enabled `net8.0-windows` tests.
- Keep pure logic decoupled from Harmony/Terraria types when feasible so it can be linked directly into `TerrariaFpsUnlocker.Tests.csproj`.

## Harmony Hook Safety & Version Drift

- Never throw unhandled exceptions from Harmony patches into the game loop.
- Check method/field existence cleanly; report missing internals as `degraded` status via `RuntimeSettings.HookStatus` and `StubLogger.Warn(...)` rather than failing silently.
- Keep `SupportedTerrariaVersion` in `TerrariaHooks.cs` accurate when re-verifying against a new Terraria build.

## Zero-Allocation Hot Paths

- `Main.DoDraw`, `Main.Update`, `InterpolationEngine`, `FrameProfiler`, and any new per-frame hooks run at 144–240+ FPS on `net48` x86.
- Use pre-allocated arrays/buffers and compiled `DynamicMethod`/delegates rather than per-frame reflection, LINQ, boxing, or string allocations.

## Runtime Invariants

- Do not add Harmony teardown or `AppDomain.Unload` on exit; XNA/Steamworks teardown can hang and leave `TerrariaFpsStub.exe` running. Keep the existing `TerminateProcess` + exit watchdog behavior in `Program.cs`.
- Keep `Main.screenPosition` unmutated by interpolation; use guarded `PostDraw` restore so mid-draw teleports (pylons, Potion of Return, respawn) are never reverted.
- Do not install heavy profiler hooks unless `EnableProfiler` is enabled at launch.
- Share live settings and telemetry between IPC and game threads via `volatile` fields or `Volatile.Read`/`Volatile.Write` in `RuntimeSettings`.

## Profiling Workflow

- Measure before and after: when working on performance optimizations, use the built-in `FrameProfiler` (`%LocalAppData%\TerrariaFpsUnlocker\profiler.csv` and `Prof.*` lines in `%LocalAppData%\TerrariaFpsUnlocker\stub.log`) to verify impact on average draw time, `p95`/`p99`/max frame times, GC counts, and per-pass breakdown.
