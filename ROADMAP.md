# Long-Term Goals: "Sodium for Terraria" Optimization Roadmap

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

### Rendering follow-up: CPU work to cache or move to the GPU

Build on the existing Color-mode GPU lighting for solid tiles and walls, cached scrolling, and dirty-region filtering. Optimize frame times and 1%/0.1% lows, not GPU utilization. Keep gameplay simulation and draw-order decisions on the CPU. Retain vanilla rendering for unsupported effects, graphics profiles, and devices.

12. **Profile player, UI, and graphics submission costs first**
    - Separate player layer preparation, equipment, dyes, afterimages, and sprite submission. Break down UI time by interface layer, text measurement and drawing, inventory, HUD, and minimap.
    - Count sprites, batch flushes, draw calls, texture/shader/target switches, and buffer uploads. Time presentation separately. CPU-side pass times can overlap and include driver waits; use GPU timing or external traces to confirm GPU bottlenecks.
    - Compare matched idle, fast traversal, underground, UI-heavy, and particle-heavy combat runs. Check profiler overhead with profiling disabled before drawing conclusions.

13. **Extend GPU lighting to backgrounds and non-solid tiles**
    - Start with underground backgrounds that use `Lighting.GetColor9Slice`. Cache unlit geometry and sample the existing LightMap in a shader. Preserve biome transitions, magma, and shimmer.
    - Extend to eligible plants, vines, and decorative tiles. Animate wind and texture frames in shaders where visual parity is verified.

14. **Batch dust, then generalize to compatible sprites**
    - Start with common dust types. Upload compact sprite data and perform rotation, scaling, lighting, and compatible trail effects in shaders. Preserve blending order and CPU-side particle behavior, including light emission.
    - Reuse the measured fast path for eligible gore, items, projectiles, and NPCs. Interpolate previous/current transforms on the GPU only where we own the draw path; preserve teleport snapping and avoid double interpolation.

15. **Reuse player layers and UI geometry between frames**
    - Cache stable player draw data across renders of the same simulation tick. Invalidate on equipment, animation, dye, or visibility changes; keep frame-dependent effects live.
    - Extend goal 4 with reusable glyph and panel geometry for unchanged HUD and inventory elements. Keep layout and input on the CPU; invalidate on content, scale, or resolution changes.

16. **Keep reusable chunk and liquid geometry on the GPU**
    - Extend goal 7 with persistent vertex/index buffers for unchanged chunks. Rebuild affected neighbors when needed, bound memory use for x86, and recreate resources after device resets.
    - Extend goal 10 by caching liquid geometry and moving eligible surface animation, lighting, and distortion to shaders without changing liquid simulation.

17. **Evaluate hybrid lighting propagation**
    - If profiling shows propagation or blur spikes, compare CPU optimization with alternating pixel-shader passes. Preserve CPU lighting queries without synchronous GPU readbacks. XNA/D3D9 does not expose compute shaders, even under DXVK.

### Safe Multi-Threading Opportunities (Off-Thread CPU Prep & I/O)

XNA 4.0 / Direct3D 9 `GraphicsDevice` calls must remain strictly on the main thread, and `Main.DoUpdateInWorld` mutates unsynchronized shared globals (`Main.tile`, `Main.npc`, `Main.projectile`, `Main.dust`, `Main.rand`), so core simulation ticks and D3D9 draw calls cannot be parallelized directly. Safe multi-threading focuses on **pure-CPU data preparation and I/O** using persistent worker threads, pre-allocated double buffers (zero per-frame allocations), and atomic swaps—keeping x86 memory bounded under the 4 GB `LARGEADDRESSAWARE` ceiling.

18. **Async Double-Buffered Lighting Worker & LightMap Packing**
    - Extends goal 1 and GPU lighting: copy the small visible tile window (~140×90 cells) and active light sources into a flat pre-allocated `struct[]` snapshot on the main thread, run `TileLightScanner` + `LightMap.Blur` + RGBA `uint[]` texture packing on a dedicated background worker, and atomically swap the completed buffer onto the main thread for fast ~50 KB `Texture2D` upload without main-thread stalls. Also applicable to Retro / Trippy (`LegacyLighting`).

19. **Off-Thread Dirty-Chunk Vertex & Geometry Building**
    - Pairs with goals 7, 8, and 16: snapshot dirty 16×16 / 32×32 tile, wall, background, or liquid chunks into flat buffers on the main thread, build material-sorted managed vertex arrays (`VertexPositionColorTexture[]`) on 1–2 worker threads, and upload completed chunks via `DynamicVertexBuffer.SetData` on the main thread within a per-frame budget.

20. **Off-Thread `LiquidRenderer.PrepareDraw` Computation**
    - Pairs with `WaterOptimizationHooks`: snapshot the tight liquid bounding box into a scratch grid on the main thread, run the pure-CPU 5-pass liquid preparation into a double-buffered `_drawCache` on a worker thread, and swap onto the main thread before `DrawNormalLiquids` / `DrawShimmer`.

21. **Asynchronous Minimap Color Preparation (`Main.Map` / `MapRenderer`)**
    - Queue newly revealed or dirty minimap coordinates into a lock-free ring buffer, compute packed map `Color[]` / `uint[]` regions off-thread, and only issue small dirty-rect `Texture2D.SetData` uploads on the main thread to eliminate fast-exploration hitches.

22. **Off-Thread Logging, Profiler CSV, and Benchmark Disk I/O**
    - Drain `StubLogger`, `ProfilerCsvWriter` (`profiler.csv` / `profiler-slow.csv`), and benchmark writes through a pre-allocated single-producer/single-consumer ring buffer on a low-priority background writer thread (flushed before `TerminateSelf`), preventing synchronous disk/AV flush spikes from hitting frame pacing or skewing measurements.

23. **Worker Thread Budget & Contention Tuning**
    - Prevent Terraria's internal `FastParallel` workers (and DXVK's Vulkan submission threads, when enabled) from oversubscribing cores and preempting the main render thread on 4–6 core CPUs by capping background worker concurrency (e.g., `ProcessorCount - 2`) and keeping the main thread prioritized.

*Explicit non-goals for multi-threading (poor ROI or unsafe):* `InterpolationEngine` (~0.2–0.3 ms/frame—sync overhead exceeds savings), `UpdateNPC` / `UpdateProjectile` / `UpdateDust` (unsynchronized global state & sequential order dependencies), and a full 2-thread `Update` / `Draw` split (shared mutable entity/tile arrays).
