# Nine-slice revalidation for current Terraria 1.4.6.2

The previous Hardmode capture found that solid tile target rebuilds dominated
slow draws, while the nine-slice option stayed inactive because the installed
game's IL differed from the earlier reviewed variant. The separate local trial
`1.1.2-hardmode.2` updates the six exact method fingerprints for this installed
binary. It retains the original nine rectangles and per-slice lighting.

The installed game SHA-256 is
`b4d3295c50e2a42d80bb834722e594ccbc6eb7aba4659f6c2fba7635e5e6bed1`.
Compatibility remains guarded by method-body hashes and layout checks; a future
game variant will fall back to vanilla if the checks do not pass. The reviewed
decoded sliced-block and final-light instructions matched the saved review.
The other allocator methods were inspected for their queue and layer operations.

Native x86 .NET Framework comparison passed **144 cases** against cloned
original Terraria code. The batched path produced byte-identical sprite,
lighting, layer, and queue records and matching texture order. Its isolated
queue loop measured 50.14 ms versus 71.61 ms for 100,000 blocks (ratio 0.700).
This is a CPU-only helper comparison; the game's visual output and frame-time
benefit still need a live off/on trial. The full solution passed **114 tests**.
Native output: `out/analysis/nine-slice-current-native-check.txt`.

The trial launcher is
`out/hardmode-nine-slice-trial/unlockfps_terraria.exe`. Its
`BUILD-INFO.json` records launcher/runtime hashes and runtime module ID
`972695a2119e401a8cfd73d415a9f00f`. The build is local and separate from
the public release.

For the live comparison:

1. Quit the current game and launcher normally. Open this trial launcher and
   enable Frame Profiler **before** launching Terraria. Set **Batch nine-slice
   tiles** off for the first run; keep scratch reuse, Color lighting, uncapped
   FPS, resolution, zoom, and route fixed.
2. In a settled Hardmode area, record 30–60 seconds of the same high-movement
   route with batching off. Turn batching on, wait for the profiler's settling
   period, then repeat the route for 30–60 seconds. Keep Terraria focused.
3. Check moving lights, painted/fullbright tiles, and flipped tile textures
   while batching is on. Quit normally and report whether rendering looked
   correct. Avoid starting another session until the CSV/log files are saved.

The new `stub.log` should show the trial version and
`Nine-slice batch installed` / `enabled`. In `profiler.csv`, compare rows with
`nine_slice_batch=0` and `1`; mixed-toggle windows are excluded. `NineSliceBatch`
statistics should show increasing `fastTiles` while enabled. Compare
`rtSolid_avg_ms`, `tileCore_avg_ms`, overall draw time, p95/p99/max, GC counts,
and tile visits per solid rebuild. Equalize scene/tile count when interpreting
the difference; a faster helper alone does not establish an FPS gain.

No Terraria installation files or saved settings were changed while preparing
this build. Terraria was not launched for these checks.

## First live run: batching on

The user's run is preserved at
`out/analysis/captures/nine-slice-current-20261221-151015/` with an
`on-analysis.json` summary. The trial runtime ID matches the build manifest,
profiler hooks bound 37/37 and grouped hooks 28/28, and the log has no warning
or error. The user reported that tile and lighting appearance looked correct.

All **41** accepted Color gameplay windows (**20,034 frames**) have
`nine_slice_batch=1`; batching was disabled only on return to the menu after
the final accepted window. The final counters record **3,713,653 fast tiles**
and **181,048 boundary tiles**, so **95.35%** of eligible tiles used the fast
reservation path. On-only, the whole capture averages **4.331 ms per draw**,
**7.554 ms per solid rebuild**, and **0.714 µs per sampled sliced geometry call**.
After excluding windows with forced/offscreen/unknown redraws, 32 windows remain
with 4.146 ms/draw, 6.990 ms/solid rebuild, and 0.702 µs/sliced call.

These values describe the active path; they do not measure its benefit. No
batching-off window or separately saved off capture exists for this exact
build. The prior diagnostic run used a different runtime, and its scene/tile
counts differ, so it cannot supply a matched off baseline.

**Next capture:** with `1.1.2-hardmode.2`, turn **Batch nine-slice tiles** off
before entering the world. Keep Frame Profiler enabled before launch and keep
Color, scratch reuse, resolution, zoom, FPS target and movement route the same.
After the scene settles, record 45–60 seconds of focused movement, then quit
normally and report completion. Leave batching off for the whole session so
the CSV's `nine_slice_batch` column records only `0`. Preserve that CSV and log
before starting another session.

For future matched runs, the new
[fixed-seed benchmark world and course builder](../out/benchmark-world/README.md)
provide a stable tile-heavy idle scene and minecart route. Build and verify the
course once, then use a fresh copy for each A/B series. The saved batching-on
capture above used another world, so compare it with an off capture from that
same world/route; do not mix it with the new benchmark course.
