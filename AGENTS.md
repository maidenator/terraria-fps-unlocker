# AGENTS.md

Guidance for coding agents working in `terraria-fps-unlocker`.

## Shell

Only use `bash` for shell commands and scripts (do not use PowerShell syntax or `.ps1` scripts unless explicitly requested).

## Release Notes & Changelogs

Write release notes and changelogs in plain, easy-to-read language for Terraria players. Avoid heavy graphics/engine jargon (such as `RenderTarget2D`, `PEReader`, `transpiler`, `SpriteBatch`, or `IL`) and focus on what players actually feel in-game (smoother movement, faster biomes/boss fights, simpler toggles).

## Feature Branches

Create a dedicated `feature/<name>` branch for each feature. Keep unrelated changes out of the feature branch. Merge it into `main` only after the relevant tests pass and the feature has been verified to work as intended.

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
  - `FramePacer.cs` — hybrid `Sleep` + `SpinWait` pacer with `winmm` 1 ms timer resolution.
  - `FrameProfiler.cs` & `FrameProfilerHooks.cs` — opt-in, zero-per-frame-allocation pass profiler with rolling percentiles (`p95`/`p99`) and CSV export (`%LocalAppData%\TerrariaFpsUnlocker\profiler.csv`).
  - `RuntimeSettings.cs` — thread-safe volatile settings/telemetry + cross-AppDomain `StubLogger` (`%LocalAppData%\TerrariaFpsUnlocker\stub.log`).
  - `IpcClient.cs` — client for named pipe `terraria_fps_unlocker`.
  - `StubLaunchOptions.cs` — CLI arg parsing from launcher to stub.
- `Shared/IpcProtocol.cs` — Pipe wire format compiled into **both** `net48` and `net8.0-windows`.
- `tests/TerrariaFpsUnlocker.Tests/` — xUnit test project (`net8.0-windows`) referencing the launcher and **linking pure stub files** (`StubLaunchOptions.cs`, `InterpolationEngine.cs`, `RuntimeSettings.cs`, `FrameProfiler.cs`) so stub logic can be tested without Harmony or game binaries.
- `Build.cmd` — Builds `TerrariaFpsStub` (Release) and publishes single-file `out\unlockfps_terraria.exe` (accepts optional `[version] [assemblyVersion]`).
- `Directory.Build.props` — shared `<Version>` and `<LangVersion>latest</LangVersion>`.
- `.github/workflows/` — `ci.yml` (restore, build, test on `main`/`dev`/PRs) and `release.yml`.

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

## Cross-Target & Coding Conventions

- **`net48` compatibility is strict** in `TerrariaFpsStub/` and `Shared/IpcProtocol.cs`:
  - Avoid modern BCL APIs unavailable on .NET Framework 4.8 (e.g., `Span<T>`, `System.Text.Json`, `Math.Clamp`, `Index`/`Range`, `record`, target-typed `new` only if supported by C# compiler without runtime deps).
  - Keep `#nullable disable` in `Shared/IpcProtocol.cs` and pure linked stub files that compile into both `net48` and nullable-enabled `net8.0-windows` tests.
  - Keep pure logic decoupled from Harmony/Terraria types when feasible so it can be linked directly into `TerrariaFpsUnlocker.Tests.csproj`.
- **`unlockfps_terraria/` and tests**: `net8.0-windows`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`.
- **IPC changes**: Update `Shared/IpcProtocol.cs`, `IpcClient.cs`, `IpcService.cs`, `StubLaunchOptions.cs`, `Config.cs`, and `IpcProtocolTests.cs` together. Keep protocol parsing backward-tolerant of missing/unknown keys.
- **Settings & telemetry**: Share live values between IPC and game threads via `volatile` fields or `Volatile.Read`/`Volatile.Write` in `RuntimeSettings`. Keep `Config.Sanitize()` in sync with new options.
- **Hook safety & version drift**:
  - Never throw unhandled exceptions from Harmony patches into the game loop.
  - Check method/field existence cleanly; report missing internals as `degraded` status via `RuntimeSettings.HookStatus` and `StubLogger.Warn(...)` rather than failing silently.
  - Keep `SupportedTerrariaVersion` in `TerrariaHooks.cs` accurate when re-verifying against a new Terraria build.
- **Zero-allocation hot paths**: `Main.DoDraw`, `Main.Update`, `InterpolationEngine`, `FrameProfiler`, and any new per-frame hooks run at 144–240+ FPS on `net48` x86. Use pre-allocated arrays/buffers and compiled `DynamicMethod`/delegates rather than per-frame reflection, LINQ, boxing, or string allocations.
- **Runtime invariants**:
  - Never modify or write files inside the user's Terraria installation unless explicitly behind an opt-in, launcher-managed toggle. Runtime binaries live under `%LocalAppData%\TerrariaFpsUnlocker\runtime\<version>\`.
  - Do not add Harmony teardown or `AppDomain.Unload` on exit; XNA/Steamworks teardown can hang and leave `TerrariaFpsStub.exe` running. Keep the existing `TerminateProcess` + exit watchdog behavior in `Program.cs`.
  - Keep `Main.screenPosition` unmutated by interpolation; use guarded `PostDraw` restore so mid-draw teleports (pylons, Potion of Return, respawn) are never reverted.
  - Do not install heavy profiler hooks unless `EnableProfiler` is enabled at launch.
- **Measure before and after**: When working on performance optimizations, use the built-in `FrameProfiler` (`profiler.csv` and `Prof.*` lines in `stub.log`) to verify impact on average draw time, `p95`/`p99`/max frame times, GC counts, and per-pass breakdown.

## Long-Term Goals: "Sodium for Terraria" Optimization Roadmap

Vanilla Terraria (`net48` x86 + XNA 4.0 / Direct3D 9) is overwhelmingly single-thread CPU bound, especially at 144–240+ FPS, 1440p/4K, fast movement, or heavy boss fights. Minecraft's Sodium gets its gains by replacing naive per-block immediate drawing with chunked geometry caching, material batching, aggressive culling, cache-friendly memory layouts, and fewer CPU→GPU state changes.

Below are the prioritized long-term optimization goals, ranked from practical wins in `TerrariaFpsStub` to deeper renderer rewrites. Treat each item as a separate, profiled, opt-in or carefully validated milestone.

### Tier 1: Quick, High-Impact Wins (Low Risk)

1. **Extend Lighting Cadence to Retro / Trippy (`LegacyLighting`) + Smooth Frame Pacing**
   - Currently the 15 Hz lighting transpiler in `TerrariaHooks.cs` only gates Color mode (`UsingNewLighting == true`). `LegacyLighting` (Retro / Trippy) still scales work with FPS.
   - Even in Color mode, firing a lighting stage causes a single-frame spike that hurts 1% lows. Moving `LightingEngine.ProcessArea` / `LightMap.Blur` onto a double-buffered background worker thread (atomically swapping the completed `LightMap` reference on the main thread) eliminates lighting hitches.

2. **Skip Unused `RenderTarget2D` Passes & Screen Filters**
   - At 1440p/4K and 180+ FPS, Terraria performs multiple full-screen `GraphicsDevice.SetRenderTarget` switches and blits (`screenTarget`, `screenTargetSwap`, `waterTarget`, `blackTarget`, `backWaterTarget`, `FilterManager` passes) even when no screen shaders or distortion effects are active.
   - Bypassing idle `FilterManager` / intermediate swap-target copies when `FilterManager.HasActiveFilter()` is false cuts GPU fill-rate and D3D9 state-change overhead.

3. **Early Frustum Culling for Dust, Gore, Projectiles, and NPCs**
   - In `Main.DrawDust`, `Main.DrawGore`, `Main.DrawProjectiles`, and `Main.DrawNPCs`, Terraria often calls `Lighting.GetColor(...)`, computes transforms, or prepares draw parameters before rejecting off-screen or zero-alpha entities.
   - Tightening screen-bounds checks before lighting lookups—and optionally adding a soft off-screen / dense-dust LOD budget—helps heavily during Moon Lord, Empress of Light, Pillars, and Zenith spam.

4. **UI & Text Layout Caching (`ChatManager` / `DynamicSpriteFont`)**
   - Terraria re-parses color-coded strings (`[c/hex:...]`, item tags) and re-measures glyph positions every frame for HUD text, buffs, tooltips, and chat.
   - A small bounded LRU cache around parsed `TextSnippet[]` and string measurements eliminates per-frame CPU work and Gen0 GC churn.

5. **GC Micro-Stutter Reduction (`.NET Framework 4.8` x86)**
   - Switching `GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency` while actively in-world (and restoring `Interactive` / allowing cleanup on pause, menu, or world save) prevents Gen2 GC freezes mid-boss fight.
   - Eliminating any remaining per-frame boxing, reflection, or list allocations in hot hooks keeps Gen0 collections rare.

### Tier 2: True "Sodium" Core Optimizations (Medium-High Effort, Biggest FPS Gains)

6. **GPU-Side Lighting Shader (Decouple Lighting from Tile Redraws)**
   - Biggest bottleneck in Vanilla Terraria: `TileDrawing` and `WallDrawing` bake `Lighting.GetColor4Slice(x, y)` into CPU vertex colors. Any moving dynamic light (torch, projectile, weapon swing, shine potion) forces CPU re-submission of thousands of tiles to rebuild `tileTarget`/`wallTarget`.
   - Approach: render unlit (albedo-only) tiles and walls into cached targets/meshes; upload the tiny visible `LightMap` grid (~140×90 RGBA ≈ ~50 KB) into a single `Texture2D` once per lighting tick; composite tiles/walls with an XNA HLSL pixel shader sampling the `LightMap` texture (bilinear for Color, point for Retro).
   - Result: dynamic lights, projectiles, and Zenith swings cost near-zero CPU tile redraws.

7. **Dirty-Region / Chunked Tile & Wall Caching (Terraria's "Chunk Meshing")**
   - Scrolling past `offScreenRange` (fast mounts, wings, Minecart, Portal Gun) currently invalidates and redraws the entire viewport (~8,000+ tiles at 1440p) in one spike.
   - Approach: partition the visible world into fixed 16×16 or 32×32 tile chunks (cached vertex buffers or tiled sub-regions in a `RenderTarget2D` pool); track dirty chunks via lightweight hooks on `WorldGen.SquareTileFrame`, `WorldGen.PlaceTile`, `WorldGen.KillTile`, wiring/actuators, and animated tile ticks; when scrolling, only mesh/draw newly entering chunk columns/rows.
   - Result: flat frame times even at max Minecart/flight speed at 4K.

8. **Material / Texture-Sorted Tile Batching (Slashing D3D9 Draw Calls)**
   - `TileDrawing.DrawSolidTiles` iterates in spatial `(x, y)` order. Adjacent tiles with different `Tile.type` values flush `TileBatch`/`SpriteBatch` and issue D3D9 `DrawIndexedPrimitive` + `SetTexture` calls—hundreds to thousands per redraw.
   - Approach: bucket visible tile quads by `(texture, paintShader)` before submitting to `TileBatch`, or build a runtime mega-atlas (2048×2048 / 4096×4096 `Texture2D`) of common terrain/wall textures on world load and remap UVs so mixed biomes draw in 1–5 draw calls.
   - Bonus: pair with a flat struct cache of visible tiles (`ushort type`, `short frameX`, `short frameY`, `byte flags`) to avoid pointer-chasing across Terraria's heap-allocated `Tile[,]` class instances.

### Tier 3: Engine / Graphics Backend Level (Ambitious / External)

9. **SIMD / Unsafe Pointer Rewrite of `LightMap.Blur()` & `TileLightScanner`**
   - Rewriting `LightMap.BlurPass` with `unsafe` fixed pointers (removing 2D array bounds checks and `Vector3` struct copies, processing RGB channels contiguously) can cut lighting CPU time 2–4x even before multi-threading.
   - Requires enabling `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` in `TerrariaFpsStub.csproj` if/when implemented.

10. **Decoupled Liquid / Water Distortion Cadence**
    - `WaterShaderData.StepLiquids()` and `Main.RenderWater()` run expensive per-pixel wave/distortion passes. Capping liquid simulation/distortion target updates to 60 Hz while still compositing smoothly at 180+ FPS preserves visuals while cutting draw time.

11. **Optional DXVK (Direct3D 9 → Vulkan) Translation Layer**
    - Modern GPU drivers have high CPU overhead on legacy D3D9 draw calls. A launcher-managed, opt-in toggle for 32-bit DXVK `d3d9.dll` in the runtime/game directory can slash draw-call CPU overhead and smooth frame pacing (must stay optional with a Settings toggle since compatibility varies by GPU).
