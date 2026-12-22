# Hardmode grouped-profiler capture: 2026-12-21

The new capture points to **solid-tile target rebuilds** as the main source of
recorded draw spikes. It does not reproduce the earlier large `other_ms`
slowdown or expensive projectile/dust workload. No rendering optimization was
accepted from this capture: a larger scratch pool failed its isolated timing
comparison, and nine-slice batching remained disabled by its compatibility check.

## Capture and build verification

Original logs and settings are preserved under
`out/analysis/captures/hardmode-grouped-20261221-123122/`. The calculation script
is `out/analysis/analyze-hardmode-grouped.py`; its output is `analysis.json` in
that capture directory.

- Runtime: `1.1.2-hardmode.1`, module ID `58fe14aa22e047a3af3d26fb87a7070b`.
  Startup identity matches the published diagnostic build manifest.
- Base profiler: **37/37**; grouped draw profiler: **28/28**. Schema **2**,
  **103** summary columns; both CSVs have the expected runtime identity.
- **29** accepted Color, focused gameplay windows; **11,190** frames and
  **232** saved slow draws. Reports span **12:29:36.268–12:31:02.512**.
  Every sampled whole-tile count agrees with `solid_tiles_sampled`.
- Scratch reuse stayed effective throughout. Nine-slice batching was requested
  in saved settings but **inactive in every row**, with zero fast/boundary tiles.
  It is not an off/on batching comparison.
- Gameplay TPS metadata ranges **50.9–63.4**; no unsigned-underflow spikes occur.
  Menu/splash reports show zero TPS. These samples do not prove every reset case;
  the existing regression tests cover those separately.

The user confirmed roughly idle → movement → combat, with loading or map
opening during the session. Exact segment boundaries/event timestamps were not
recorded. The groups below are chronological blocks, not precisely labeled
workloads. The first two reports also have much lower update cost than later
reports, another reason not to treat the first block as a matched baseline.

## Measured costs

Draw costs are weighted by frames; update/rebuild costs are weighted by their
call counts. All pass measurements are inclusive and must not be summed.

| Metric | Entire capture | Excluding report at 12:29:42.627 |
| --- | ---: | ---: |
| Draw average, ms/frame | 5.341 | 5.170 |
| Render-target work, ms/frame | 1.710 | 1.641 |
| UI, ms/frame | 0.891 | 0.884 |
| Residual Other, ms/frame | 0.954 | 0.951 |
| Map, ms/frame | 0.268 | 0.200 |
| Cached entities, ms/frame | 0.0165 | 0.0164 |
| Particles, ms/frame | 0.0121 | 0.0122 |
| World effects, ms/frame | 0.0139 | 0.0139 |
| Capture preparation, ms/frame | 0.0052 | 0.0026 |
| Projectiles / dust, ms/frame | 0.022 / 0.042 | 0.022 / 0.042 |
| Updates, ms/tick | 2.246 | 2.242 |
| Solid rebuild, ms/call | 8.799 | 8.623 |
| Maximum draw, ms | 264.023 | 36.977 |
| GC collection deltas, Gen0/1/2 | 489 / 28 / 1 | 460 / 20 / 0 |

| Chronological block (report end times) | Draw, ms/frame | Solid rebuild, ms/call | Other, ms/frame | Update, ms/tick |
| --- | ---: | ---: | ---: | ---: |
| First 10, 12:29:36–12:30:04 | 7.421 | 13.424 | 0.841 | 1.942 |
| Next 10, 12:30:07–12:30:35 | 4.412 | 5.336 | 0.977 | 2.365 |
| Last 9, 12:30:38–12:31:02 | 4.835 | 7.567 | 1.013 | 2.447 |

Render-target work is the largest top-level bucket in **222/232 saved slow
draws**. Solid drawing alone exceeds half of total draw time in **197/232**.
These are selected worst frames, capped at eight per window; the fractions are
not the prevalence of slow frames across all gameplay. UI is the largest bucket
in four saved frames and deserves separate attention if its spikes recur.

The early **264.023 ms** draw contains **193.674 ms** of RT work, **52.987 ms**
of solid tiles and **10.648 ms** of map work. Adjacent draws have conspicuous
map/player/entity costs too. This is consistent with the reported loading/map
activity. The table shows sensitivity to omitting its entire reporting window;
this is not automatic identification of every loading frame.

Outside that window, window p95 ranges **7.347–24.007 ms** and p99 ranges
**10.164–29.000 ms**. These are ranges of window percentiles, not whole-session
percentiles. FPS/TPS columns are recent telemetry samples, not window-average
rates; they were not used to label the chronological blocks.

The earlier investigation saw Other increase from 1.42 to 3.69 ms/frame and
projectiles reach 0.44 ms/frame. This run's Other is about 1 ms/frame and its
projectile cost is much smaller. New coverage alone does not establish an FPS
gain or explain the earlier workload. In particular, this capture does not
justify an entity-culling or idle-capture optimization ahead of tile rebuilds.

## Rejected experiment: increasing the scratch pool

Between the first and last statistics reports, the existing 8,192-slot pool
reused **9,779,598** objects and fell back to fresh construction **1,045,606**
times. Its final cumulative fallback count was **2,024,092**, including activity
before the first accepted report. The opening solid redraws visited 17,785
tiles each, exceeding the pool capacity.

An isolated x86 .NET Framework benchmark used the installed game's actual
`TileDrawInfo` constructor and generated resetter. Both pools were warmed; each
round made 100 draws of 17,785 rentals. Six rounds alternated which capacity
ran first. Explicit collections before timing were excluded from its deltas.

| Capacity | Median ms per synthetic draw | Fallbacks per 100 draws | Gen0 collections per 100 draws |
| --- | ---: | ---: | ---: |
| 8,192 | 0.564 | 959,300 | 211 |
| 32,768 | 0.893 | 0 | 0 |

The larger pool removed overflow allocation but took **1.585×** as long in this
microbenchmark. A populated 17,785-item pool with the larger reference array
retained approximately **3.9 MB**. The workload does not exercise rendering,
real object writes, unrelated allocations or live game-thread scheduling, so it
cannot predict gameplay p99 or FPS. It does reject assuming that fewer Gen0
collections automatically makes a larger pool faster. **Capacity remains 8,192.**

Source/output: `out/analysis/ScratchCapacityBench.cs` and
`out/analysis/scratch-capacity-benchmark.txt`. The SDK compiler task hit a local
pipe-access error even on an escalated attempt; invoking the same installed
Roslyn compiler DLL directly successfully built and ran the net48 x86 benchmark.

Sparse whole-tile timings include nested measurement overhead. Expanding the
samples yields a whole-tile estimate larger than the measured solid pass in
this capture; do not use that expansion to assign precise exclusive costs or
justify skipping setup/branches.

## Nine-slice compatibility and next action

The only runtime warning is:

```text
Nine-slice batch unavailable; vanilla branch retained: DrawSingleTile_SlicedBlock differs from the reviewed implementation.
```

Re-running the previous native nine-slice checker in a clean process reproduces
the failure before its rendering comparisons. This is independent of profiler
patch ordering. A read-only decoded-IL comparison with the saved review matches
the sliced-block and Vector3 final-light instructions exactly; allocator
readbacks also retain the reviewed operations (the dump tools format nested
and generic types differently). Raw metadata-token identities differ in several
methods. `SwitchBatch` was read separately; there is no saved old dump of that
method for a complete textual comparison. None of these findings bypasses or
changes the production compatibility guard.

Current installed game SHA-256:
`b4d3295c50e2a42d80bb834722e594ccbc6eb7aba4659f6c2fba7635e5e6bed1`.
Both inspected builds identify as Terraria 1.4.6.2, so version text alone is
insufficient to identify compatible IL. Review artifacts are
`out/analysis/ReviewSlicedBody.cs`, `current-*.il`,
`reviewed-dependencies-diff.txt`, and `nine-slice-recheck-20261221.txt`.

The next engineering target is **revalidating the existing nine-slice path
against this exact installed binary**, including all six dependencies and the
native byte-identical sprite/queue comparisons, before accepting another exact
IL variant. Keep rejecting unreviewed bodies. Then use matched off/on gameplay
and lighting checks to determine whether that path improves these tile spikes.
Only move into broader tile preparation/caching if the measured remainder
justifies its behavior/invalidation risks. Update sub-pass profiling remains
secondary in this capture, whose update cost is comparatively steady.

**Follow-up:** the six dependencies and native output have now been revalidated;
see [the separate nine-slice trial](hardmode-nine-slice-revalidation.md).

The scratch-pool experiment described above changed no production code, saved
settings or game files. The follow-up nine-slice trial has its own validation
and build identity. Terraria was not launched for either investigation.
