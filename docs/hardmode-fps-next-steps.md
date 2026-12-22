# Hardmode FPS Investigation — Next-Steps Report

> [!IMPORTANT]
> **Bottom line:** Hardmode FPS drops are a **CPU/draw-and-update performance problem**, not an interpolation problem. The next highest-leverage move is **not** making the profiler noisier—it is adding a small set of grouped coverage buckets to expose the **`other_ms`** blind spot (**69%** of the draw slowdown), while first fixing a **stale deployed runtime** and a confirmed **`tps` uint-wrap telemetry bug**.

---

## Current implementation status (2026-12-21)

The first grouped capture is now preserved and analyzed in
[Hardmode grouped-profiler results](hardmode-grouped-results.md). Step 3 is
complete. Step 4 identifies tile-target rebuilds as this run's main spike
source; a larger scratch-pool experiment was rejected as slower. Nine-slice
batching stayed inactive because its exact-IL compatibility check rejected the
current binary. [Revalidation and a separate trial build](hardmode-nine-slice-revalidation.md)
are now ready; a matched off/on gameplay and visual comparison is the next step.

Steps 1 and 2 are implemented in the working tree and packaged separately as
`1.1.2-hardmode.1`. TPS baseline recovery, runtime identity, five grouped draw
buckets, 114 passing tests and a 28/28 native signature check are documented in
[the trial guide](hardmode-profiler-trial.md). No game was launched or saved
settings changed. Deployment is verified when the user launches the trial and
its identity appears in the new logs.

The original capture procedure below remains useful for matched follow-up
trials. Changes were applied directly while preserving existing experiments.
Update sub-pass profiling is deferred until the new draw coverage is analyzed.
The findings below describe the earlier session: public v1.1.1 intentionally
excludes the unfinished development profiler and tile experiments.

## 1. Verified Findings Summary

### What the existing session data shows
From the analyzed Hardmode session (`profiler.csv` + `stub.log`, 1,240 focused gameplay rows, Color lighting, uncapped):

| Metric | High FPS (≥120, avg 133.8) | Low FPS (<80, avg 73.3) | Delta | Interpretation |
| --- | ---: | ---: | ---: | --- |
| `drw_avg_ms` | 5.37 ms/f | 8.62 ms/f | **+3.26 ms/f** | Real draw slowdown |
| `other_ms` (unprofiled) | 1.42 ms/f | 3.69 ms/f | **+2.26 ms/f (69%)** | **Primary blind spot** (+43% per second) |
| `projs_ms` | 0.13 ms/f | 0.44 ms/f | +0.31 ms/f | Real combat scaling (**1.9×** ms/s) |
| `dust_ms` | 0.15 ms/f | 0.35 ms/f | +0.20 ms/f | Real combat scaling (+25% ms/s) |
| `water_ms` | 0.38 ms/f | 0.73 ms/f | +0.35 ms/f | Denominator bias (flat ~51–53 ms/s, fixed 30 Hz) |
| `light_ms` | 0.20 ms/f | 0.32 ms/f | +0.12 ms/f | Denominator bias (flat ~24–27 ms/s, fixed 15 Hz) |
| `interp_ms` | 0.25 ms/f | 0.30 ms/f | +0.06 ms/f | **Not the cause** (33.0 → 22.2 ms/s; max 0.38 ms/f) |
| `upd_avg_ms` (60 Hz) | 2.21 ms/tick | 3.55 ms/tick | **+1.34 ms/tick (+60%)** | Significant Hardmode logic-tick load (peak 4.57 ms/tick; `btw` ~2.2 → ~5.3 ms) |

`other_ms` peaks at **5.17–6.32 ms/f** in 3 s windows and **8.60 ms** on single slow frames. Because `FrameProfiler` uses non-overlapping `_coveredTicks`, that represents genuine unprofiled `Main.DoDraw` work rather than double-counting.

The sharp combat-clear transition (`11:00:11 → 11:00:14`) confirmed the same factors dropping together while `interp_ms` barely moved:

| Metric | 11:00:11 (busy) | Transition | 11:00:14 (clear) |
| --- | ---: | ---: | ---: |
| FPS | 68.5 | 111.9 | 155.5 |
| `other_ms` | 4.02 ms/f | 1.59 ms/f | 1.50 ms/f |
| `upd_avg_ms` | 3.79 ms/tick | 2.54 ms/tick | 2.01 ms/tick |
| `projs_ms` | 0.475 ms/f | 0.216 ms/f | 0.145 ms/f |
| `dust_ms` | 0.360 ms/f | 0.199 ms/f | 0.072 ms/f |
| `interp_ms` | 0.284 ms/f | 0.248 ms/f | 0.216 ms/f |

Separately, isolated spikes (e.g., `10:16:09` at 61.8 FPS with `other_ms=1.30 ms/f`) were dominated by `rt_tiles_ms=6.22 ms/call` (15–19 ms single frames), `rt_water_ms=3.38 ms/call`, and `ui_ms=2.88 ms/f`. The latest session's [profiler-slow.csv](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/profiler-slow.csv) shows the same pattern on single ~19.8 ms draws (`frame=3667` / `3755`: `draw_ms=19.740` / `19.877`, `RT_ms=15.476` / `15.699`, `rtTiles_ms=13.266` / `13.535`, `rtWalls_ms=2.175` / `2.129`, `other_ms=1.453` / `0.945`).

### Additional issues verified in this workspace & live runtime
1. **Stale deployed runtime vs. working copy (key surprise):**
   - [fps_config.json](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/fps_config.json) has `"EnableTileScratch": true` and `"EnableNineSliceBatch": false`, yet [stub.log](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/stub.log) emits no `TileScratch` startup or statistics lines (and reports `FrameProfiler hooks installed (30/30 methods bound)`).
   - Deployed [TerrariaFpsStub.exe](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/runtime/1.1.0/TerrariaFpsStub.exe) is **82,432 bytes** (2026-12-21 07:06:21 AM) and writes the older **46-column** [profiler.csv](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/profiler.csv) ending at `tile_unknown`.
   - Working-copy `TerrariaFpsStub\bin\Release\net48\TerrariaFpsStub.exe` is **116,736 bytes** (2026-12-21 11:38:13 AM) and includes uncommitted changes (`TileDrawScratchHooks.cs`, `TileDrawScratchPool.cs`, `NineSliceBatchHooks.cs`, `NineSliceEmitter.cs`, `NineSliceGeometry.cs`, `SolidTileSampler.cs`, `docs/`, plus extended `FrameProfiler.cs` columns: `rtSolid`, `sample*`, `tile_scratch`, `solid_tiles_visited`, `solid_tiles_sampled`, `solid_sample_9slice_calls`, `solid_sample_4slice_calls`, `nine_slice_batch`).
   - Current [profiler.csv](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/profiler.csv) sample header (46 cols) and live rows:
     ```text
     timestamp,fps,tps,menu,lighting,frames,...,tile_scheduled,tile_forced,tile_offscreen,tile_unknown
     2026-12-21 11:37:45.246,159.1,59.7,0,Color,377,5.547,17.146,21.687,51.723,187,2.084,12.098,88,2,0,325.12,13.29,0.215,2.113,0.100,0.001,0.526,0.019,0.561,0.043,0.039,0.137,0.055,0.007,1.013,0.000,0.226,1.028,377,4.880,2.774,2.081,0.058,1,gameplay,377,92,2,2,0
     2026-12-21 11:37:48.286,146.6,59.4,0,Color,461,3.940,10.581,13.018,13.838,182,2.000,3.620,45,0,0,325.05,-0.07,0.138,1.014,0.094,0.000,0.238,0.092,0.553,0.012,0.030,0.133,0.054,0.003,0.701,0.000,0.221,0.899,461,2.890,1.848,1.232,0.029,1,gameplay,461,92,0,0,0
     ```
2. **Confirmed `tps` uint-wrap bug in [TerrariaHooks.cs](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/TerrariaFpsStub/TerrariaHooks.cs#L938-L944):**
   - Observed live in [stub.log](file:///C:/Users/gab/AppData/Local/TerrariaFpsUnlocker/stub.log) right before entering the world (matching the earlier `4229781436.3` glitch):
     ```text
     [11:37:19.968] [INFO] Diag: fps=162.5, tps=247705.9, menu=True, splash=False, frameSkip=0, lighting=Color, drw=0.47ms, btw=5.29ms, pace=0.00ms, isActive=True, target=0
     [11:37:19.980] [INFO] Menu state changed: gameMenu=False (targetFps=0, lightingMode=Color).
     ```
   - Root cause: `uint updDelta = _haveTelemetryUpdateCount ? curUpdateCount - _lastTelemetryUpdateCount : 0u;` performs unchecked unsigned subtraction when `Main.GameUpdateCount` resets, wraps, or falls back to `0u` inside `ReadGameUpdateCount()` (lines 833–846) across menu/world transitions.
3. **Verified Terraria 1.4.6.2 `Main.DoDraw` / `DoDraw_WallsTilesNPCs` / `FilterManager` method corrections (read-only static inspection):**

   | Earlier guess / assumption | Actual Terraria 1.4.6.2 signature & location |
   | --- | --- |
   | `DrawSuperSpecialOverPlayers` | Not present in `Main.DoDraw`; actual method is **`Terraria.Main.DrawSuperSpecialProjectiles(2)`** |
   | `DrawBlack` (directly in `Main.DoDraw`) | Not present; black fill is **`Terraria.Main.DrawBackgroundBlackFill(0)`** (`RenderBlacks` already runs inside `RenderToTargets`) |
   | `DrawTileEntities` / `DrawMiscMapIcons` (directly in `Main.DoDraw`) | Not direct calls inside `Main.DoDraw` or `Main.DoDraw_WallsTilesNPCs` |
   | `DrawCachedProjs` | Verified: **`Main.DrawCachedProjs(2)`** (`DoDraw`) and **`Main.CacheProjDraws(0)`** (`DoDraw_WallsTilesNPCs`) |
   | *(missed in earlier discussion)* | **`Terraria.Graphics.Renderers.ParticleRenderer.Draw(1)`**, **`Terraria.Main.DrawCachedNPCs(2)`**, **`Main.CacheNPCDraws(0)`**, **`Main.SortDrawCacheWorms(0)`**, **`Main.DoDraw_Waterfalls(0)`**, **`Main.DrawWoF(0)`**, **`OverlayManager.Draw(2)`**, **`MoonlordDeathDrama.DrawExplosions(1)` / `DrawPieces(1)` / `DrawWhite(1)`**, **`ScreenDarkness.DrawBack(1)` / `DrawFront(1)`**, **`ScreenObstruction.Draw(1)`** |
   | `FilterManager.EndCapture` (`filters_ms=0.000`) | Both `EndCapture(3)` and `EndCapture(6)` exist. `EndCapture(3)` calls `EndCapture(6)` (which runs `Filter.Apply(3)` and `Utils.Swap(2)`). `BeginCapture(1)` checks `HasActiveFilter()`. [FrameProfilerHooks.cs](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/TerrariaFpsStub/FrameProfilerHooks.cs#L111-L114) binds `EndCapture(6)` first and only falls back to `EndCapture(3)` if absent—so `filters_ms=0.000` reflects either no active filter during capture, or unprofiled target-swap / blit / GPU-sync work directly inside `Main.DoDraw` (`GraphicsDevice.SetRenderTarget(1)`, `SpriteBatch.Draw`). |
   | *(other unhooked `DoDraw` calls worth noting)* | `TilePaintSystemV2.PrepareAllRequests(0)`, `INeedRenderTargetContent.PrepareRenderTarget(2)`, `CaptureManager.Draw(1)`, `Main.DrawStarsInBackground(2)`, `Main.DrawSunAndMoon(4)`, `IHorizonRenderer.DrawHorizon(0)`, `PopupText.DrawItemTextPopups(1)`, `Main.DrawPlayerChat(0)`, `Main.DrawPlayerChatBubbles(0)`, `Main.DrawNPCAggro(0)`, `Main.DrawPaladinsShield(0)`, `Main.DrawPlayers_BehindNPCs(0)` (called inside `DoDraw_WallsTilesNPCs`, already hooked) |

---

## 2. Prioritized Next Steps

```mermaid
flowchart LR
    A["1. Fix TPS wrap & align build/deploy"] --> B["2. Add grouped profiler buckets for other_ms"]
    B --> C["3. Controlled Hardmode capture (A/B clean)"]
    C --> D{"Which bucket dominates other_ms?"}
    D -->|CachedEntities / Particles| E["Culling & LOD / draw-prep optimization"]
    D -->|Capture / Swap / Sync| F["Skip idle RT switches / swap blits"]
    D -->|WorldFx / Map| G["Throttle or optimize offending pass"]
    D -->|DoUpdateInWorld high| H["Profile DoUpdateInWorld sub-passes"]
```

### Step 1 — Fix the TPS wrap bug & resolve build/deploy drift (Quick, Low Risk)
- **Guard `updDelta` in [TerrariaHooks.cs](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/TerrariaFpsStub/TerrariaHooks.cs#L938-L944):**
  - Change the subtraction to reset `_lastTelemetryUpdateCount = curUpdateCount` (yielding `0u`) when `curUpdateCount < _lastTelemetryUpdateCount`, or when transitioning into/out of menus.
  - Also avoid poisoning `_lastTelemetryUpdateCount` with `0u` if `ReadGameUpdateCount()` hits its `catch` fallback.
- **Align the deployed launcher with the working tree:**
  - Because the working copy has uncommitted `TileScratch`, `NineSliceBatch`, and `SolidTileSampler` changes, decide whether to (a) commit/branch those changes first, or (b) run `.\Build.cmd` (closing the running launcher first) so `runtime\1.1.0\` matches what you are profiling.
  - Confirm `stub.log` prints the extended `FrameProfiler` output and `TileScratch` status line on launch.

### Step 2 — Expand `FrameProfiler` coverage for `other_ms` (Small, Grouped Buckets)
Keep log readability intact by adding **grouped top-level buckets** rather than one line per method. Because [FrameProfiler.cs](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/TerrariaFpsStub/FrameProfiler.cs#L24-L74) uses `_coveredTicks` union subtraction over `FirstTopLevelDrawPass..LastTopLevelDrawPass`, overlapping hooks won't double-count.

Recommended buckets and **verified Terraria 1.4.6.2** target methods:

| New `ProfilePass` Bucket | Verified Method(s) & Param Count in 1.4.6.2 | Where Called | Why It Matters in Hardmode |
| --- | --- | --- | --- |
| `CachedEntities` | `Main.DrawCachedProjs(2)`, `Main.DrawCachedNPCs(2)`, `Main.CacheProjDraws(0)`, `Main.CacheNPCDraws(0)`, `Main.DrawSuperSpecialProjectiles(2)`, `Main.SortDrawCacheWorms(0)` | `DoDraw` & `DoDraw_WallsTilesNPCs` | Special boss/weapon projectiles, worms, NPCs drawn behind/over tiles |
| `Particles` | `ParticleRenderer.Draw(1)`, `OverlayManager.Draw(2)` | `DoDraw` | Whip/Zenith/Empress/fairy/orchestra particles and screen overlays |
| `WorldFx` | `Main.DrawRain(0)`, `Main.DrawWires(0)`, `Main.DrawInfernoRings(0)`, `Main.DrawBackgroundBlackFill(0)`, `Main.DoDraw_Waterfalls(0)`, `Main.DrawWoF(0)`, `MoonlordDeathDrama.DrawExplosions(1)`, `DrawPieces(1)`, `DrawWhite(1)`, `ScreenDarkness.DrawBack(1)`, `DrawFront(1)`, `ScreenObstruction.Draw(1)` | `DoDraw` & `DoDraw_WallsTilesNPCs` | Weather, wiring, waterfalls, boss/event screen effects |
| `Capture` | `FilterManager.BeginCapture(1)` (plus consider timing `TilePaintSystemV2.PrepareAllRequests(0)`, `INeedRenderTargetContent.PrepareRenderTarget(2)`, `CaptureManager.Draw(1)`, or `Main.DoDraw` end-of-frame blit block) | `DoDraw` | Catches screen-target setup, paint prep, and D3D9 swap/sync stalls |
| `Map` | `Main.DrawMap(1)`, `MapRenderer.DrawToMap(1)`, `MapRenderer.DrawToMap_Section(2)`, `MapUpdateQueue.Update(0)` | `DoDraw` | Minimap updates and section uploads while exploring fast |

> [!TIP]
> **Implementation checklist for Step 2:**
> - Insert the new enum values inside the top-level range in [FrameProfiler.cs](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/TerrariaFpsStub/FrameProfiler.cs#L29-L74) (currently `Lighting = 1` through `Interp = 15`, `Count = 42`, with `SolidTileSampler` occupying `28–41`) and update `FirstTopLevelDrawPass` / `LastTopLevelDrawPass` / `FirstRtSubPass` / `FirstDetailPass` / `PassNames` / `BaseCsvHeader` together.
> - Bind them in [FrameProfilerHooks.cs](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/TerrariaFpsStub/FrameProfilerHooks.cs) using the existing zero-alloc Prefix/Finalizer pattern (still only installed when `EnableProfiler` is on).
> - Note that **`Main.DrawPlayers_BehindNPCs(0)`** is called inside `DoDraw_WallsTilesNPCs(0)` and is already hooked; keep `_drawPassDepth` tracking intact so nested buckets don't break `other_ms`.
> - Update unit tests in `tests/TerrariaFpsUnlocker.Tests/FrameProfilerTests.cs` and run `dotnet test terraria-fps-unlocker.sln -c Release --no-build`.
> - Consider keeping **`BeginCapture(1)`** separate from **`EndCapture`** if you want to distinguish capture-setup stalls from filter-application/final-blit cost.

### Step 3 — Run a Controlled Hardmode Re-Capture
1. Back up the current `%LocalAppData%\TerrariaFpsUnlocker\profiler.csv` and `profiler-slow.csv` (the writer overwrites them on the first accepted row of a new session).
2. Keep resolution, zoom, lighting mode (`Color`), and FPS target (`Uncapped`) identical.
3. Keep `EnableTileScratch` and `EnableNineSliceBatch` fixed during the `other_ms` hunt (or run clean 30 s off/on pairs so `tile_scratch` and `nine_slice_batch` don't confound the baseline).
4. Record three segments while focused:
   - ~30 s idle/base (low entity count)
   - ~30 s high-speed movement (triggers `rt_tiles_ms` / offscreen rebuilds)
   - ~30–60 s active Hardmode combat/event (triggers the 68 → 155 FPS transition you already saw at `11:00:11 → 11:00:14`)

### Step 4 — Target the Actual Bottleneck (Decision Matrix)
Use the resulting `profiler.csv` + `profiler-slow.csv` deltas to pick the right optimization (referencing the roadmap in [AGENTS.md](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/AGENTS.md)):

| If the Hardmode delta lands in… | Next engineering action |
| --- | --- |
| **`CachedEntities` / `projs_ms` / `dust_ms` / `Particles`** | Early frustum culling before `Lighting.GetColor(...)` lookups + optional off-screen/dense-particle LOD budget (Tier 1 #3 in `AGENTS.md`). |
| **`Capture` (or residual `other_ms` outside hooks)** | Inspect `GraphicsDevice.SetRenderTarget` / `SpriteBatch.Draw` swap blits when `FilterManager.HasActiveFilter()` is false; bypass unnecessary intermediate screen-target copies (Tier 1 #2). Note: also check D3D9 GPU-sync stalls / driver overhead (Tier 3 #11 DXVK trial if GPU-bound). |
| **`WorldFx`** | Narrow down the single hot sub-pass (`DrawRain`, `DrawWires`, `DoDraw_Waterfalls`, `DrawInfernoRings`), then cull or reduce redundant state/lighting calls inside it. |
| **`Map`** | Throttle `MapRenderer.DrawToMap_Section` uploads per frame so exploration doesn't hitch draws. |
| **`rt_tiles_ms` / `rt_water_ms` (15–19 ms spikes)** | Continue the existing `SolidTileSampler` / `TileScratch` / `NineSliceBatch` A/B trials documented in [profiling.md](file:///C:/Users/gab/Documents/Projects/terraria-fps-unlocker/docs/profiling.md), and evaluate dirty-region caching (Tier 2 #7). |
| **`upd_avg_ms` (already +60% in Hardmode)** | Add a lightweight `DoUpdateInWorld` sub-pass profiler mode (NPC AI, Projectile updates, Dust, Liquids, Wiring, Tile random ticks) since 3.55–4.57 ms/tick eats ~25% of a 16.67 ms tick budget and competes on the same thread as `DoDraw`. |

### Step 5 — Validate Without Regressions
- Re-run the exact same route after any optimization and compare `drw_avg_ms`, `drw_p95_ms`, `drw_p99_ms`, `other_ms`, `upd_avg_ms`, and GC counts (`gc0`/`gc1`/`gc2`).
- Verify zero hook degradation warnings in `stub.log` and confirm `dotnet test` passes on the solution.

---

## 3. Open Decisions Before Implementing
1. **Working-tree isolation vs. direct edit:** Should Steps 1 & 2 (TPS wrap fix + grouped `other_ms` profiler buckets) be applied directly on the current working tree, or should the uncommitted `TileScratch` / `NineSliceBatch` / `SolidTileSampler` changes be committed/branched first?
2. **Logic-tick profiling scope:** Should a lightweight `DoUpdateInWorld` sub-pass breakdown be added in the same pass (since `upd_avg_ms` already rose `+60%` from `2.21 → 3.55 ms/tick`), or wait until `other_ms` is opened up?
