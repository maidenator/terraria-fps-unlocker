# Color solid tile lighting and geometry investigation

## Evidence from the existing captures

The saved scratch-off/on sustained sections show average draws of 4.44/4.39 ms
and median window p99s of 16.79/17.07 ms. Scratch reuse reduced Gen0 collections
per 1,000 draws by 79%, while solid-layer rebuilds still averaged 8.55/8.78 ms.
These are separate live PvP runs, so small timing differences are inconclusive.

This investigation targets the work remaining inside solid-layer rebuilds.
It does not change lighting, geometry, drawing order or graphics quality.

## Installed Terraria 1.4.6.2: findings from IL inspection

1. `TileDrawing.DrawSingleTile` obtains an initial `Lighting.GetColor(x,y)`.
   It then calls `GetTileDrawData`, which obtains the same base color again
   before its tile-type-specific processing. Early returns and special tiles
   mean that not every visited tile executes the same calls. Additional
   conditional lighting reads exist later in `DrawSingleTile`.
2. `Lighting.GetColor` calls the active lighting engine, applies global
   brightness, clamps RGB and packs a `Color`. The Color engine checks the
   processed bounds and reads its active light map. These are existing light
   values; this is not a call to recompute the light map.
3. Eligible solid, normal-height, non-half-brick tiles enter
   `DrawSingleTile_SlicedBlock` through `DrawBasicTile` in non-Retro lighting.
   The sliced path is therefore relevant to ordinary Color terrain.
4. Brightness and `Main.gfxQuality` select the work performed:

   | Path | Neighbor lighting reads | Quads queued for the base tile |
   | --- | --- | --- |
   | High | Nine samples from the 3×3 neighborhood | Nine subrectangles |
   | Medium | Four neighboring samples | Four subrectangles |
   | Low | Uses the existing final color | One rectangle |

   These counts describe branches of this specific helper. They are not counts
   of D3D draw calls or every extra overlay/flame/outline a tile may draw.
5. The high path prepares source rectangles and destinations, adjusts lighting,
   packs colors, and queues each subrectangle through `TileBatch.Draw`.
   That overload obtains a sprite queue index and writes the source,
   destination, origin, vertex colors and effects. Repeating that work nine
   times can make geometry preparation substantial even when the later batch
   flush is short.
6. Fullbright blocks still reach the neighborhood-light query before the sliced
   helper selects its glow-paint color array. Some queried colors are therefore
   not used by that branch. The impact depends on actual painted tile coverage;
   the present captures do not identify it.
7. Texture selection occurs after base draw-data preparation and in conditional
   special-tile branches. Unconditional caching of geometry or textures would
   need to account for animation, frames, paint, glow textures, wind, special
   tiles and world edits. Method size alone does not establish runtime cost.

The duplicate initial base-color read is a concrete candidate for avoiding
repeated work within one tile invocation. The 9-slice geometry path is a second
candidate for deeper optimization. Neither finding establishes which dominates
this server workload. Lowering graphics quality or replacing nine slices with
one quad would change rendering quality and is not part of this investigation.

## Sparse call-site measurements

With Frame Profiler enabled, the diagnostic build adds typed wrappers at the
relevant tile call sites. It chooses approximately one tile in 64 using a
pseudorandom sequence, only within Color solid-target rebuilds. Whole-frame and
layer timings continue as before.

| Detail / CSV prefix | Measurement |
| --- | --- |
| `sampleBaseLight` | `Lighting.GetColor(int,int)` at the inspected tile/draw-data call sites |
| `sampleDrawData` | `GetTileDrawData`, including nested sampled lighting/texture calls |
| `sampleTexture` | Texture selection at those call sites |
| `sampleNeighborLight` | `GetColor9Slice` / `GetColor4Slice` within sliced geometry |
| `sampleSlicedGeometry` | Sliced lighting, subrectangle preparation and queueing, inclusive |
| `sampleBasicGeometry` | `DrawBasicTile`, including sliced geometry and special branches |
| `sampleProbe` | Empty-call reference for timing/bookkeeping overhead |

The summary CSV appends visited/sample tile counts and sampled 9-slice/4-slice
call counts. The average milliseconds per call and `_n` fields are actual
sampled measurements, not totals extrapolated to all tiles. The slow CSV stores
raw sampled durations and visited/sample counts for each saved frame.

Broad stage costs can be estimated over a window using:

```text
sample_total_ms = category_avg_ms × category_n
estimated_ms_per_solid_rebuild = sample_total_ms
    × solid_tiles_visited / solid_tiles_sampled / rtSolid_n
```

This is a statistical estimate. Categories are nested and inclusive; adding
them together double-counts work. Small base-color calls can be dominated by
probe overhead or timer resolution. `sampleProbe` provides a reference, not an
exact subtraction for every call signature. Six decimal places in milliseconds
preserve small averages without implying nanosecond timing accuracy.

Sampling avoids timestamps for unselected tiles, but they still execute the
selection check and wrapper fast paths. Use this build to rank the internal
work, not as a direct FPS benchmark against an uninstrumented build. No global
lighting hooks or cross-frame lighting caches are installed by this sampler.

## Next capture

Use the new diagnostic launcher, keep Color and Frame Profiler enabled, and keep
scratch reuse in the same state as the previous on capture. Repeat the busy
movement route for 30–60 seconds. One run is sufficient; no toggle comparison is
needed for this diagnostic. Existing focus/transition exclusions still apply.

The resulting data should establish whether to prioritize the duplicated base
read, tile-type/frame preparation, texture selection, neighborhood lighting, or
the geometry/queueing work after lighting has been read.

## Validation

73 automated tests pass. They cover typed struct returns, ref/out arguments,
instance calls, exception propagation and timer cleanup, sample gating,
per-window reset, zero allocations after initialization, and the real Harmony
call-site patches against a small fixture. The fixture also exercises sampler
and scratch-reuse transpilers together.

An x86 .NET Framework smoke check patched and ran the same sampler against a
fixture: 4,096 tiles produced 61 samples. Typed wrappers were also constructed
for six installed Terraria signatures, including the large by-reference
`GetTileDrawData` signature. Those game methods were not invoked; Terraria was
not launched, and rendered output has not yet been checked with this build.

## Nine-slice batching implementation

The subsequent sampled Color capture showed that about 82% of sampled sliced
tiles use the nine-quad branch (about 7.56 quads per sliced tile overall).
Inclusive extrapolations placed sliced geometry near 2.65 ms per solid rebuild;
base-color reads were close to the empty-probe cost and are a lower priority.
These estimates are statistical and include nested work.

An optional [nine-slice batching trial](nine-slice-batching.md) now targets the
rectangle/color preparation and queue bookkeeping after neighbor lighting has
been read. It preserves nine separate colors and quads. The linked document
records validation, limitations, and the same-build off/on capture procedure.

The subsequent [tile setup investigation](tile-setup-investigation.md) maps the
surrounding scratch, layer selection, effects and special-tile paths and adds
sparse measurements. It also clarifies that setting a pending tile layer does
not immediately flush the renderer. No further rendering optimization is
claimed from static inspection alone.
