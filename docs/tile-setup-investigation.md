# Remaining solid-tile setup investigation

This trial adds measurements, with no new renderer optimization. The saved
nine-slice off/on captures establish a local geometry improvement, but do not
time enough of the surrounding method to justify skipping setup, changing
scratch lifetimes, or caching special-tile results. No Terraria session was
launched for this work, and saved launcher settings were left unchanged.

## Findings from the reviewed Terraria 1.4.6.2 code

`TileDrawing.Draw` has one call site for `DrawSingleTile`. The latter has five
return sites and substantial work outside `GetTileDrawData` / `DrawBasicTile`:

1. It obtains scratch, reads the tile and frame fields, and reads base lighting.
   `TileDrawInfo` has 19 instance fields and a nine-element `Vector3` array.
   The constructor's zero defaults still matter: branches return before all
   fields are populated. Reuse must continue resetting all fields and colors.
2. It selects a pending tile layer and gets a texture. There are six static
   `SetLayer` call sites across the complete method, including later branches.
   `SetLayer` validates/encodes the key and calls `SetLayerStack`; this records
   `_nextLayerStack`. The sprite allocator subsequently consumes that state
   and handles texture/layer changes. A layer-setting call is not an immediate
   GPU flush. `FlushLayered` already sorts stored layer batches before submitting
   geometry. The roadmap's proposed material batching therefore needs actual
   submission measurements before assuming every adjacent texture change
   issues a D3D draw call.
3. Outline, danger, spelunker/biome sight, light overrides and particle paths
   inspect player/tile/global state. Some emit dust or consume randomness.
   Skipping these or reordering them around geometry is a behavior change.
4. `CacheSpecialDraws_Part1` and `Part2` register later drawing work. Returning
   early or caching their output needs an explicit invalidation/lifetime model.
5. Minecart track and Christmas tree helpers replace the basic geometry path
   for their tile types. Glow/overlay branches also queue sprites directly:
   there are 14 static `TileBatch.Draw` call sites in `DrawSingleTile` itself.
   These are CPU queue submissions, not a count of GPU draw calls or a fixed
   number of draws for every tile.

The existing 8,192-item scratch pool still has ordinary-allocation fallback for
overflow, and retains distinct scratch objects until the outer draw flushes.
Raising the cap trades retained memory for fewer allocations; recycling an item
earlier changes that lifetime contract. The previous GC reductions alone do not
establish a timing benefit from either further change.

## Added sparse measurements

Frame Profiler samples approximately one tile in 64 within Color solid-target
draws, using its own pseudorandom state. It does not consume Terraria's RNG.
The new measurements are emitted in summary CSV, slow-draw CSV and
`Prof.RTDetails` alongside the previous categories:

| CSV prefix | Scope |
| --- | --- |
| `sampleSingleTile` | Whole `DrawSingleTile` call from the `TileDrawing.Draw` loop, including scratch and all visited branches |
| `sampleScratch` | Original constructor, or the scratch rental/reset/fallback when reuse is installed |
| `sampleLayer` | `TileBatch.SetLayer` calls directly inside `DrawSingleTile` |
| `sampleSpecialCache` | `CacheSpecialDraws_Part1` / `Part2` calls |
| `sampleEffects` | Outline, danger check, particle-emission and light-override helpers |
| `sampleSpecialDraw` | Minecart tracks, Christmas trees and `DrawBlackHelper.DrawBlack` |
| `sampleExtraQueue` | Direct `TileBatch.Draw` calls in `DrawSingleTile`, excluding calls inside the basic/sliced geometry helpers |

`sampleSingleTile_n` should equal `solid_tiles_sampled` in a normal completed
capture. Whole-call selection now occurs at the loop call site before entering
the tile method. A generated `finally` closes the timer and clears selection on
all original returns and exceptions. Unselected calls use no timestamps.

Scratch sampling wraps either `newobj` or the optional scratch factory call.
The sampling transpiler runs after scratch substitution, so installing scratch
reuse later still works. Struct receivers (including `DrawBlackHelper`) remain
by reference, preserving mutations without boxing. Labels and exception
boundaries on replaced call sites remain intact. A missing or ambiguous core
call site rejects installation and reports the existing degraded sampler status.

The hooks use typed generated calls, preallocated profiler storage and the
existing opt-in profiler installation. There is no per-tile reflection or new
managed allocation in the warmed sampling path. Native scratch/queue allocation
and existing original-method allocations can still occur.

## Interpretation

The summary provides average milliseconds per sampled call and `_n` counts;
the slow CSV provides accumulated sample milliseconds for the saved draw.
Counts can exceed the number of sampled tiles when one tile calls a category
more than once. A zero count means that group was not reached in the samples,
not that a graphics feature was removed.

All durations are inclusive. `sampleSingleTile` contains the other sampled
categories; `sampleBasicGeometry` contains sliced geometry, which contains
neighbor lighting. Texture/base-color calls can occur inside draw-data helpers.
Do not sum all categories or subtract every child category to manufacture an
exclusive setup cost.

For a broad estimate across accepted windows:

```text
estimated_single_tile_ms_per_solid_rebuild =
    sum(sampleSingleTile_avg_ms * sampleSingleTile_n
        * solid_tiles_visited / solid_tiles_sampled)
    / sum(rtSolid_n)
```

Apply the sampling multiplier separately for each window, then combine. Compare
this estimate with the solid rebuild and existing basic/draw-data categories to
locate the next investigation. The difference also includes outer-loop work,
flushes, timer/check overhead and sampling error; it is not a clean exclusive
measurement. Inline math, tile flags and individual field reads are deliberately
not timed separately. The whole-call timer excludes the entry probe but includes
nested measurement overhead.

The additional wrappers add selection checks even for unsampled calls. This
trial is for ranking the remaining work. Compare any later optimization off/on
within the same build; do not infer an FPS change by comparing this diagnostic
build with the previous, less instrumented build. `sampleProbe` is a reference
for timer overhead, not an exact correction for every signature.

## Verification and next capture

- All 87 solution tests pass, including original struct returns/ref-out calls,
  by-reference mutable struct receivers, zero allocations after warmup, the
  real Harmony sampler plus scratch hooks, new summary/slow columns, reset,
  early returns and exceptions. Detail timings do not double-count `Other`.
- The checked-in `tests/TileSetupSmoke` tool runs an x86 .NET Framework fixture:
  4,096 tiles produce 61 samples. It installs scratch reuse after the sampler,
  verifies reused identity and checks both whole-call and scratch sample counts.
- The same tool reads the installed Terraria assembly and compiles all 44
  typed wrappers across the five reviewed methods (38 in `DrawSingleTile`).
  It verifies that non-call instructions, labels and exception boundaries are
  retained. Actual game methods are not invoked. This validates runtime
  signatures and generated code; it is not a rendered-image comparison.

Reproduce the native check without launching Terraria:

```powershell
dotnet build tests/TileSetupSmoke/TileSetupSmoke.csproj -c Release
& ./tests/TileSetupSmoke/bin/Release/net48/TileSetupSmoke.exe 'F:/SteamLibrary/steamapps/common/Terraria/Terraria.exe'
```

The local output is saved in `out/analysis/tile-setup-native-check.txt`.

The separate launcher is `out/tile-setup-trial/unlockfps_terraria.exe`. When
ready, close the current game/launcher and use that build with Color and Frame
Profiler enabled. Keep scratch reuse and batching in the state you want to
investigate, and record the busy movement route for 30–60 seconds after the
scene settles. This is a measurement capture, so one run is sufficient. Check
the new installation message in the stub log and the new CSV columns.

Quit normally and have the capture saved before launching another game session;
the current profiler writers replace their previous session's files. Existing
saved nine-slice captures under `out/analysis/captures/` remain available.
