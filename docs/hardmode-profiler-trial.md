# Hardmode grouped-profiler trial

Diagnostic version: `1.1.2-hardmode.1`. Launcher output:
`out/hardmode-trial/unlockfps_terraria.exe`. This is a local trial, not a public
release. Steps 1 and 2 of [the investigation plan](hardmode-fps-next-steps.md)
are implemented; steps 3 through 5 depend on a fresh gameplay capture.

The first capture is complete; see [the results and next action](hardmode-grouped-results.md).

## Implemented changes

TPS telemetry now establishes a fresh baseline after a counter decrease, failed
read, or menu/splash transition. A failed read cannot insert a synthetic zero
into the baseline. This changes reporting only, not game ticks or interpolation.

Runtime extraction now uses a directory derived from both embedded runtime
payloads: `%LocalAppData%\TerrariaFpsUnlocker\runtime\<version>\<build-id>\`.
Rebuilding the same version therefore selects a different directory when its
payload changes. Startup logs report the loaded path, module ID (`mvid`),
profiler schema and column count. Both CSVs include `profiler_schema` and
`runtime_build`; the latter is the runtime module ID, not the directory hash.

Five grouped draw measurements cover 28 additional methods:

| CSV column | Coverage |
| --- | --- |
| `cached_entities_ms` | Cached NPC/projectile preparation, drawing and worm sorting |
| `particles_ms` | Particle renderer and overlay manager drawing |
| `world_fx_ms` | Rain, wires, inferno rings, black fill, waterfalls and boss screen effects |
| `capture_ms` | BeginCapture, paint requests, concrete render-target content preparation and capture drawing |
| `map_ms` | Map drawing, section drawing and map-update queue work during a draw |

The exact targets are in [GroupedDrawHooks.cs](../TerrariaFpsStub/GroupedDrawHooks.cs).
`PrepareRenderTarget` hooks its concrete base implementation, not the interface.
These scopes record only while a tracked draw is open, so methods also called
from Update do not contaminate draw coverage. Same-group recursion counts once;
different groups remain inclusive. Do not add the columns together. `other_ms`
subtracts the union of covered top-level intervals.

The capture group does not individually instrument every device state change,
blit or driver wait. Residual `other_ms` can still contain these. All timings
measure elapsed time on the game thread, not GPU timestamps; they cannot by
themselves establish whether a stall is CPU execution or a GPU/driver wait.

Profiler hooks require **Enable Frame Profiler before launching Terraria**.
Enabling it for the first time during a game requires a game restart. A game
launched with profiling enabled can still disable and re-enable recording live.
This keeps heavy hooks out of sessions launched with profiling disabled.

## Verification and limits

- Full solution: **114 tests passed**, including counter reset/read recovery,
  deterministic overlap accounting, schema alignment, embedded-runtime contents,
  real Harmony fixtures and zero warmed managed allocations in grouped scopes.
- Native .NET Framework 4.8 x86 smoke: TPS recovery and actual Harmony fixture
  hooks passed; **28/28** target signatures resolve against Terraria **1.4.6.2**.
- CSV schema **2**, **103** summary columns. Summary and slow-frame rows carry
  runtime identity. Reports are in `out/analysis/test-results/` and
  `out/analysis/hardmode-native-check.txt`.

Terraria was not launched, saved settings were not changed, and no rendering
optimization or FPS improvement is claimed. The native check resolves game
methods without invoking or patching them; live installation still needs the
capture below. Existing tile experiments remain in this development build.
Do not attribute a raw FPS difference from public v1.1.1 to this instrumentation.
The public release intentionally excluded those experiments; the old report's
runtime mismatch is historical evidence, not proof that extraction failed.

## Next capture: one session

The pre-change logs and settings were preserved under
`out/analysis/captures/hardmode-before-grouped-20261221-114615/`.
If another session has run since that backup, preserve its logs before starting
this trial: each CSV is overwritten on its first accepted report.

1. Quit the existing game and launcher normally, then open the trial launcher.
   Enable Frame Profiler before launching the game.
2. Keep Color lighting, uncapped FPS, resolution and zoom fixed. Keep tile
   scratch and nine-slice batching fixed throughout (the saved baseline was
   scratch on, batching off).
3. After entering the same Hardmode environment and allowing loading to settle,
   remain focused and record approximately 30 seconds idle, 30 seconds moving
   quickly, then 30–60 seconds of active combat. Keep this order; note any
   dimension/world loading separately from the three segments.
4. Quit normally so pending reports are flushed, then report that the capture
   is done. Do not start another session before the files are preserved.

On launch, `stub.log` should identify `1.1.2-hardmode.1`, report profiler schema 2
and 103 columns, and contain `Grouped draw profiler hooks installed (28/28`.
The base profiler's separate installation count is 37/37. Check tile scratch
and batching status too; a missing/degraded hook means coverage is incomplete.

The next analysis will compare idle, movement and combat draw times, grouped
costs, residual Other, p95/p99/max, update cost and GC counts. Only then choose
an optimization. Add update sub-pass measurements if the draw results leave
logic ticks as the next material bottleneck, and validate any change with a
matched capture and rendering checks.
