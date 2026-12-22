# Nine-slice tile batching trial

The optional **Batch nine-slice tiles (Color lighting)** setting prepares
and queues the nine high-quality tile slices together. It defaults to off and
can be changed live in experimental builds under Settings > Experimental. It applies only to solid
Color tile-target draws on the reviewed Terraria 1.4.6.2 implementation.

## Rendering behavior

The bulk path retains all nine rectangles, their original order, source frame
offsets, sprite effects, and independent colors. The original neighbor-light
lookup and fullbright/glow-paint selection still run. Each slice uses the same
light arithmetic and Terraria's original `GetFinalLight` helper. Color packing
retains the original multiplication, integer truncation, and upper clamp.

Preparation hoists shared tile/frame/texture fields and emits the fixed
rectangle dimensions directly into sprite records. It avoids repeated rectangle
construction and intermediate color/vector conversions. There are still nine
quads and nine independent lighting results; this does not reduce GPU geometry
or substitute an ordinary quad.

Queueing calls Terraria's allocator for the first slice. When the remaining
eight entries fit in the current internal queue slice, it reserves them together
and updates the same counters. At a boundary or queue resize, it uses the original
allocator for each remaining slice. Layer, texture, and draw order are preserved.

Reflection and IL generation happen during installation. A nine-color scratch
array is initialized once per drawing thread; the warmed bulk helper allocates
no managed objects. Existing native queue growth can still allocate.

Method-body and field-layout checks reject an unreviewed implementation and
report a degraded hook status. The ordinary nine-slice loop remains available
when the option is disabled, outside the eligible draw scope, or for incomplete
inputs. Installation failures leave the bulk branch disabled.

## Validation

- All 85 automated tests pass. Bulk-path cases compare raw sprite records,
  layer/slice state, texture order, queue growth and boundaries against an
  independent reference loop. A randomized 1,000-tile sequence covers changing
  textures, layers, frames, tint and effects. The warmed helper allocates zero
  bytes in its fixture.
- A local x86 .NET Framework 4.8 check loads the installed game read-only and
  compares a cloned original loop with the production IL rewrite. All 144 cases
  produce byte-identical sprite/layer/slice records and matching queue/texture
  state using actual XNA types and Terraria's actual allocator. Cases include
  fullbright paint, all four sprite-flip combinations, and queue boundaries.
- A CPU-only benchmark in that check measured seven runs of 100,000 blocks:
  median original 65.78 ms, bulk 47.35 ms (ratio 0.720, about 28% less time).
  This measures an isolated preparation/queueing loop, not gameplay frame time
  or FPS. Lighting inputs are controlled, the tile uses the inactive-tint helper
  branch, and no graphics device or world is running. Native active-tile shine
  behavior is retained by calling the original helper but was not exercised by
  this check. Rendered output still needs an in-game comparison.

The local native check and report are under `out/analysis/NineSliceSmoke.cs`
and `out/analysis/nine-slice-native-check.txt` (ignored development artifacts).

## Gameplay comparison

Use `out/nine-slice-trial/unlockfps_terraria.exe` after closing the previous
launcher and game. Keep Color lighting and Frame Profiler enabled. Keep scratch
reuse, resolution, zoom, quality, and FPS cap unchanged between captures.

1. Leave **Batch nine-slice tiles** off and record 30–60 seconds of the same busy
   movement route.
2. Turn it on, return focus to Terraria, let the settling period finish, then
   repeat the route for 30–60 seconds. Check lighting around moving lights,
   fullbright/painted tiles, and flipped tile textures while moving.
3. Quit normally to export the final profiler window.

`nine_slice_batch=0/1` in the summary CSV records the effective setting.
Windows spanning a toggle are excluded and the settling period restarts.
`NineSliceBatch` stub-log lines show cumulative `fastTiles` and `boundaryTiles`
counts. A successful installation/enabled message confirms the branch is bound.

Compare solid-target rebuild/core time, overall draw time, p95/p99, maximum
draws and GC counts. The sparse profiler is still present in both states, so
use this same-build comparison. Live PvP activity and dimension-loading frames
make cross-session averages approximate; apply the existing focused, stable
gameplay filters described in [profiling](profiling.md).

## First gameplay results (2026-12-21)

Saved off/on Color PvP runs use the same trial build and launcher configuration
apart from batching, with scratch reuse enabled. Both captures are preserved
under `out/analysis/captures/nine-slice-{off,on}-20261221-*`. The local report
`out/analysis/nine-slice-comparison.md` and its Python/JSON files record the
calculations and selection sensitivity.

After omitting the initial scene before the first forced redraw and excluding
windows containing forced/offscreen/unknown redraws, both runs contain 19
reporting windows and 878/881 solid rebuilds (off/on):

| Metric | Off | On |
| --- | ---: | ---: |
| Sampled sliced geometry, microseconds/call | 0.933 | 0.822 |
| Solid rebuild, milliseconds/call | 9.763 | 9.230 |
| Average draw, milliseconds/frame | 4.390 | 4.200 |
| Median window draw p95, milliseconds | 14.018 | 14.074 |
| Median window draw p99, milliseconds | 18.489 | 17.785 |
| Tile visits per solid rebuild | 7,151 | 6,911 |

The targeted sampled helper is about 12% faster; complete solid rebuilds are
about 5.5% shorter. The on run also visits 3.4% fewer tiles per rebuild and has
lower UI/player costs, so the observed 4.3% average draw reduction cannot all
be attributed to batching. Window p95 is essentially unchanged. Large outliers
include player, water and UI work outside this optimization, so maximum draw
differences do not establish a stutter fix. Window percentile medians are not
whole-capture percentiles or measured FPS gains.

The on-run counters confirm that 95.24% of eligible calls use bulk reservation;
no hook warnings/errors appear in either session. These results support keeping
the option experimental and available for further use, without changing the
default. The next profiling candidate is the remaining solid-tile setup and
bookkeeping outside `DrawBasicTile` and `GetTileDrawData`.
