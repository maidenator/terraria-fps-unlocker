# Tile redraw investigation

For the current Hardmode draw-coverage trial and its capture sequence, see
[Hardmode grouped-profiler trial](hardmode-profiler-trial.md).

## Capture a repeatable baseline

Enable **Frame Profiler** under Settings → Performance and use the rebuilt
launcher. Restart Terraria to load a rebuilt runtime; an already running game
keeps the old stub. Keep resolution, zoom, lighting, FPS cap, world and route the
same between captures.

Capture roughly 30 seconds each of standing still, moving along the same route,
and a repeatable busy scene. Keep Terraria focused. Copy the output files before
starting another game session; each writer replaces its previous file on its
first accepted report.

Files under `%LocalAppData%\TerrariaFpsUnlocker\`:

| File | Contents |
| --- | --- |
| `profiler.csv` | Approximately three-second summaries of focused gameplay only |
| `profiler-slow.csv` | Up to eight worst draws of at least 8 ms per accepted window, with that draw's individual pass totals |
| `stub.log` | `Prof.*` summaries, `Prof.Slow` details and `Prof.Skip` explanations |

The entire reporting window is discarded if an observed focus, menu, splash or
lighting-mode transition occurs. Menu, splash and background windows are also
discarded. A two-second settling period after a transition excludes initial
world loading and focus restoration. Draw exceptions and unavailable capture
context also reject the window. Focus is observed during Update as well as Draw,
so minimizing the game does not require ongoing draws to invalidate a window.
This is a settling heuristic, not a detector for every possible loading task;
also omit the beginning of a route until the world has visibly settled.

`Prof.Skip` explains the exclusion; excluded rows and their slow frames are not
written to either CSV. Reports resume at the next fully clean window. `Diag`
lines still describe general telemetry, including the background state.

## Read the timings

Draw time starts after limiter waiting and ends after interpolation cleanup.
It excludes game updates, presentation outside DoDraw, and time between draws.
These are CPU elapsed measurements, not GPU timestamp queries. They can include
driver waits within a measured method.

Average and maximum draw time cover the entire accepted window. Percentiles
cover its most recent 512 draws; `percentile_samples` makes that limit explicit.
FPS/TPS metadata are the latest telemetry sample, not an average over the whole
three-second report.

Passes are **inclusive**: Water or Background can run inside RT. Do not add all
columns together. `Other` subtracts the union of tracked top-level intervals
from draw time, so overlapping passes no longer hide untracked work. The RT
subpasses are already contained in RT.

Summary draw passes are milliseconds per drawn frame; summary RT subpasses are
milliseconds per call. Every pass in `profiler-slow.csv` is instead the total
milliseconds spent in that category during that one draw. Slow snapshots survive
the 512-frame percentile ring wrapping; only the eight worst snapshots are kept.
They are not guaranteed to be in time or duration order.

`report_timestamp` is the report's wall time. `frame` is a monotonically increasing
draw identifier for this runtime, and `frame_start_ticks` is a Stopwatch timestamp
in units of `stopwatch_hz`, not a wall-clock timestamp.

Tile redraw flags describe state observed at entry to `RenderToTargets`:

| Flag | Value | Meaning |
| --- | --- | --- |
| Unknown | 1 | Context unavailable or a redraw outside the recognized state |
| Scheduled | 2 | `renderCount == 3`, with no forced refresh |
| Forced | 4 | `renderNow` set |
| Offscreen | 8 | That tile target was partially offscreen before updating |

Flags can overlap. Summary counts count actual `RenderTiles` and `RenderTiles2`
calls, so one draw can contribute two calls. Slow-frame flags combine those
calls' observed states. These flags identify scheduling/coverage conditions;
they do not prove that an animation, lighting change or particular world edit
caused the redraw.

## Installed Terraria 1.4.6.2: static trace

The installed assembly was read without launching Terraria or modifying game
files. The relevant control flow is:

- `Main.DoDraw` calls `RenderToTargets` when drawing through cached world layers.
- `RenderToTargets` uses a rotating `renderCount` schedule: 1 updates water,
  2 updates background water/background, and 3 updates walls plus both tile layers.
- It then checks each layer's `IsPartiallyOffscreen` and updates layers whose
  cached coverage is insufficient.
- `WorldSceneLayerTarget.UpdateContent` sets up the target and changes its cached
  position **before** invoking `RenderTiles` / `RenderTiles2`. Sampling offscreen
  state inside those methods would therefore miss the original trigger. The new
  hooks sample before any target is updated.
- `RenderTiles` and `RenderTiles2` call `DrawTiles` for solid and nonsolid tiles.
- `RenderWallsAndBlacks` includes `RenderBlacks` and `RenderWalls`; the profiler's
  existing same-category depth guard avoids counting that nested wall pass twice.

This trace does not establish a redundant rebuild that can safely be skipped.
Compare stationary and moving captures to see whether slow draws align with the
scheduled tile stage or additional offscreen refreshes. Then narrow the next
change to the responsible path and repeat the exact route, checking average,
p95/p99/max, GC counts and visual correctness. Retain necessary lighting,
animation, world-edit and camera-coverage invalidations.

Additional allocation candidates observed in this path are callback delegates
constructed in `RenderToTargets` and a new `DepthStencilState` in
`RenderWallsAndBlacks`. Their actual contribution still needs measurement; the
existing GC counts alone do not identify their source.

## Color tile stages and scratch reuse trial

The profiler now splits the existing `rtTiles` total into `rtSolid` and
`rtNonSolid`. `Prof.RTDetails` and appended summary CSV columns report each new
category's average milliseconds per call and call count:

| Category | Scope |
| --- | --- |
| `rtSolid` / `rtNonSolid` | Complete solid/nonsolid target rendering, including batch flush |
| `tileCore` | `TileDrawing.Draw` during a tile target rebuild |
| `tileFlush` | `TileDrawingBase.End`, `RestartLayeredBatch` and `RestartSpriteBatch` during a tile target rebuild |
| `wallCore` / `wallFlush` | Corresponding wall target drawing and flush boundaries |
| `rtBlacks` | `Main.RenderBlacks` within render-target rendering |
| `tilePrepare` | `PrepareForAreaDrawing`, including calls outside render targets |

All these timings are inclusive. In particular, a batch restart inside
`tileCore` also contributes to `tileFlush`; do not add them as disjoint stages.
Preparation outside a tracked top-level pass remains part of `Other`. Slow-frame
CSV columns contain per-draw totals for these same categories. Hooks measure
whole loops and flush boundaries, not every tile or lighting lookup.

Static inspection of 1.4.6.2 found `DrawSingleTile` constructing a `TileDrawInfo`
object and a nine-element `Vector3` array for each tile. Its consuming helpers
use the data synchronously for lighting, geometry and special-draw bookkeeping.
In experimental builds, **Settings → Experimental → Reuse tile drawing scratch (Color lighting)** targets
these two allocations. It defaults to off and can be changed live.

When enabled, the runtime:

- Reuses a bounded pool of up to 8,192 objects and their color arrays per thread.
- Keeps every object distinct within the entire active draw, including nested
  draws. Reuse starts only after the outer `Main.DrawTiles` has flushed batches.
- Resets every scalar/reference field and clears the nine color entries before
  reuse, preserving constructor defaults.
- Applies reuse only to Color render-target draws on the tested Terraria
  version. Other calls and pool overflow use ordinary construction.
- Releases cached objects when leaving Color, entering menus or disabling the
  option. Reset failures disable reuse and fall back to ordinary construction.
- Checks constructor and allocation-site layouts before applying the patch.

The tradeoff is bounded retained scratch memory in exchange for fewer temporary
objects. This does not cache lighting values, change redraw frequency, skip
world edits or alter rendering order. In-game performance and visual correctness
still require comparison.

For comparison, use the same new build with Frame Profiler enabled: record about
30 seconds with scratch reuse **off**, then repeat the route with it **on**.
Return focus to Terraria after changing settings and allow the settling period
to finish. `tile_scratch=0/1` in the summary CSV records the effective state;
toggle windows are excluded. Join slow-frame rows to summaries using
`report_timestamp` / `timestamp`. `TileScratch` log lines show cumulative created,
reused and overflow/failure fallback counts for the game thread.

Validation completed before gameplay comparison:

- 70 automated tests, including the real Harmony transpiler against a small
  game-shaped fixture, exception recovery, nested draws, default-off config and
  IPC/launch propagation.
- A synthetic 3,200-request allocation comparison: 358,400 bytes from ordinary
  scratch construction versus zero bytes from the warmed pool. Its fixture uses
  a smaller color element type than Terraria, so these bytes are not a game
  allocation estimate or FPS result.
- An x86 .NET Framework smoke check with the installed Terraria 1.4.6.2 types:
  real `TileDrawInfo` / `Vector3[9]` reset correctly; 100 draws of 4,096 requests
  stabilized at 4,096 created objects with no fallback. This check does not
  launch Terraria or verify rendered output.

The previous Color capture was preserved locally under
`out/analysis/captures/color-before-20261221-013723/` for comparison. It contains
33 accepted Color windows: average draw 4.547 ms and median window p99 17.395 ms.
Live PvP activity makes cross-session comparisons approximate.

For the next level of Color profiling, see the [solid tile lighting and geometry
investigation](solid-tile-investigation.md). It documents the duplicate base-color
read, the nine/four/one-quad paths, and how to interpret the sparse timing samples.

The next opt-in optimization is [nine-slice tile batching](nine-slice-batching.md).
Its `nine_slice_batch` CSV field records the effective state; mixed-toggle
windows are excluded. Compare off/on using the same trial build and keep scratch
reuse unchanged so the geometry/queueing change can be measured separately.

The [remaining tile setup investigation](tile-setup-investigation.md) adds
sampled whole-tile, scratch, layer, special-cache/effects/drawing, and direct
extra queue timings. Its separate trial build is intended to rank the work
outside the already measured basic/sliced geometry helpers.
